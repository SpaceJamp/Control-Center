using System.Runtime.InteropServices;

namespace ControlCenter;

/// <summary>A colour profile for the main screen. Red, green and blue are relative, as in the vendor's DisplayTable.json.</summary>
public sealed record DisplayProfile(string Name, double Red, double Green, double Blue, double Gamma = 1)
{
    // shortcut: approximates the vendor's profiles through the gamma ramp, so no vibrance; needs the GPU vendor's API for that.
    public static readonly DisplayProfile[] All =
    [
        new("Internet", 98, 88, 114), new("Video", 110, 119, 114), new("Cinema", 107, 119, 116),
        new("Photo", 98, 129, 114), new("Low blue light", 128, 112, 84),
    ];

    static ushort[]? _original;
    public override string ToString() => Name;

    public ushort[] Ramp()
    {
        var peak = Math.Max(Red, Math.Max(Green, Blue));
        var ramp = new ushort[768];
        foreach (var (channel, level) in new[] { Red, Green, Blue }.Index())
            for (var i = 0; i < 256; i++)
                ramp[channel * 256 + i] = (ushort)(Math.Pow(i / 255.0, 1 / Gamma) * level / peak * ushort.MaxValue);
        return ramp;
    }

    public void Apply()
    {
        if (_original is null)
        {
            var current = new ushort[768];
            if (!WithScreen(dc => GetDeviceGammaRamp(dc, current))) throw new InvalidOperationException("Windows couldn't read the screen's colour settings.");
            _original = current;
        }
        var ramp = Ramp();
        if (!WithScreen(dc => SetDeviceGammaRamp(dc, ramp))) throw new InvalidOperationException("Windows refused this colour profile. HDR may be on.");
    }

    public static void Reset()
    {
        if (_original is { } ramp) WithScreen(dc => SetDeviceGammaRamp(dc, ramp));
        _original = null;
    }

    static bool WithScreen(Func<nint, bool> action)
    {
        var dc = GetDC(0);
        try { return action(dc); } finally { ReleaseDC(0, dc); }
    }

    [DllImport("user32")] static extern nint GetDC(nint window);
    [DllImport("user32")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] static extern bool GetDeviceGammaRamp(nint dc, [Out] ushort[] ramp);
    [DllImport("gdi32")] static extern bool SetDeviceGammaRamp(nint dc, ushort[] ramp);
}
