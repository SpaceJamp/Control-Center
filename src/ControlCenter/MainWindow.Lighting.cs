using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ControlCenter;

public partial class MainWindow
{
    // Waits for a slider or paint stroke to settle, so the hardware isn't flooded.
    readonly DispatcherTimer _lightTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    bool _showingLight, _applyingLight, _keyboardChanged, _lightbarChanged;

    void SetUpLighting()
    {
        UsbMode.ItemsSource = new[] { KeyboardLight.OneColor, KeyboardLight.Paint }.Concat(IteKeyboard.Effects.Select(e => e.Name)).Append(KeyboardLight.Off).ToArray();
        UsbEffectColor.ItemsSource = IteKeyboard.EffectColors;
        UsbDirection.ItemsSource = IteKeyboard.Directions;
        LightbarMode.ItemsSource = LightbarLight.Modes;
        Looks.ItemsSource = _lighting.SavedNames;
        SingleKeyboard.Visibility = _controller.IsSupported(Feature.Keyboard) ? Visibility.Visible : Visibility.Collapsed;
        ShowLight();

        foreach (var box in new[] { UsbMode, UsbEffectColor, UsbDirection }) box.SelectionChanged += (_, _) => KeyboardChanged();
        foreach (var slider in new[] { UsbSpeed, UsbBrightness }) slider.ValueChanged += (_, _) => KeyboardChanged();
        UsbColor.Changed += () => { Keys.Brush = UsbColor.Color; if ((string)UsbMode.SelectedItem == KeyboardLight.OneColor) KeyboardChanged(); };
        Keys.Changed += KeyboardChanged;
        LightbarMode.SelectionChanged += (_, _) => LightbarChanged();
        LightbarBrightness.ValueChanged += (_, _) => LightbarChanged();
        LightbarColor.Changed += LightbarChanged;
        _lightTimer.Tick += (_, _) => ApplyLight();
    }

    /// <summary>Fills the page from the remembered lighting without sending anything.</summary>
    void ShowLight()
    {
        _showingLight = true;
        var keyboard = _lighting.Current.Keyboard ?? new(KeyboardLight.OneColor);
        UsbMode.SelectedItem = keyboard.Mode;
        if (UsbMode.SelectedItem is null) UsbMode.SelectedIndex = 0;
        UsbColor.Color = Keys.Brush = keyboard.Color;
        Keys.Colors = keyboard.Keys ?? [];
        UsbBrightness.Value = keyboard.Brightness;
        UsbSpeed.Value = keyboard.Speed;
        UsbEffectColor.SelectedIndex = Math.Clamp(keyboard.EffectColor, 1, 8) - 1;
        UsbDirection.SelectedIndex = Math.Clamp(keyboard.Direction, 1, 4) - 1;
        var lightbar = _lighting.Current.Lightbar ?? new(LightbarLight.OneColor);
        LightbarMode.SelectedItem = lightbar.Mode;
        if (LightbarMode.SelectedItem is null) LightbarMode.SelectedIndex = 0;
        LightbarColor.Color = lightbar.Color;
        LightbarBrightness.Value = lightbar.Brightness;
        _showingLight = false;
        ShowLightOptions();
    }

    /// <summary>Shows only the settings that the chosen mode uses.</summary>
    void ShowLightOptions()
    {
        static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var mode = (string)UsbMode.SelectedItem;
        var effect = IteKeyboard.Effects.FirstOrDefault(e => e.Name == mode);
        Show(UsbPaintBox, mode == KeyboardLight.Paint);
        Show(UsbColor, mode is KeyboardLight.OneColor or KeyboardLight.Paint);
        Show(UsbEffectColorBox, effect?.Color == true);
        Show(UsbDirectionBox, effect?.Direction == true);
        Show(UsbSpeedBox, effect?.Speed == true);
        Show(UsbBrightnessBox, mode != KeyboardLight.Off);
        StoreButton.IsEnabled = mode != KeyboardLight.Off;
        Show(LightbarColorBox, (string)LightbarMode.SelectedItem == LightbarLight.OneColor);
    }

