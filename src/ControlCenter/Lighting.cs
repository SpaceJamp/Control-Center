using System.ComponentModel;
using System.Text.Json;

namespace ControlCenter;

/// <summary>Colours are 0xRRGGBB. Brightness is a percentage. Speed runs from 1 (slow) to 10 (fast).</summary>
public sealed record KeyboardLight(string Mode, int Color = 0xFFFFFF, int Brightness = 50, int Speed = 6, int EffectColor = 8, int Direction = 1, int[]? Keys = null)
{
    public const string Off = "Off", OneColor = "One colour", Paint = "Paint keys";
}

public sealed record LightbarLight(string Mode, int Color = 0xFFFFFF, int Brightness = 100)
{
    public const string Off = "Off", OneColor = "One colour", Rainbow = "Rainbow";
    public static readonly string[] Modes = [OneColor, Rainbow, Off];
}

/// <summary>A null part has never been set, so it is left alone.</summary>
public sealed record Look(KeyboardLight? Keyboard = null, LightbarLight? Lightbar = null);

/// <summary>Sets the lights, and remembers them so they can be put back after a restart or sleep.</summary>
public sealed class Lighting : IDisposable
{
    sealed class State { public Look Current { get; set; } = new(); public Dictionary<string, Look> Saved { get; set; } = []; }

    readonly Controller _controller;
    readonly string _path;
    readonly Lock _gate = new();
    readonly State _state = new();
    IteKeyboard? _keyboard;

    public Lighting(Controller controller)
    {
        _controller = controller;
        _path = Path.Combine(controller.Folder, controller.IsDemo ? "lighting-demo.json" : "lighting.json");
        try { if (File.Exists(_path)) _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new(); }
        catch (JsonException) { File.Move(_path, _path + ".damaged", overwrite: true); }
        _state.Current ??= new();
        _state.Saved ??= [];
    }

    public Look Current { get { lock (_gate) return _state.Current; } }
    public string[] SavedNames { get { lock (_gate) return [.. _state.Saved.Keys.Order(StringComparer.CurrentCultureIgnoreCase)]; } }

    /// <summary>Describes the keyboard, or null when no supported one is connected.</summary>
    public string? FindKeyboard()
    {
        if (_controller.IsDemo) return "Simulated keyboard.";
        lock (_gate)
        {
            _keyboard ??= IteKeyboard.Find();
            return _keyboard is null ? null : $"Found an ITE keyboard, firmware {_keyboard.Firmware}.";
        }
    }

    /// <summary>For the feature check. Null when no supported USB keyboard is connected.</summary>
    public string? KeyboardStatus()
    {
        try { if (FindKeyboard() is null) return null; }
        catch (Win32Exception error) { return $"Not confirmed: {error.Message}"; }
        // It is remembered only after the keyboard accepted it.
        return Current.Keyboard is { } light ? $"Confirmed over USB. Now: {light.Mode}" : "Found over USB. Choose a colour on the Lighting page to try it.";
    }

    public string? LightbarStatus => Current.Lightbar is { } light ? $"Now: {light.Mode}" : null;

    /// <summary>Shows another colour for a moment, then the saved lighting again. Null when there is no USB keyboard.</summary>
    public (bool Works, string Detail)? CheckKeyboard()
    {
        if (KeyboardStatus() is not { } status) return null;
        lock (_gate)
        {
            if (_state.Current.Keyboard is not { } saved) return (false, status); // The old light can't be read, so it couldn't be put back.
            try
            {
                try { Apply(new KeyboardLight(KeyboardLight.OneColor, saved is { Mode: KeyboardLight.OneColor, Color: 0x00FF00 } ? 0x0000FF : 0x00FF00)); Thread.Sleep(1000); }
                finally { Apply(saved); }
                return (true, "Confirmed: the keyboard took a new colour, and yours is back");
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return (false, $"Not confirmed: {error.Message}"); }
        }
    }

    /// <summary>Like Save to BIOS in the original app, but for the keyboard only.</summary>
    public void StoreInKeyboard()
    {
        lock (_gate)
        {
            Apply(_state.Current.Keyboard ?? throw new InvalidOperationException("Choose a light first."), store: true);
            _controller.Note("Asked the keyboard to keep its light");
        }
    }

    public void Set(KeyboardLight light) { lock (_gate) { Apply(light); _state.Current = _state.Current with { Keyboard = light }; Save(); } }
    public void Set(LightbarLight light) { lock (_gate) { Apply(light); _state.Current = _state.Current with { Lightbar = light }; Save(); } }

    /// <summary>Puts the last lighting back. The laptop forgets it when it restarts or sleeps.</summary>
    public void Reapply()
    {
        lock (_gate)
        {
            // One failing part must not stop the other.
            try { if (_state.Current.Lightbar is { } lightbar) Apply(lightbar); }
            finally { if (_state.Current.Keyboard is { } keyboard) Apply(keyboard); }
        }
    }

    public void ForgetLightbar() { lock (_gate) { _state.Current = _state.Current with { Lightbar = null }; Save(); } }
    public void SaveLook(string name) { lock (_gate) { _state.Saved[name] = _state.Current; Save(); } }
    public void DeleteLook(string name) { lock (_gate) { _state.Saved.Remove(name); Save(); } }

    public void UseLook(string name)
    {
        lock (_gate)
        {
            var look = _state.Saved[name];
            _state.Current = new(look.Keyboard ?? _state.Current.Keyboard, look.Lightbar ?? _state.Current.Lightbar);
            Save();
            Reapply();
        }
    }

    void Apply(LightbarLight light)
    {
        var (r, g, b) = LightbarLevels(light);
        _controller.Apply(Feature.Lightbar, w =>
        {
            if (light.Mode == LightbarLight.OneColor) { w.Set(Reg.LightbarRed, r); w.Set(Reg.LightbarGreen, g); w.Set(Reg.LightbarBlue, b); }
            w.Set(Reg.LightbarControl, light.Mode switch
            {
                LightbarLight.OneColor => 0, LightbarLight.Rainbow => 0x80, LightbarLight.Off => 0x04,
                _ => throw new InvalidOperationException($"Unknown lightbar mode \"{light.Mode}\"."),
            }, 0x84);
        });
    }

    void Apply(KeyboardLight light, bool store = false)
    {
        if (_controller.IsDemo) { _ = IteKeyboard.Command(light, store); return; }
        if (_controller.VendorProcess is { } name) throw new InvalidOperationException($"The original Control Center is running ({name}). Close it first.");
        for (var attempt = 0; ; attempt++)
        {
            _keyboard ??= IteKeyboard.Find() ?? throw new InvalidOperationException("No supported RGB keyboard was found.");
            try { _keyboard.Set(light, store); return; }
            catch (Win32Exception) when (attempt == 0) { _keyboard.Dispose(); _keyboard = null; } // Sleep can disconnect it.
        }
    }

    /// <summary>36 is the lower of the limits Linux uses; some models allow more.</summary>
    public static (byte Red, byte Green, byte Blue) LightbarLevels(LightbarLight light)
    {
        byte Level(int shift) => (byte)Math.Round((light.Color >> shift & 0xFF) / 255.0 * 36 * Math.Clamp(light.Brightness, 0, 100) / 100);
        return (Level(16), Level(8), Level(0));
    }

    void Save()
    {
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_state));
        File.Move(_path + ".tmp", _path, overwrite: true);
    }

    public void Dispose() { lock (_gate) _keyboard?.Dispose(); }
}
