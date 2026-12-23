namespace ControlCenter;

/// <summary>Remembers fan curves and power limits, because the laptop forgets them when it restarts or this app closes.</summary>
public sealed partial class Controller
{
    /// <summary>The curves to put back, or null when the laptop should control the fans.</summary>
    public FanProfile? SavedFans { get { lock (_gate) return _state.Fans; } }
    public bool CurveActive => _curveActive;
    public string[] FanProfileNames { get { lock (_gate) return [.. FanProfile.Presets.Keys, .. _state.FanProfiles.Keys.Order(StringComparer.CurrentCultureIgnoreCase)]; } }

    public FanProfile FanProfileNamed(string name)
    {
        if (FanProfile.Presets.TryGetValue(name, out var preset)) return preset;
        lock (_gate) return _state.FanProfiles.GetValueOrDefault(name) ?? throw new InvalidOperationException("Choose a fan profile first.");
    }

    public void SaveFanProfile(string name, FanProfile profile)
    {
        if (name == "") throw new InvalidOperationException("Type a name for the profile first.");
        if (FanProfile.Presets.ContainsKey(name)) throw new InvalidOperationException($"\"{name}\" is built in. Use another name.");
        lock (_gate) { _state.FanProfiles[name] = profile; Save(); }
    }

    public void DeleteFanProfile(string name)
    {
        if (FanProfile.Presets.ContainsKey(name)) throw new InvalidOperationException($"\"{name}\" is built in, so it can't be deleted.");
        lock (_gate)
        {
            if (!_state.FanProfiles.Remove(name)) throw new InvalidOperationException("Choose a fan profile first.");
            Save();
        }
    }

    /// <summary>Puts the saved power limits and fan curves back. They go through the same safety checks as new ones.</summary>
    public void ReapplyPerformance()
    {
        lock (_gate)
        {
            // One failing part must not stop the other.
            try { if (_state.PowerLimits is [var pl1, var pl2]) SetPowerLimits(pl1, pl2); }
            finally { if (_state.Fans is { } fans) ApplyFanCurves(fans, _state.Learning ? _state.Learned : null); }
        }
    }

    readonly FanLearner _learner = new();
    public string LearnStatus => _learner.Status;

    /// <summary>What learning auto has learned, and whether it is on.</summary>
    public (LearnedFans? Fans, bool On) Learned { get { lock (_gate) return (_state.Learned, _state.Learning); } }

    /// <summary>Turns learning auto on, from where it left off unless told to start over.</summary>
    public void StartLearning(int target, bool startOver = false)
    {
        target = Math.Clamp(target, FanLearner.MinTarget, FanLearner.MaxTarget);
        lock (_gate)
        {
            var learned = _state.Learned is { } old && !startOver ? old with { Target = target } : new(FanLearner.Start, target);
            ApplyFanCurves(learned.Fans, learned);
            _learner.Forget();
        }
    }

    /// <summary>Call every two seconds. Returns true when learning auto has just changed the curves.</summary>
    public bool Learn(Sample? reading = null)
    {
        // A check, fan boost or the original app would teach it the wrong thing.
        if (!_curveActive || _check is not null) { _learner.Forget(); return false; }
        lock (_gate)
        {
            if (!_state.Learning || _state.Learned is not { } learned) return false;
            var sample = reading ?? Sample.Read(this);
            if ((sample.Mode & 0x40) != 0) { _learner.Forget("Paused while fan boost is on."); return false; }
            if (_learner.Observe(sample, learned.Fans, learned.Target) is not { } better || VendorProcess is not null) return false;
            try { ApplyFanCurves(better, learned with { Fans = better, Changes = learned.Changes + 1 }); }
            catch (EcException) { ApplyFanCurves(learned.Fans, learned); throw; } // A failed write leaves the laptop's own cooling on, so try the last good curves.
            return true;
        }
    }

    /// <summary>Puts back the limits from before this app first changed them.</summary>
    public void OriginalPowerLimits()
    {
        lock (_gate)
        {
            _state.PowerLimits = null;
            Save();
            Apply(Feature.Power, w => { foreach (var address in new[] { Reg.Pl1, Reg.Pl2 }) w.Set(address, _state.Original[address]); });
        }
    }
}
