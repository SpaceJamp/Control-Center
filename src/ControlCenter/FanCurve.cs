using System.Text.Json;

namespace ControlCenter;

/// <summary>From <see cref="Temperature"/> °C upwards, run the fan at <see cref="Percent"/>.</summary>
public sealed class FanPoint
{
    public int Temperature { get; set; }
    public int Percent { get; set; }
}

/// <param name="Gap">A fan slows down only when it is this many °C below the point that sped it up, so it doesn't keep changing speed.</param>
public sealed record FanProfile(List<FanPoint> Cpu, List<FanPoint> Gpu, int Gap = 3)
{
    public const int MaxGap = 10;
    public const string Balanced = "Balanced";
    public static readonly IReadOnlyDictionary<string, FanProfile> Presets = new Dictionary<string, FanProfile>
    {
        ["Quiet"] = Both(5, (0, 0), (55, 20), (65, 25), (72, 35), (78, 50), (83, 65), (88, 85), (92, 100)),
        [Balanced] = new(FanCurve.Default, FanCurve.Default),
        ["Cool"] = Both(3, (0, 30), (45, 35), (55, 45), (62, 55), (68, 65), (74, 80), (80, 90), (86, 100)),
    };
    static FanProfile Both(int gap, params (int T, int P)[] points) => new(FanCurve.Points(points), FanCurve.Points(points), gap);

    /// <summary>Null when both curves are safe to use, otherwise what is wrong.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Problem => Gap is < 0 or > MaxGap ? $"The gap must be between 0 and {MaxGap} °C."
        : FanCurve.Problem(Cpu) is { } cpu ? $"CPU fan: {cpu}" : FanCurve.Problem(Gpu) is { } gpu ? $"GPU fan: {gpu}" : null;
}

public static class FanCurve
{
    public const int Zones = 16, FullSpeedAt = 95;
    // Only 13 zones are usable: some models keep fan control registers in the last three GPU duty slots (0xF5D-0xF5F).
    public const int MaxPoints = 12;
    /// <summary>The slowest speed allowed between two temperatures.</summary>
    public static readonly (int From, int To, int Percent)[] Slowest = [(75, 85, 25), (85, FullSpeedAt, 60)];

    public static List<FanPoint> Default => Points((0, 0), (50, 25), (60, 30), (65, 40), (70, 50), (75, 60), (80, 75), (85, 85), (90, 100));
    internal static List<FanPoint> Points(params (int T, int P)[] points) => [.. points.Select(p => new FanPoint { Temperature = p.T, Percent = p.P })];

    /// <summary>Null when the curve is safe to use, otherwise what is wrong with it.</summary>
    public static string? Problem(IReadOnlyList<FanPoint> points)
    {
        if (points.Count is 0 or > MaxPoints) return $"A curve needs 1 to {MaxPoints} points.";
        if (points[0].Temperature != 0) return "The first point must start at 0 °C.";
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Percent is < 0 or > 100) return "Fan speeds must be between 0 and 100%.";
            if (points[i].Temperature is < 0 or > 100) return "Temperatures must be between 0 and 100 °C.";
            if (i > 0 && points[i].Temperature <= points[i - 1].Temperature) return "Each temperature must be higher than the one before.";
            if (i > 0 && points[i].Percent < points[i - 1].Percent) return "The fan can't slow down as it gets hotter.";
        }
        foreach (var (from, _, percent) in Slowest)
            if (SpeedAt(points, from) < percent) return $"The fan must run at {percent}% or more by {from} °C.";
        return null;
    }

    /// <summary>Moves one point, keeping the order. Points that would slow the fan as it heats up move along with it.</summary>
    public static List<FanPoint> Move(IReadOnlyList<FanPoint> points, int index, int temperature, int percent)
    {
        var lowest = index == 0 ? 0 : points[index - 1].Temperature + 1;
        var highest = index == 0 ? 0 : (index + 1 < points.Count ? points[index + 1].Temperature : FullSpeedAt) - 1;
        temperature = Math.Min(Math.Max(temperature, lowest), Math.Max(lowest, highest));
        percent = Math.Clamp(percent, 0, 100);
        return [.. points.Select((p, i) => new FanPoint
        {
            Temperature = i == index ? temperature : p.Temperature,
            Percent = i == index ? percent : i < index ? Math.Min(p.Percent, percent) : Math.Max(p.Percent, percent),
        })];
    }

    /// <summary>Null when there is no room for another point there.</summary>
    public static List<FanPoint>? Add(IReadOnlyList<FanPoint> points, int temperature, int percent)
    {
        if (points.Count >= MaxPoints || temperature is <= 0 or >= FullSpeedAt || points.Any(p => p.Temperature == temperature)) return null;
        List<FanPoint> added = [.. points.Append(new() { Temperature = temperature, Percent = percent }).OrderBy(p => p.Temperature)];
        return Move(added, added.FindIndex(p => p.Temperature == temperature), temperature, percent);
    }

    public static int SpeedAt(IReadOnlyList<FanPoint> points, int temperature) => points.Last(p => p.Temperature <= temperature).Percent;

    /// <summary>The 48 bytes of one fan table: 16 step-up temperatures, 16 step-down temperatures, 16 duties.</summary>
    public static byte[] ToTable(IReadOnlyList<FanPoint> points, int gap = 0)
    {
        if (Problem(points) is { } problem) throw new ArgumentException(problem);
        // Whatever the curve says, the fan runs flat out from FullSpeedAt.
        var zones = points.Where(p => p.Temperature < FullSpeedAt).Append(new() { Temperature = FullSpeedAt, Percent = 100 }).ToList();
        var table = new byte[Zones * 3];
        for (var i = 0; i < Zones; i++)
        {
            var used = i < zones.Count;
            // Zones past the end sit above 115 °C, where they are never reached.
            var start = used ? zones[i].Temperature : 115 + i - zones.Count;
            var end = i + 1 < zones.Count ? zones[i + 1].Temperature : 115 + i + 1 - zones.Count;
            table[i] = (byte)end;
            // Below this the fan steps down. Only a lower value than the step-up one is ever used, so a gap can't slow the fan early.
            table[Zones + i] = (byte)(used && i > 0 ? Math.Max(i, start - gap) : start);
            // Duty is 0-200. A duty of 0 makes the controller spin the fan up for minutes; 1 stops it.
            table[Zones * 2 + i] = (byte)(used ? Math.Max(1, zones[i].Percent * 2) : 200);
        }
        return table;
    }

    /// <summary>Reads a vendor UserFanTables file as "from UpT degrees, run at Duty percent".</summary>
    public static (List<FanPoint> Cpu, List<FanPoint> Gpu) Import(string json)
    {
        using var document = JsonDocument.Parse(json, new() { AllowTrailingCommas = true });
        List<FanPoint> Side(string name)
        {
            var points = new List<FanPoint>();
            foreach (var row in document.RootElement.GetProperty(name).EnumerateArray())
            {
                int temperature = row.GetProperty("UpT").GetInt32(), percent = row.GetProperty("Duty").GetInt32();
                if (temperature > 100 || points.Count > 0 && temperature <= points[^1].Temperature) continue;
                points.Add(new() { Temperature = temperature, Percent = percent });
            }
            return points;
        }
        return (Side("CPU"), Side("GPU"));
    }
}