    void KeyboardChanged() => LightChanged(ref _keyboardChanged);
    void LightbarChanged() => LightChanged(ref _lightbarChanged);
    void LightChanged(ref bool changed)
    {
        if (_showingLight) return;
        changed = true;
        ShowLightOptions();
        _lightTimer.Stop();
        _lightTimer.Start();
    }

    async void ApplyLight()
    {
        if (_applyingLight) return; // The timer keeps running, so this is tried again.
        _lightTimer.Stop();
        var keyboard = _keyboardChanged ? new KeyboardLight((string)UsbMode.SelectedItem, UsbColor.Color, (int)UsbBrightness.Value, (int)UsbSpeed.Value,
            UsbEffectColor.SelectedIndex + 1, UsbDirection.SelectedIndex + 1, Keys.Colors) : null;
        var lightbar = _lightbarChanged ? new LightbarLight((string)LightbarMode.SelectedItem, LightbarColor.Color, (int)LightbarBrightness.Value) : null;
        (_keyboardChanged, _lightbarChanged, _applyingLight) = (false, false, true);
        await Try("Lighting changed.", () =>
        {
            if (keyboard is not null) _lighting.Set(keyboard);
            if (lightbar is not null) _lighting.Set(lightbar);
        });
        _applyingLight = false;
        await RefreshControls();
        if (lightbar is not null) await RefreshLocks(); // Restore original values becomes available.
    }

    async void FindKeyboard(object sender, RoutedEventArgs e) => await LookForKeyboard();

    async Task LookForKeyboard()
    {
        string? found = null;
        string[] others = [];
        await Try(null, () => { found = _lighting.FindKeyboard(); if (found is null) others = IteKeyboard.Seen(); });
        UsbPanel.IsEnabled = MatchButton.IsEnabled = found is not null;
        FindButton.Visibility = found is null ? Visibility.Visible : Visibility.Collapsed;
        UsbInfo.Text = found ?? (others.Length == 0 ? "No RGB keyboard was found over USB."
            : $"Found a lighting device this app doesn't support yet ({string.Join(", ", others)}). Save a report from Diagnostics so it can be added.");
    }

    async void StoreKeyboard(object sender, RoutedEventArgs e)
    {
        if (_lightTimer.IsEnabled || _applyingLight) { Status.Text = "The light is still changing. Try again in a moment."; return; }
        await Try("The keyboard was told to keep this light.", _lighting.StoreInKeyboard);
    }

    void FillKeys(object sender, RoutedEventArgs e) => Keys.Fill(UsbColor.Color);

    void MatchKeyboard(object sender, RoutedEventArgs e)
    {
        LightbarColor.Color = UsbColor.Color;
        LightbarMode.SelectedItem = LightbarLight.OneColor;
        LightbarChanged();
    }

    async void SaveLook(object sender, RoutedEventArgs e)
    {
        var name = Looks.Text.Trim();
        if (name == "") { Status.Text = "Type a name for this look first."; return; }
        if (_lighting.Current is { Keyboard: null, Lightbar: null }) { Status.Text = "Change a light first, then save the look."; return; }
        if (await Try($"Saved \"{name}\".", () => _lighting.SaveLook(name))) ShowLooks(name);
    }

    async void UseLook(object sender, RoutedEventArgs e)
    {
        if (LookName() is not { } name) return;
        await Try($"Using \"{name}\".", () => _lighting.UseLook(name));
        ShowLight();
        await RefreshControls();
        await RefreshLocks();
    }

    async void DeleteLook(object sender, RoutedEventArgs e)
    {
        if (LookName() is { } name && await Try($"Deleted \"{name}\".", () => _lighting.DeleteLook(name))) ShowLooks("");
    }

    string? LookName()
    {
        var name = Looks.Text.Trim();
        if (_lighting.SavedNames.Contains(name)) return name;
        Status.Text = "Choose a saved look first.";
        return null;
    }

    void ShowLooks(string name) { Looks.ItemsSource = _lighting.SavedNames; Looks.Text = name; }
}
