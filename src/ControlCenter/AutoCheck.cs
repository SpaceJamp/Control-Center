namespace ControlCenter;

public sealed record CheckResult(Feature Feature, bool Works, string Detail);

/// <summary>Tests each control by changing it briefly, watching what happens, and putting the old value back.</summary>
public sealed partial class Controller
{
    const string Kept = "Confirmed: the laptop kept the new value", FansResponded = "Confirmed: the fans responded";
    CancellationTokenSource? _check;

    /// <summary>How long to wait between looks at the hardware. Tests shorten it.</summary>
    public int CheckPauseMs { get; set; } = 500;

    public void StopCheck() => _check?.Cancel();

    public void AutoCheck(Action<CheckResult> report)
    {
        lock (_gate)
        {
            if (ProjectName is null) throw new InvalidOperationException($"This laptop model (0x{ProjectId:X2}) isn't recognised.");
            using var stop = _check = new CancellationTokenSource();
            AddLog("Automatic check started");
            try
            {
                if (_heatBoost) SetFanBoost(false); // Fans already at full speed would spoil the fan tests.
                // Fan boost goes last, so its noise doesn't upset the fan curve test.
                foreach (var feature in Feature.All.OrderBy(f => f == Feature.Boost))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    StopIfVendorRunning();
                    var result = IsSupported(feature) ? CheckOne(feature, stop.Token) : new(feature, false, "Not on this laptop");
                    AddLog($"Automatic check, {feature.Title}: {result.Detail}");
                    if (result.Works && _state.Confirmed.Add(feature.Id)) Save();
                    report(result);
                }
            }
            finally { _check = null; }
        }
    }

    CheckResult CheckOne(Feature feature, CancellationToken stop)
    {
        Bits[] allowed = [.. feature.Writes, AppControl];
        var before = allowed.Select(b => b.Address).Where(a => a != Reg.Trigger).Distinct().ToDictionary(a => a, Read);
        // Saved to disk first, so "Restore original values" still works if the app is killed part-way.
        var added = before.Keys.Where(a => _state.Original.TryAdd(a, before[a])).ToList();
        Save();
        var (wrote, curveActive) = (_wrote, _curveActive);
        _wrote = true;
        var writer = new Writer(this, allowed);
        CheckResult result;
        try
        {
            writer.Set(AppControl.Address, 1, AppControl.Mask);
            result = new(feature, true, Try(feature, writer, stop));
        }
        catch (Exception e) when (e is EcException or InvalidOperationException) { result = new(feature, false, $"Not confirmed: {e.Message}"); }
        finally { PutBack(writer, before); }
        (_wrote, _curveActive) = (wrote, curveActive);
        foreach (var address in added) _state.Original.Remove(address);
        Save();
        return result;
    }

    /// <summary>Makes one safe change and returns what proved it. Throws when nothing did.</summary>
    string Try(Feature feature, Writer w, CancellationToken stop)
    {
        // Writes a value that differs from the current one, and checks that it is still there two seconds later.
        void Hold(params (ushort Address, int Value, int Otherwise, byte Mask)[] changes)
        {
            var written = changes.Select(c => (c.Address, Value: (byte)((Read(c.Address) & c.Mask) == c.Value ? c.Otherwise : c.Value), c.Mask)).ToArray();
            foreach (var (address, value, mask) in written) w.Set(address, value, mask);
            if (feature == Feature.Keyboard) w.Set(Reg.Trigger, 0x20, 0x20, readBack: false);
            Pause(4, stop);
            foreach (var (address, value, mask) in written)
                if ((Read(address) & mask) != value) throw new EcException("The laptop changed it back.");
        }

        if (feature == Feature.Mode) Hold((Reg.FanMode, 0x00, 0xA0, 0xB0)); // Never Overboost.
        else if (feature == Feature.ChargeProfile) Hold((Reg.ChargeProfile, 0x10, 0x00, 0x30));
        else if (feature == Feature.ChargeLimit) Hold((Reg.ChargeLimit, 80, 90, 0x7F));
        else if (feature == Feature.Lightbar) Hold((Reg.LightbarGreen, 20, 30, 0xFF), (Reg.LightbarControl, 0, 0, 0x84));
        else if (feature == Feature.Keyboard) Hold((Reg.KeyboardGreen, 20, 30, 0xFF));
        else if (feature == Feature.Power)
        {
            if (PowerCap(Reg.Pl1Default) is not { } cap1 || PowerCap(Reg.Pl2Default) is not { } cap2) throw new InvalidOperationException("The laptop doesn't report its default limits.");
            Hold((Reg.Pl1, cap1, Math.Max(5, cap1 - 5), 0xFF), (Reg.Pl2, cap2, Math.Max(5, cap2 - 5), 0xFF));
        }
        else if (feature == Feature.Curve) { TryCurve(w, stop); return FansResponded; }
        else { TryBoost(w, stop); return FansResponded; }
        return Kept;
    }

    void TryCurve(Writer w, CancellationToken stop)
    {
        var start = Sample.Read(this);
        if (start.CpuTemp >= 86 || start.GpuTemp >= 86) throw new InvalidOperationException("The laptop is too hot to tell. Let it cool, then check again.");
        // Far enough from the current speed to see a difference, and never slow. A warm laptop only gets faster fans than it has now.
        var warm = start.CpuTemp >= 72 || start.GpuTemp >= 72;
        var target = warm ? (start.Fan1Percent >= 73 ? 100 : 85) : Math.Abs(start.Fan1Percent - 50) < 12 ? 70 : 50;
        List<FanPoint> curve = [new() { Temperature = 0, Percent = target }, new() { Temperature = 80, Percent = Math.Max(target, 80) }, new() { Temperature = 88, Percent = 100 }];
        WriteCurves(w, FanCurve.ToTable(curve), FanCurve.ToTable(curve));
        var direction = Math.Sign(target - start.Fan1Percent);
        WaitFor(s => Math.Abs(s.Fan1Percent - target) <= 4 && Math.Abs(s.Fan2Percent - target) <= 4 && (s.Fan1Rpm - start.Fan1Rpm) * direction > 150,
            $"The fans didn't settle at {target}%.", stop);
    }

    void TryBoost(Writer w, CancellationToken stop)
    {
        var start = Sample.Read(this);
        if (start.Fan1Percent >= 85) throw new InvalidOperationException("The fans are already near full speed. Let the laptop cool, then check again.");
        w.Set(Reg.FanMode, 0x40, 0x40);
        WaitFor(s => s.Fan1Rpm > start.Fan1Rpm * 1.15 + 100, "The fans didn't speed up.", stop);
    }

    /// <summary>Up to 40 seconds, because the laptop changes fan speed by only about 1.5% a second.</summary>
    void WaitFor(Func<Sample, bool> done, string otherwise, CancellationToken stop)
    {
        var inARow = 0;
        for (var i = 0; i < 80; i++)
        {
            Pause(1, stop);
            inARow = done(Sample.Read(this)) ? inARow + 1 : 0;
            if (inARow == 2) return;
        }
        throw new EcException(otherwise);
    }

    void Pause(int times, CancellationToken stop)
    {
        stop.WaitHandle.WaitOne(times * CheckPauseMs);
        stop.ThrowIfCancellationRequested();
    }
}
