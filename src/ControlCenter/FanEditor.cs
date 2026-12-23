using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace ControlCenter;

/// <summary>A fan curve you can drag. It is drawn in steps, because that is how the controller follows it.</summary>
public sealed class FanEditor : FrameworkElement
{
    const double Left = 44, Top = 26, Right = 14, Bottom = 26, Grab = 16;
    static readonly Brush Muted = Frozen(0xFF, 0x88, 0x88, 0x88), TooSlow = Frozen(0x40, 0xDC, 0x26, 0x26), AlwaysFull = Frozen(0x28, 0x88, 0x88, 0x88);
    static readonly Brush[] Lines = [Frozen(0xFF, 0x3B, 0x82, 0xF6), Frozen(0xFF, 0xE8, 0x7A, 0x1D)]; // As on the Dashboard: blue CPU, orange GPU.
    List<FanPoint> _points = FanCurve.Default, _other = FanCurve.Default;
    int _fan;
    List<FanPoint>? _start;
    IReadOnlyCollection<(int Temperature, int Percent)> _seen = [];
    bool _inUse;
    (int Temperature, int Percent)? _now;
    bool _dragging;
    List<FanPoint> _grabbed = []; // The curve before the drag, so dragging back undoes what it did to other points.

    public FanEditor() => Focusable = true;

    public int Selected { get; private set; }
    public IReadOnlyList<FanPoint> Points => _points;
    /// <summary>The user changed the curve.</summary>
    public event Action? Changed;
    /// <summary>The user picked another point.</summary>
    public event Action? Picked;

    /// <param name="fan">0 for the CPU fan, 1 for the GPU fan.</param>
    /// <param name="other">The other fan's curve, drawn faintly behind.</param>
    /// <param name="inUse">False draws the curve faintly, because something else controls the fans.</param>
    /// <param name="start">Where learning began, or null.</param>
    public void Show(int fan, List<FanPoint> points, List<FanPoint> other, bool inUse, List<FanPoint>? start)
    {
        (_fan, _points, _other, _inUse, _start) = (fan, points, other, inUse, start);
        Selected = Math.Clamp(Selected, 0, points.Count - 1);
        InvalidateVisual();
    }

    /// <param name="seen">Every temperature and speed since the current mode took over.</param>
    public void ShowNow(int temperature, int percent, IReadOnlyCollection<(int Temperature, int Percent)> seen) { (_now, _seen) = ((temperature, percent), seen); InvalidateVisual(); }

    public void MoveSelected(int temperature, int percent) => Edit(FanCurve.Move(_points, Selected, temperature, percent), Selected);

    public void AddPoint()
    {
        // Halfway to the next point, or in the widest gap when there's no room.
        var ends = _points.Skip(1).Select(p => p.Temperature).Append(FanCurve.FullSpeedAt).ToList();
        int Room(int i) => ends[i] - _points[i].Temperature;
        var after = Room(Selected) > 1 ? Selected : Enumerable.Range(0, _points.Count).MaxBy(Room);
        AddAt((_points[after].Temperature + ends[after]) / 2, _points[after].Percent);
    }

    public void RemoveSelected() { if (Selected > 0) Edit([.. _points.Where((_, i) => i != Selected)], Selected - 1); }

    void AddAt(int temperature, int percent)
    {
        if (FanCurve.Add(_points, temperature, percent) is { } added) Edit(added, added.FindIndex(p => p.Temperature == temperature));
    }

    void Edit(List<FanPoint> points, int selected)
    {
        (_points, Selected) = (points, selected);
        InvalidateVisual();
        Changed?.Invoke();
    }

    void Pick(int i) { Selected = i; InvalidateVisual(); Picked?.Invoke(); }

