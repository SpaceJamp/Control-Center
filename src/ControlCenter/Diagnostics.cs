using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ControlCenter;

public sealed record Change(ushort Address, byte Before, byte After, DateTime Time)
{
    public string Register => $"0x{Address:X3}";
    public string Name => Reg.NameOf(Address);
    public string From => $"{Before:X2}  {Before:b8}";
    public string To => $"{After:X2}  {After:b8}";
}

/// <summary>Finds which registers an action changes, ignoring those that move on their own.</summary>
public sealed class Recorder(Controller controller)
{
    readonly Dictionary<ushort, byte> _last = [];
    // Sensors, including two seen moving by themselves on a GM5ZxxO board: 0x73A (copies the CPU temperature) and 0x6CE.
    readonly HashSet<ushort> _noisy =
    [
        Reg.CpuTemp, Reg.GpuTemp, Reg.Fan1RpmHigh, Reg.Fan1RpmLow, Reg.Fan2RpmHigh, Reg.Fan2RpmLowLinux, Reg.Fan2RpmLowVendor,
        Reg.Fan1Duty, Reg.Fan2Duty, 0x434, 0x435, 0x436, 0x437, 0x438, 0x439, 0x4A2, 0x6CE, 0x73A,
    ];
    public List<Change> Changes { get; } = [];
    public int Ignored => _noisy.Count;

    public void Baseline(int passes = 4, int pauseMs = 700)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            if (pass > 0) Thread.Sleep(pauseMs);
            foreach (var address in Reg.Scannable)
            {
                var value = controller.Read(address);
                if (_last.TryGetValue(address, out var old) && old != value) _noisy.Add(address);
                _last[address] = value;
            }
        }
    }

    /// <summary>One pass over the registers; returns what changed since the last one.</summary>
    public List<Change> Poll()
    {
        var found = new List<Change>();
        foreach (var address in Reg.Scannable)
        {
            if (_noisy.Contains(address)) continue;
            var value = controller.Read(address);
            if (value != _last[address]) found.Add(new(address, _last[address], value, DateTime.Now));
            _last[address] = value;
        }
        Changes.AddRange(found);
        return found;
    }
}

public sealed record Sample(DateTime Time, int CpuTemp, int GpuTemp, int Fan1Rpm, int Fan2Rpm, int Fan1Percent, int Fan2Percent, byte Mode, byte AppOem, byte BatteryAlert)
{
    public static Sample Read(Controller c)
    {
        byte high1 = c.Read(Reg.Fan1RpmHigh), high2 = c.Read(Reg.Fan2RpmHigh);
        return new(DateTime.Now, c.Read(Reg.CpuTemp), c.Read(Reg.GpuTemp),
            high1 << 8 | c.Read(Reg.Fan1RpmLow), high2 << 8 | c.Read(Reg.Fan2RpmLowLinux),
            c.Read(Reg.Fan1Duty) / 2, c.Read(Reg.Fan2Duty) / 2, c.Read(Reg.FanMode), c.Read(Reg.ApOem), c.Read(Reg.BatteryAlert));
    }
}

public enum Result { Ok, Info, Warning, Fault }
public sealed record Check(Result Result, string Name, string Detail);

public static class Diagnostics
{
    static string DescribeFans(Controller c)
    {
        if (!c.CurveActive || c.SavedFans is not { } fans) return "Automatic";
        static string Curve(List<FanPoint> points) => string.Join(", ", points.Select(p => $"{p.Temperature} °C {p.Percent}%"));
        var (learned, on) = c.Learned;
        return $"{(on ? $"Learning auto, aiming for {learned!.Target} °C, {learned.Changes} changes so far. Last minute: {c.LearnStatus}" : "Your custom curves")}. Gap {fans.Gap} °C. CPU fan: {Curve(fans.Cpu)}. GPU fan: {Curve(fans.Gpu)}.";
    }

    const int FaultSamples = 5;

