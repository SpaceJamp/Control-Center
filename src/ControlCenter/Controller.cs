using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace ControlCenter;

public readonly record struct Bits(ushort Address, byte Mask);

/// <summary>A group of settings that is unlocked and written together.</summary>
/// <param name="Writes">The only register bits this feature may change.</param>
/// <param name="Proof">Bits of which one must be seen changing before the feature unlocks.</param>
/// <param name="Support">A bit the controller sets when the feature exists, or null when there is none.</param>
public sealed record Feature(string Id, string Title, string HowToConfirm, Bits[] Writes, Bits[] Proof, Bits? Support = null)
{
    public static readonly Feature
        Mode = New("mode", "Performance mode", "switch the performance profile", [new(Reg.FanMode, 0xB0)]),
        Boost = New("boost", "Fan boost", "turn fan boost on or off", [new(Reg.FanMode, 0x40)]),
        Power = New("power", "Power limits", "change a power limit or the performance profile", [new(Reg.Pl1, 0xFF), new(Reg.Pl2, 0xFF)]),
        Curve = new("curve", "Custom fan curves", "change the fan table or the performance profile",
            [.. Table, new(Reg.FanTableSplit, 0x80), new(Reg.FanTableEnable, 0x04), new(Reg.FanMode, 0x40)], Table, new(Reg.Support6, 0x40)),
        ChargeProfile = New("profile", "Charging profile", "switch the charging profile", [new(Reg.ChargeProfile, 0x30)], new(Reg.Support6, 0x08)),
        ChargeLimit = New("limit", "Charge limit", "change the battery charge limit", [new(Reg.ChargeLimit, 0x7F)]),
        Lightbar = New("lightbar", "Lightbar", "change the lightbar colour or turn it off",
            [new(Reg.LightbarControl, 0x84), new(Reg.LightbarRed, 0xFF), new(Reg.LightbarGreen, 0xFF), new(Reg.LightbarBlue, 0xFF)]),
        Keyboard = new("keyboard", "Single-colour keyboard", "change the keyboard colour",
            [new(Reg.KeyboardRed, 0xFF), new(Reg.KeyboardGreen, 0xFF), new(Reg.KeyboardBlue, 0xFF), new(Reg.KeyboardStatus, 0xF2), new(Reg.Trigger, 0x20)],
            [new(Reg.KeyboardRed, 0xFF), new(Reg.KeyboardGreen, 0xFF), new(Reg.KeyboardBlue, 0xFF)], new(Reg.Support2, 0x04));

    public static readonly Feature[] All = [Mode, Boost, Power, Curve, ChargeProfile, ChargeLimit, Lightbar, Keyboard];

    static Bits[] Table => [.. Enumerable.Range(Reg.CpuTable, Reg.TableWritableEnd - Reg.CpuTable + 1).Select(a => new Bits((ushort)a, 0xFF))];
    static Feature New(string id, string title, string how, Bits[] writes, Bits? support = null) => new(id, title, how, writes, writes, support);
    public override string ToString() => Title;
}

public sealed record LogEntry(DateTime Time, string Text);

/// <summary>Everything that touches the controller goes through here, so the safety rules live in one place.</summary>
public sealed partial class Controller : IDisposable
{
    sealed class State
    {
        public HashSet<string> Confirmed { get; set; } = [];
        public Dictionary<ushort, byte> Original { get; set; } = [];
        public HashSet<byte> GpuModesSeen { get; set; } = [];
        public FanProfile? Fans { get; set; }
        public Dictionary<string, FanProfile> FanProfiles { get; set; } = [];
        public int[]? PowerLimits { get; set; }
        public LearnedFans? Learned { get; set; }
        public bool Learning { get; set; }
        public bool FastFans { get; set; } = true;
    }

    static readonly string[] VendorProcesses = ["GCUService", "GCUBridge", "SystrayComponent", "GamingCenter3_Cross", "ControlCenterU", "GamingCenterU"];
    static readonly Bits AppControl = new(Reg.ApOem, 0x01);