    double PlotWidth => Math.Max(1, ActualWidth - Left - Right);
    double PlotHeight => Math.Max(1, ActualHeight - Top - Bottom);
    double X(double temperature) => Left + PlotWidth * temperature / 100;
    double Y(double percent) => Top + PlotHeight * (1 - percent / 100);
    (int Temperature, int Percent) At(Point p) =>
        ((int)Math.Round(Math.Clamp((p.X - Left) / PlotWidth, 0, 1) * 100), (int)Math.Round(Math.Clamp(1 - (p.Y - Top) / PlotHeight, 0, 1) * 100));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (Press(e.GetPosition(this), e.ClickCount)) _dragging = CaptureMouse();
        e.Handled = true;
    }

    /// <summary>Picks the point under the mouse, or adds one on a double-click. True when a point can now be dragged.</summary>
    public bool Press(Point mouse, int clicks)
    {
        var nearest = Enumerable.Range(0, _points.Count).MinBy(i => Distance(i));
        if (Distance(nearest) <= Grab) { Pick(nearest); _grabbed = _points; return true; }
        if (clicks == 2) { var (temperature, percent) = At(mouse); AddAt(temperature, percent); }
        return false;
        double Distance(int i) => (new Point(X(_points[i].Temperature), Y(_points[i].Percent)) - mouse).Length;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging) DragTo(e.GetPosition(this));
    }

    public void DragTo(Point mouse)
    {
        var (temperature, percent) = At(mouse);
        if (_points[Selected].Temperature != temperature || _points[Selected].Percent != percent) Edit(FanCurve.Move(_grabbed, Selected, temperature, percent), Selected);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnLostMouseCapture(MouseEventArgs e) => _dragging = false;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var point = _points[Selected];
        var step = Keyboard.Modifiers == ModifierKeys.Shift ? 5 : 1;
        switch (e.Key)
        {
            case Key.Left: MoveSelected(point.Temperature - step, point.Percent); break;
            case Key.Right: MoveSelected(point.Temperature + step, point.Percent); break;
            case Key.Up: MoveSelected(point.Temperature, point.Percent + step); break;
            case Key.Down: MoveSelected(point.Temperature, point.Percent - step); break;
            case Key.PageUp: Pick(Math.Min(Selected + 1, _points.Count - 1)); break;
            case Key.PageDown: Pick(Math.Max(Selected - 1, 0)); break;
            case Key.Insert: AddPoint(); break;
            case Key.Delete: RemoveSelected(); break;
            default: return;
        }
        e.Handled = true; // Otherwise the page scrolls too.
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) => InvalidateVisual();
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); InvalidateVisual(); }
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new(0, 0, ActualWidth, ActualHeight)); // So clicks between the lines count.
        var scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Text(string text, Brush brush) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, brush, scale);

        dc.DrawRectangle(AlwaysFull, null, new(new Point(X(FanCurve.FullSpeedAt), Y(100)), new Point(X(100), Y(0))));
        foreach (var (from, to, percent) in FanCurve.Slowest) dc.DrawRectangle(TooSlow, null, new(new Point(X(from), Y(percent)), new Point(X(to), Y(0))));
        var grid = new Pen(Muted, 0.4);
        for (var i = 0; i <= 100; i += 20)
        {
            dc.DrawLine(grid, new(X(0), Y(i)), new(X(100), Y(i)));
            dc.DrawLine(grid, new(X(i), Y(0)), new(X(i), Y(100)));
            var percent = Text($"{i}%", Muted); dc.DrawText(percent, new(Left - 8 - percent.Width, Y(i) - 8));
            var degrees = Text($"{i} °C", Muted); dc.DrawText(degrees, new(Math.Min(X(i) - degrees.Width / 2, ActualWidth - degrees.Width), Y(0) + 6));
        }

        foreach (var (temperature, percent) in _seen) dc.DrawEllipse(Muted, null, new(X(Math.Min(temperature, 100)), Y(Math.Min(percent, 100))), 2, 2);
        if (_start is not null) Steps(_start, new Pen(Muted, 1.5) { DashStyle = DashStyles.Dash });
        dc.PushOpacity(0.35);
        Steps(_other, new Pen(Lines[1 - _fan], 1.5));
        dc.Pop();
        if (!_inUse) dc.PushOpacity(0.5);
        Steps(_points, new Pen(Lines[_fan], 2.5));
        if (!_inUse) dc.Pop();

        if (_now is { } now)
        {
            var x = X(Math.Min(now.Temperature, 100));
            dc.DrawLine(new Pen(Muted, 1.5) { DashStyle = DashStyles.Dash }, new(x, Y(0)), new(x, Y(100)));
            dc.DrawEllipse(Muted, null, new(x, Y(Math.Min(now.Percent, 100))), 4, 4);
            var label = Text(now.Temperature == 0 ? "Now asleep" : $"Now {now.Temperature} °C, fan at {now.Percent}%", Muted);
            dc.DrawText(label, new(Math.Clamp(x - label.Width / 2, Left, Math.Max(Left, ActualWidth - label.Width)), 4));
        }
        for (var i = 0; i < _points.Count; i++)
        {
            var centre = new Point(X(_points[i].Temperature), Y(_points[i].Percent));
            if (i == Selected) dc.DrawEllipse(null, new Pen(Lines[_fan], IsKeyboardFocused ? 3 : 1.5), centre, 11, 11);
            dc.DrawEllipse(Lines[_fan], new Pen(Brushes.White, 1.5), centre, 6, 6);
        }

        void Steps(List<FanPoint> points, Pen pen)
        {
            var steps = points.Where(p => p.Temperature < FanCurve.FullSpeedAt).Append(new() { Temperature = FanCurve.FullSpeedAt, Percent = 100 }).ToList();
            for (var i = 0; i < steps.Count; i++)
            {
                double end = i + 1 < steps.Count ? steps[i + 1].Temperature : 100;
                dc.DrawLine(pen, new(X(steps[i].Temperature), Y(steps[i].Percent)), new(X(end), Y(steps[i].Percent)));
                if (i + 1 < steps.Count) dc.DrawLine(pen, new(X(end), Y(steps[i].Percent)), new(X(end), Y(steps[i + 1].Percent)));
            }
        }
    }

    static SolidColorBrush Frozen(byte a, byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b)); brush.Freeze(); return brush; }
}