    /// <param name="usbKeyboard">What is known about the RGB keyboard, or null when there is none.</param>
    public static List<Check> Run(Controller c, IReadOnlyList<Sample> history, string? usbKeyboard = null)
    {
        var checks = new List<Check>();
        void Add(Result result, string name, string detail) => checks.Add(new(result, name, detail));

        Add(c.IsDemo ? Result.Info : Result.Ok, "Driver", c.IsDemo ? "Demo mode: every value here is simulated." : "The vendor driver is installed and answering.");
        Add(c.ProjectName is null ? Result.Warning : Result.Ok, "Laptop model", $"{c.ProjectName ?? "Not recognised"} (0x{c.ProjectId:X2}), board {c.Board}, product {c.Product}");
        var vendor = c.VendorProcess;
        Add(vendor is null ? Result.Ok : Result.Warning, "Original Control Center", vendor is null ? "Not running." : $"Running ({vendor}). Writes are blocked until it's closed; recording still works.");

        var lights = IteKeyboard.Seen();
        Add(Result.Info, "USB lighting devices", lights.Length == 0 ? "None found." : string.Join(", ", lights));

        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) c.Read(Reg.ProjectId);
        var ms = timer.Elapsed.TotalMilliseconds / 20;
        Add(ms > 50 ? Result.Warning : Result.Ok, "Controller response", $"{ms:0.0} ms per read");

        // The controller must not hand back a constant or the address itself.
        var values = Reg.Scannable.Where((_, i) => i % 8 == 0).Select(c.Read).Distinct().Count();
        Add(values < 3 ? Result.Fault : Result.Ok, "Register data", values < 3 ? "Nearly every register reads the same, so the readings can't be trusted." : $"{values} different values in a sample");

        if (history.Count == 0) Add(Result.Info, "Sensors", "No readings yet.");
        else
        {
            var last = history[^1];
            var recent = history.TakeLast(FaultSamples).ToArray();
            bool Lasting(Func<Sample, bool> test) => recent.Length == FaultSamples && recent.All(test);

            Add(last.CpuTemp is < 5 or > 110 ? Result.Fault : last.CpuTemp >= 95 ? Result.Warning : Result.Ok, "CPU temperature", last.CpuTemp is < 5 or > 110 ? $"{last.CpuTemp} °C isn't a believable reading." : $"{last.CpuTemp} °C");
            Add(last.GpuTemp > 110 ? Result.Fault : last.GpuTemp >= 90 ? Result.Warning : last.GpuTemp == 0 ? Result.Info : Result.Ok, "GPU temperature", last.GpuTemp == 0 ? "Reads 0: the GPU is probably asleep or not fitted." : $"{last.GpuTemp} °C");
            void Fan(string name, Func<Sample, int> rpm, Func<Sample, int> percent)
            {
                if (Lasting(s => percent(s) >= 25 && rpm(s) == 0)) Add(Result.Fault, name, $"Not turning although it is set to {percent(last)}%.");
                else Add(rpm(last) > 10000 ? Result.Warning : Result.Ok, name, $"{rpm(last)} rpm at {percent(last)}%" + (rpm(last) > 10000 ? " (too high to be believable)" : ""));
            }
            Fan("Fan 1", s => s.Fan1Rpm, s => s.Fan1Percent);
            Fan("Fan 2", s => s.Fan2Rpm, s => s.Fan2Percent);
            if (Lasting(s => s.CpuTemp >= 85 && s.Fan1Percent < 30 && s.Fan2Percent < 30)) Add(Result.Fault, "Cooling", "The CPU is hot but the fans are slow.");
            if (recent.Length == FaultSamples && history.Count >= 60 && history.All(s => s.CpuTemp == last.CpuTemp)) Add(Result.Warning, "CPU sensor", "Hasn't moved for at least a minute; it may be stuck.");
            Add((last.AppOem & 0x20) != 0 ? Result.Fault : Result.Ok, "Controller's fan alarm", (last.AppOem & 0x20) != 0 ? "The controller reports a fan fault." : "Clear");
            Add(last.BatteryAlert != 0 ? Result.Warning : Result.Ok, "Controller's battery alarm", last.BatteryAlert != 0 ? $"Code 0x{last.BatteryAlert:X2}" : "Clear");
        }

        byte vendorLow = c.Read(Reg.Fan2RpmLowVendor), linuxLow = c.Read(Reg.Fan2RpmLowLinux);
        Add(Result.Info, "Fan control", DescribeFans(c));
        Add(Result.Info, "Fan 2 speed address", $"The vendor uses 0x46B (now {vendorLow}); Linux uses 0x46D (now {linuxLow}). This app uses 0x46D.");