    readonly IEc _ec;
    readonly Lock _gate = new();
    readonly string _folder, _statePath;
    readonly State _state;
    readonly List<LogEntry> _log = [];
    readonly Func<string?> _vendorRunning;
    bool _wrote, _curveActive;

    public byte ProjectId { get; }
    public string? ProjectName { get; }
    public string Board { get; } = Bios("BaseBoardProduct");
    public string Product { get; } = Bios("SystemProductName");
    public bool IsDemo => _ec is SimulatedEc;
    public string Folder => _folder;

    public Controller(IEc ec, string? folder = null, Func<string?>? vendorRunning = null, IFirmware? firmware = null, bool? amd = null)
    {
        _ec = ec;
        _firmware = firmware ?? (IsDemo ? new SimulatedFirmware() : new WindowsFirmware());
        _amd = amd ?? (IsDemo || CpuIsAmd());
        _vendorRunning = vendorRunning ?? FindVendorProcess;
        _folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ControlCenterNative");
        Directory.CreateDirectory(_folder);
        ProjectId = ec.Read(Reg.ProjectId);
        ProjectName = Reg.ProjectName(ProjectId);
        // Confirmations and saved originals belong to one machine type and never carry over from the demo.
        var key = string.Concat($"{ec.Name}-{ProjectId:X2}-{Board}".Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_'));
        _statePath = Path.Combine(_folder, key + ".json");
        try { _state = File.Exists(_statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_statePath)) ?? new() : new(); }
        catch (JsonException)
        {
            // Damaged, for example by a power cut. Keep it aside and start with everything locked.
            File.Move(_statePath, _statePath + ".damaged", overwrite: true);
            _state = new();
        }
    }

    static string Bios(string value) =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", value, null) as string ?? "unknown";

