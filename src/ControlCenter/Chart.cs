using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ControlCenter;

/// <summary>Two lines over the last few minutes, on one shared scale that starts at zero.</summary>
public sealed class Chart : FrameworkElement
{
    // Blue and orange stay distinct for colour-blind users, on light and dark backgrounds.
    static readonly Brush[] Lines = [Frozen(0x3B, 0x82, 0xF6), Frozen(0xE8, 0x7A, 0x1D)];
    static readonly Brush Muted = Frozen(0x88, 0x88, 0x88);
    IReadOnlyList<double[]> _points = [];

    public string First { get; set; } = "";
    public string Second { get; set; } = "";
    public string Unit { get; set; } = "";
    public double Top { get; set; } = 100;

    static SolidColorBrush Frozen(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }

    public void Show(IReadOnlyList<double[]> points) { _points = points; InvalidateVisual(); }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        const double left = 48, top = 24;
        double width = ActualWidth - left - 8, height = ActualHeight - top - 8;
        if (width <= 0 || height <= 0) return;
        var scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Text(string text, Brush brush, double x, double y) =>
            dc.DrawText(new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, brush, scale), new Point(x, y));

        var max = Math.Max(Top, _points.SelectMany(p => p).DefaultIfEmpty().Max());
        double Y(double value) => top + height * (1 - value / max);
        var grid = new Pen(Muted, 0.4);
        for (var i = 0; i <= 2; i++)
        {
            dc.DrawLine(grid, new(left, Y(max * i / 2)), new(left + width, Y(max * i / 2)));
            Text($"{max * i / 2:0}", Muted, 4, Y(max * i / 2) - 8);
        }
        for (var s = 0; s < 2; s++)
        {
            var name = s == 0 ? First : Second;
            Text(_points.Count > 0 ? $"{name}  {_points[^1][s]:0} {Unit}" : name, Lines[s], left + s * 170, 2);
            var pen = new Pen(Lines[s], 2) { DashStyle = s == 0 ? DashStyles.Solid : DashStyles.Dash };
            for (var i = 1; i < _points.Count; i++)
                dc.DrawLine(pen, new(left + width * (i - 1) / (MainWindow.HistoryLength - 1), Y(_points[i - 1][s])), new(left + width * i / (MainWindow.HistoryLength - 1), Y(_points[i][s])));
        }
    }
}