        byte s1 = c.Read(Reg.Support1), s2 = c.Read(Reg.Support2), s6 = c.Read(Reg.Support6);
        Add(Result.Info, "Reported features", string.Join(", ", new[]
        {
            (s1 & 0x40) != 0 ? "lightbar" : null, (s1 & 0x80) != 0 ? "fan boost" : null, (s2 & 0x04) != 0 ? "single-colour keyboard" : null,
            (s6 & 0x08) != 0 ? "charging profiles" : null, (s6 & 0x40) != 0 ? "custom fan curves" : null,
        }.Where(f => f is not null).DefaultIfEmpty("none")) + $"  (raw {s1:X2} {s2:X2} {s6:X2})");
        foreach (var feature in Feature.All.Where(f => usbKeyboard is null || f != Feature.Keyboard || c.IsSupported(f)))
            Add(Result.Info, $"Control: {feature.Title}", c.WhyLocked(feature) ?? "Unlocked");
        if (usbKeyboard is not null) Add(Result.Info, "Control: RGB keyboard", usbKeyboard);
        try
        {
            var (mode, hybrid, dgpu) = c.GpuState();
            Add(Result.Info, "Control: Graphics mode", $"Set to {mode?.ToString() ?? "an unknown mode"}. Hybrid: {hybrid ?? "Unlocked"} dGPU: {dgpu ?? "Unlocked"}");
        }
        catch (Exception e) { Add(Result.Info, "Control: Graphics mode", e.Message); }
        try { Add(Result.Info, "Lights saved in the firmware", c.FirmwareLights()); }
        catch (Exception e) { Add(Result.Info, "Lights saved in the firmware", e.Message); }
        Add(Result.Info, "Battery", Battery.Describe());
        return checks;
    }

    /// <summary>Only named registers are listed, because unnamed ones could hold a serial number.</summary>
    public static string Report(Controller c, IReadOnlyList<Sample> history, IEnumerable<Change> changes, string? usbKeyboard = null)
    {
        var text = new StringBuilder();
        text.AppendLine($"Control Center diagnostics, {DateTime.Now:yyyy-MM-dd HH:mm:ss}, app {typeof(Diagnostics).Assembly.GetName().Version?.ToString(3)}, Windows {Environment.OSVersion.Version}");
        text.AppendLine().AppendLine("CHECKS");
        foreach (var check in Run(c, history, usbKeyboard)) text.AppendLine($"[{check.Result}] {check.Name}: {check.Detail}");
        text.AppendLine().AppendLine("REGISTERS");
        foreach (var address in Reg.Scannable.Where(a => Reg.NameOf(a) != "")) text.AppendLine($"0x{address:X3} {c.Read(address):X2} {Reg.NameOf(address)}");
        text.AppendLine().AppendLine("RECORDED CHANGES");
        foreach (var change in changes) text.AppendLine($"{change.Time:HH:mm:ss.fff} {change.Register} {change.Before:X2} -> {change.After:X2} {change.Name}");
        text.AppendLine().AppendLine("READINGS (time, CPU °C, GPU °C, fan 1 rpm, fan 2 rpm, fan 1 %, fan 2 %)");
        foreach (var s in history) text.AppendLine($"{s.Time:HH:mm:ss} {s.CpuTemp} {s.GpuTemp} {s.Fan1Rpm} {s.Fan2Rpm} {s.Fan1Percent} {s.Fan2Percent}");
        text.AppendLine().AppendLine("WRITE LOG");
        foreach (var entry in c.Log) text.AppendLine($"{entry.Time:HH:mm:ss.fff} {entry.Text}");
        return text.ToString();
    }
}

public static class Battery
{
    [StructLayout(LayoutKind.Sequential)]
    struct State { public byte AcOnLine, BatteryPresent, Charging, Discharging, S1, S2, S3, Tag; public uint MaxCapacity, RemainingCapacity; public int Rate; public uint EstimatedTime, Alert1, Alert2; }

    [DllImport("powrprof")]
    static extern uint CallNtPowerInformation(int level, nint input, uint inputSize, out State output, uint outputSize);

    public static string Describe()
    {
        const int SystemBatteryState = 5;
        if (CallNtPowerInformation(SystemBatteryState, 0, 0, out var s, (uint)Marshal.SizeOf<State>()) != 0) return "Windows couldn't read the battery.";
        if (s.BatteryPresent == 0 || s.MaxCapacity == 0) return "No battery found.";
        var state = s.Charging != 0 ? "charging" : s.Discharging != 0 ? "discharging" : "idle";
        return $"{100.0 * s.RemainingCapacity / s.MaxCapacity:0}%, {state}, {Math.Abs(s.Rate) / 1000.0:0.0} W, {(s.AcOnLine != 0 ? "plugged in" : "on battery")}";
    }
}