    static string? FindVendorProcess()
    {
        string? found = null;
        foreach (var process in Process.GetProcesses())
            using (process)
                if (VendorProcesses.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase)) found = process.ProcessName;
        return found;
    }

    public string? VendorProcess => _vendorRunning();
    public byte Read(ushort address) => _ec.Read(address);
    public bool HasOriginals { get { lock (_gate) return _state.Original.Count > 0; } }
    public LogEntry[] Log { get { lock (_log) return [.. _log]; } }

    public bool IsSupported(Feature feature) => feature.Support is not { } s || (Read(s.Address) & s.Mask) != 0;

    /// <summary>Null when the feature may be used, otherwise why it is locked.</summary>
    public string? WhyLocked(Feature feature)
    {
        if (ProjectName is null) return $"This laptop model (0x{ProjectId:X2}) isn't recognised.";
        if (!IsSupported(feature)) return "This laptop doesn't report support for it.";
        lock (_gate)
            if (!_state.Confirmed.Contains(feature.Id)) return "Not confirmed on this laptop yet. Use Diagnostics > Confirm controls.";
        return null;
    }

    static bool Proves(Feature feature, IEnumerable<Change> changes) =>
        changes.Any(c => feature.Proof.Any(p => p.Address == c.Address && ((c.Before ^ c.After) & p.Mask) != 0));

    /// <summary>Unlocks every supported feature whose own registers are among the changes, and returns the newly unlocked ones.</summary>
    public List<Feature> ConfirmAll(IReadOnlyCollection<Change> changes)
    {
        var proven = Feature.All.Where(f => Proves(f, changes) && IsSupported(f) && WhyLocked(f) is not null).ToList();
        foreach (var feature in proven) Confirm(feature, changes);
        return proven;
    }

    public void Confirm(Feature feature, IEnumerable<Change> changes)
    {
        if (!Proves(feature, changes))
            throw new InvalidOperationException($"None of the registers for \"{feature.Title}\" changed, so it stays locked.");
        lock (_gate)
        {
            _state.Confirmed.Add(feature.Id);
            Save();
        }
        AddLog($"Confirmed: {feature.Title}");
    }

    /// <summary>Checks the safety rules, saves the current values, then runs the writes.</summary>
    public void Apply(Feature feature, Action<Writer> writes)
    {
        lock (_gate)
        {
            if (WhyLocked(feature) is { } reason) throw new InvalidOperationException(reason);
            StopIfVendorRunning();
            foreach (var (address, _) in feature.Writes.Append(AppControl))
                if (address != Reg.Trigger && !_state.Original.ContainsKey(address)) _state.Original[address] = Read(address);
            Save(); // On disk before the first write, so a crash can't lose the originals.
            AddLog($"Applying: {feature.Title}");
            _wrote = true;
            var writer = new Writer(this, [.. feature.Writes, AppControl]);
            writer.Set(AppControl.Address, 1, AppControl.Mask);
            writes(writer);
        }
    }

    void StopIfVendorRunning()
    {
        if (VendorProcess is { } name)
            throw new InvalidOperationException($"The original Control Center is running ({name}). Close it first, so the two don't fight over the fans.");
    }

    /// <summary>Uses curves the user chose, so learning stops.</summary>
    public void ApplyFanCurves(FanProfile fans) => ApplyFanCurves(fans, learned: null);

    void ApplyFanCurves(FanProfile fans, LearnedFans? learned)
    {
        if (fans.Problem is { } problem) throw new ArgumentException(problem);
        byte[] cpuTable = FanCurve.ToTable(fans.Cpu, fans.Gap), gpuTable = FanCurve.ToTable(fans.Gpu, fans.Gap);
        lock (_gate)
        {
            Apply(Feature.Curve, w => WriteCurves(w, cpuTable, gpuTable));
            (_state.Fans, _state.Learning, _state.Learned) = (fans, learned is not null, learned ?? _state.Learned);
            Save();
        }
    }

    void WriteCurves(Writer w, byte[] cpuTable, byte[] gpuTable)
    {
        // The table is off while it is being written, so a failure part-way leaves automatic cooling on.
        w.Set(Reg.FanTableEnable, 0, 0x04);
        _curveActive = false;
        w.Set(Reg.FanMode, 0, 0x40);
        for (var i = 0; i < cpuTable.Length; i++)
        {
            w.Set((ushort)(Reg.CpuTable + i), cpuTable[i]);
            if (Reg.GpuTable + i <= Reg.TableWritableEnd) w.Set((ushort)(Reg.GpuTable + i), gpuTable[i]);
        }
        w.Set(Reg.FanTableSplit, 0x80, 0x80);
        _curveActive = true;
        w.Set(Reg.FanTableEnable, 0x04, 0x04);
    }

    public void AutomaticFans()
    {
        lock (_gate)
        {
            (_state.Fans, _state.Learning) = (null, false);
            Save();
            Apply(Feature.Curve, w => w.Set(Reg.FanTableEnable, 0, 0x04));
            _curveActive = false;
        }
    }

    /// <summary>Highest power limit allowed: the controller's own gaming default. Null when it doesn't report one.</summary>
    public int? PowerCap(ushort defaultRegister) => Read(defaultRegister) is var cap and >= 5 and < 255 ? cap : null;

    public void SetPowerLimits(int pl1, int pl2)
    {
        if (PowerCap(Reg.Pl1Default) is not { } cap1 || PowerCap(Reg.Pl2Default) is not { } cap2)
            throw new InvalidOperationException("The controller doesn't report its default power limits, so there's no safe maximum.");
        if (pl1 < 5 || pl1 > cap1 || pl2 < pl1 || pl2 > cap2)
            throw new ArgumentException($"Use 5-{cap1} W sustained and up to {cap2} W short-term, with short-term at least as high as sustained.");
        lock (_gate)
        {
            Apply(Feature.Power, w => { w.Set(Reg.Pl1, (byte)pl1); w.Set(Reg.Pl2, (byte)pl2); });
            _state.PowerLimits = [pl1, pl2];
            Save();
        }
    }

    /// <summary>Puts back every value saved before this app first changed it.</summary>
    public void RestoreOriginals()
    {
        lock (_gate)
        {
            StopIfVendorRunning();
            AddLog("Restoring original values");
            PutBack(new Writer(this, [.. Feature.All.SelectMany(f => f.Writes), AppControl]), _state.Original);
            _state.Original.Clear();
            (_state.Fans, _state.PowerLimits, _state.Learning) = (null, null, false);
            _curveActive = _wrote = _heatBoost = false;
            Save();
        }
    }

    static void PutBack(Writer writer, Dictionary<ushort, byte> values)
    {
        // Automatic cooling first; the table switch and app control go back last.
        if (values.ContainsKey(Reg.FanTableEnable)) writer.Set(Reg.FanTableEnable, 0, 0x04);
        foreach (var (address, value) in values.OrderBy(o => o.Key == Reg.ApOem ? 2 : o.Key == Reg.FanTableEnable ? 1 : 0))
        {
            // The keyboard only takes a brightness when its apply bit (0x10) is set, and the controller may clear that bit.
            var isKeyboard = address == Reg.KeyboardStatus;
            writer.Set(address, isKeyboard ? (byte)(value | 0x10) : value, writer.MaskFor(address), readBack: !isKeyboard);
        }
        if (values.ContainsKey(Reg.KeyboardRed)) writer.Set(Reg.Trigger, 0x20, 0x20, readBack: false);
    }

    /// <summary>On exit, hands fan control back to the laptop's own automatic mode.</summary>
    public void Release()
    {
        StopCheck(); // It holds the lock below until it has put its values back.
        lock (_gate)
        {
            if (!_wrote || VendorProcess is not null) return;
            var writer = new Writer(this, [.. Feature.Curve.Writes, AppControl]);
            if (_curveActive) writer.Set(Reg.FanTableEnable, 0, 0x04);
            if (_heatBoost) writer.Set(Reg.FanMode, 0, 0x40);
            writer.Set(AppControl.Address, 0, AppControl.Mask);
            _wrote = _curveActive = _heatBoost = false;
        }
    }

    /// <summary>Demo only: stands in for the original app changing a setting.</summary>
    public void SimulateChanges()
    {
        if (!IsDemo) return;
        foreach (var bits in Feature.All.Select(f => f.Proof[0])) _ec.Write(bits.Address, (byte)(Read(bits.Address) ^ bits.Mask));
    }

    void Save()
    {
        var temporary = _statePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_state));
        File.Move(temporary, _statePath, overwrite: true);
    }

    /// <summary>Adds a line to the write log for hardware that isn't behind the controller.</summary>
    public void Note(string text) => AddLog(text);

    void AddLog(string text)
    {
        var entry = new LogEntry(DateTime.Now, text);
        lock (_log) _log.Add(entry);
        File.AppendAllText(Path.Combine(_folder, "log.txt"), $"{entry.Time:s} [{_ec.Name}] {text}{Environment.NewLine}");
    }

    public void Dispose() => _ec.Dispose();

    /// <summary>Writes only the bits it was given, and checks that each write stuck.</summary>
    public sealed class Writer
    {
        readonly Controller _owner;
        readonly Bits[] _allowed;
        internal Writer(Controller owner, Bits[] allowed) => (_owner, _allowed) = (owner, allowed);

        internal byte MaskFor(ushort address) => (byte)_allowed.Where(b => b.Address == address).Aggregate(0, (m, b) => m | b.Mask);

        public void Set(ushort address, byte value, byte mask = 0xFF, bool readBack = true)
        {
            if ((MaskFor(address) & mask) != mask) throw new InvalidOperationException($"Writing 0x{address:X3} isn't allowed here.");
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = _owner.Read(address);
                var after = (byte)(before & ~mask | value & mask);
                if (readBack && before == after) return;
                _owner.AddLog($"0x{address:X3} {Reg.NameOf(address)}: {before:X2} -> {after:X2}");
                _owner._ec.Write(address, after);
                Thread.Sleep(6); // Linux's driver waits this long between accesses.
                if (!readBack || (_owner.Read(address) & mask) == (value & mask)) return;
            }
            _owner.AddLog($"0x{address:X3} did not keep its new value");
            throw new EcException($"The controller didn't accept a change to 0x{address:X3} ({Reg.NameOf(address)}).");
        }
    }
}
