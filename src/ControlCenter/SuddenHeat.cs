namespace ControlCenter;

/// <summary>Notices when the CPU or GPU suddenly starts working hard, from about one temperature reading a second.</summary>
public sealed class SuddenHeat
{
    // 10 °C within six seconds; ordinary swings are slower. Three readings in a row, because opening an app heats the CPU for a second or two.
    const int Rise = 10, Confirm = 3, WithinSeconds = 6, CalmSeconds = 10, CpuHot = 70, GpuHot = 62, CooledBy = 5;
    readonly List<(DateTime Time, int Cpu, int Gpu)> _last = [];
    int _calm;

    /// <summary>What heated up, until both have been cool for ten seconds. Null when nothing has.</summary>
    public string? Cause { get; private set; }

    public string? Observe(DateTime time, int cpu, int gpu)
    {
        if (_last.Count > 0 && time - _last[^1].Time > TimeSpan.FromSeconds(5)) _last.Clear(); // It was asleep, so an old reading says nothing about a rise.
        _last.Add((time, cpu, gpu));
        // By the clock, because readings come late while the controller is busy.
        if (_last.Count > Confirm) { var from = _last[^Confirm].Time.AddSeconds(-WithinSeconds); _last.RemoveAll(r => r.Time < from); }
        if (Cause is null)
        {
            Cause = Jumped(r => r.Cpu, CpuHot) ? "CPU" : Jumped(r => r.Gpu, GpuHot) ? "GPU" : null;
            _calm = 0;
        }
        else
        {
            _calm = cpu <= CpuHot - CooledBy && gpu <= GpuHot - CooledBy ? _calm + 1 : 0;
            if (_calm >= CalmSeconds) { Cause = null; _last.Clear(); }
        }
        return Cause;
    }

    bool Jumped(Func<(DateTime Time, int Cpu, int Gpu), int> part, int hot)
    {
        if (_last.Count <= Confirm) return false;
        var before = _last.SkipLast(Confirm).Select(part).Where(t => t > 0).DefaultIfEmpty(int.MaxValue).Min(); // 0 means asleep.
        return _last.TakeLast(Confirm).All(r => part(r) >= hot && part(r) - Rise >= before);
    }
}

/// <summary>
/// Answers sudden heat with fan boost. The laptop's own automatic mode and its fan tables both speed up by only about 1.5% a second;
/// fan boost is immediate. It stays on until things are cool, because the fans fall to 30% when it goes off.
/// </summary>
public sealed partial class Controller
{
    readonly SuddenHeat _heat = new();
    bool _heatAnswered, _heatBoost;

    public bool FastFans
    {
        get { lock (_gate) return _state.FastFans; }
        set { lock (_gate) { _state.FastFans = value; Save(); } }
    }

    /// <summary>What made the fans go to full speed, or null.</summary>
    public string? HeatCause => _heatBoost ? _heat.Cause : null;

    /// <summary>Call every second.</summary>
    public void RespondToHeat(DateTime? time = null)
    {
        if (_check is not null) return;
        lock (_gate)
        {
            var hot = _heat.Observe(time ?? DateTime.Now, Read(Reg.CpuTemp), Read(Reg.GpuTemp)) is not null && _state.FastFans && WhyLocked(Feature.Boost) is null;
            var boosting = (Read(Reg.FanMode) & 0x40) != 0;
            if (!boosting) _heatBoost = false; // The user, new curves or sleep turned it off. It stays off until the next sudden heat.
            if (hot && !_heatAnswered && !boosting) { Boost(true); _heatBoost = true; }
            else if (!hot && _heatBoost) { Boost(false); _heatBoost = false; }
            _heatAnswered = hot; // Not reached after a failed write, so that is tried again.
        }
    }

    /// <summary>For the user's own choice, which sudden heat then leaves alone.</summary>
    public void SetFanBoost(bool on) { lock (_gate) { Boost(on); _heatBoost = false; } }

    void Boost(bool on) => Apply(Feature.Boost, w => w.Set(Reg.FanMode, (byte)(on ? 0x40 : 0), 0x40));
}
