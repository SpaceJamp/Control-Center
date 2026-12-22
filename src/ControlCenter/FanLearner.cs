namespace ControlCenter;

/// <param name="Target">The temperature to aim for, in °C.</param>
/// <param name="Changes">How many times it has adjusted itself.</param>
public sealed record LearnedFans(FanProfile Fans, int Target, int Changes = 0);

/// <summary>
/// Adjusts a fan curve to how this laptop really behaves. After each steady minute it speeds the fan up where the laptop ran
/// hotter than the target and slows it down where there was room to spare. It never leaves the range between Quiet and Cool.
/// </summary>
public sealed class FanLearner
{
    public const int WindowLength = 30, MinTarget = 65, MaxTarget = 85;
    static readonly int[] Temperatures = [0, 45, 50, 55, 60, 65, 70, 75, 80, 85, 88, 92];
    readonly List<Sample> _window = [];

    public static FanProfile Start
    {
        get
        {
            List<FanPoint> Points() => [.. Temperatures.Select(t => new FanPoint { Temperature = t, Percent = InRange(t, FanCurve.SpeedAt(FanCurve.Default, t)) })];
            return new(Points(), Points());
        }
    }

    static int InRange(int temperature, int percent) =>
        Math.Clamp(percent, FanCurve.SpeedAt(FanProfile.Presets["Quiet"].Cpu, temperature), FanCurve.SpeedAt(FanProfile.Presets["Cool"].Cpu, temperature));

    public void Forget() => _window.Clear();

    /// <summary>Takes one reading, about every two seconds. Returns a better profile when it has learned something, otherwise null.</summary>
    public FanProfile? Observe(Sample sample, FanProfile fans, int target)
    {
        if (_window.Count > 0 && sample.Time - _window[^1].Time > TimeSpan.FromSeconds(10)) _window.Clear(); // It was asleep.
        _window.Add(sample);
        if (_window.Count < WindowLength) return null;
        Sample[] seen = [.. _window];
        _window.Clear();

        // Fans that keep changing speed are more annoying than fast ones, so let them hold their speed for longer.
        if (Math.Max(Turns(seen.Select(s => s.Fan1Percent)), Turns(seen.Select(s => s.Fan2Percent))) >= 2)
            return fans.Gap < FanProfile.MaxGap ? fans with { Gap = fans.Gap + 1 } : null;

        var cpu = Adjust(fans.Cpu, fans.Gap, [.. seen.Select(s => s.CpuTemp)], [.. seen.Select(s => s.Fan1Percent)], target);
        var gpu = Adjust(fans.Gpu, fans.Gap, [.. seen.Select(s => s.GpuTemp)], [.. seen.Select(s => s.Fan2Percent)], target);
        return cpu is null && gpu is null ? null : fans with { Cpu = cpu ?? fans.Cpu, Gpu = gpu ?? fans.Gpu };
    }

    static List<FanPoint>? Adjust(List<FanPoint> points, int gap, int[] temperatures, int[] speeds, int target)
    {
        // A sleeping GPU reads 0. A changing load says nothing about how fast the fan needs to be.
        if (temperatures.Min() == 0 || temperatures.Max() - temperatures.Min() > 10) return null;
        var step = temperatures.Max() < target - 4 ? -2 : temperatures.Average() > target + 2 && speeds.Max() - speeds.Min() <= 10 ? 4 : 0;
        if (step == 0) return null;
        // The fastest step it used. While it cools, the fan stays on a step that starts up to a gap above the temperature.
        var i = points.FindLastIndex(p => p.Temperature <= temperatures.Min() || p.Temperature - gap <= temperatures.Max() && p.Percent <= speeds.Max() + 2);
        var percent = InRange(points[i].Temperature, points[i].Percent + step);
        return percent == points[i].Percent ? null : FanCurve.Move(points, i, points[i].Temperature, percent);
    }

    /// <summary>How often the speed went from rising to falling or back, ignoring small wobbles.</summary>
    static int Turns(IEnumerable<int> speeds)
    {
        int turns = 0, direction = 0, extreme = speeds.First();
        foreach (var speed in speeds)
        {
            if (direction >= 0 && speed > extreme || direction <= 0 && speed < extreme) { if (direction != 0) extreme = speed; }
            if (Math.Abs(speed - extreme) < 6) continue;
            var now = Math.Sign(speed - extreme);
            if (direction != 0 && now != direction) turns++;
            (direction, extreme) = (now, speed);
        }
        return turns;
    }
}
