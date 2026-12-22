using System.Text.Json;

namespace ControlCenter;

/// <summary>From <see cref="Temperature"/> °C upwards, run the fan at <see cref="Percent"/>.</summary>
public sealed class FanPoint
{
    public int Temperature { get; set; }
    public int Percent { get; set; }
}

public static class FanCurve
{
    public const int Zones = 16, FullSpeedAt = 95;
    // Only 13 zones are usable: some models keep fan control registers in the last three GPU duty slots (0xF5D-0xF5F).
    const int MaxPoints = 12;

    public static List<FanPoint> Default => Points((0, 0), (50, 25), (60, 30), (65, 40), (70, 50), (75, 60), (80, 75), (85, 85), (90, 100));
    static List<FanPoint> Points(params (int T, int P)[] points) => [.. points.Select(p => new FanPoint { Temperature = p.T, Percent = p.P })];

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
        if (SpeedAt(points, 75) < 25) return "The fan must run at 25% or more by 75 °C.";
        if (SpeedAt(points, 85) < 60) return "The fan must run at 60% or more by 85 °C.";
        return null;
    }

    static int SpeedAt(IReadOnlyList<FanPoint> points, int temperature) => points.Last(p => p.Temperature <= temperature).Percent;

    /// <summary>The 48 bytes of one fan table: 16 step-up temperatures, 16 step-down temperatures, 16 duties.</summary>
    public static byte[] ToTable(IReadOnlyList<FanPoint> points)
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
            table[Zones + i] = (byte)start;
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
