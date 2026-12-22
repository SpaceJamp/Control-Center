using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ControlCenter;

/// <summary>Swatches, a hue and a saturation slider, and a hex box. Brightness is set separately, as the hardware does.</summary>
public sealed class ColorPicker : StackPanel
{
    static readonly (string Name, int Color)[] Swatches =
        [("White", 0xFFFFFF), ("Warm white", 0xFFB46B), ("Red", 0xFF0000), ("Orange", 0xFF5000), ("Yellow", 0xFFC800), ("Green", 0x00FF00),
         ("Teal", 0x00FFB4), ("Cyan", 0x00DCFF), ("Blue", 0x0000FF), ("Purple", 0x8000FF), ("Pink", 0xFF00A0)];

    readonly Slider _hue = new() { Maximum = 360 }, _saturation = new() { Maximum = 100 };
    readonly TextBox _hex = new() { Width = 100, MaxLength = 7 };
    readonly Border _preview = new() { Width = 40, CornerRadius = new(4), Margin = new(0, 0, 8, 0) }, _saturationBar = Bar();
    int _color = 0xFFFFFF;
    bool _updating;

    /// <summary>Raised only when the person changes the colour.</summary>
    public event Action? Changed;

    public int Color
    {
        get => _color;
        set
        {
            _color = value & 0xFFFFFF;
            _updating = true;
            var (hue, saturation) = ToHue(_color);
            if (saturation > 0) _hue.Value = hue; // White has no hue, so keep the slider where it was.
            _saturation.Value = saturation * 100;
            _updating = false;
            Show();
        }
    }

    public ColorPicker()
    {
        var swatches = new WrapPanel();
        foreach (var (name, color) in Swatches)
        {
            var button = new Button { Width = 32, Height = 32, Margin = new(0, 0, 6, 6), Padding = new(0), ToolTip = name, Content = new Border { Width = 22, Height = 22, CornerRadius = new(4), Background = Brush(color) } };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => { Color = color; Changed?.Invoke(); };
            swatches.Children.Add(button);
        }
        Children.Add(swatches);

        var hueBar = Bar();
        hueBar.Background = new LinearGradientBrush(new GradientStopCollection(Enumerable.Range(0, 7).Select(i => new GradientStop(Wpf(FromHue(i * 60, 1)), i / 6.0))), 0);
        Children.Add(Row("Hue", hueBar, _hue));
        Children.Add(Row("Saturation", _saturationBar, _saturation));
        _hue.ValueChanged += (_, _) => Slid();
        _saturation.ValueChanged += (_, _) => Slid();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 6, 0, 0) };
        row.Children.Add(_preview);
        row.Children.Add(_hex);
        AutomationProperties.SetName(_hex, "Colour code");
        _hex.LostKeyboardFocus += (_, _) => Typed();
        _hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) Typed(); };
        Children.Add(row);
        Color = 0xFFFFFF;
    }

    void Slid()
    {
        if (_updating) return;
        _color = FromHue(_hue.Value, _saturation.Value / 100);
        Show();
        Changed?.Invoke();
    }

    void Typed()
    {
        if (Parse(_hex.Text) is { } color && color != _color) { Color = color; Changed?.Invoke(); }
        else Show();
    }

    void Show()
    {
        _preview.Background = Brush(_color);
        _hex.Text = $"#{_color:X6}";
        _saturationBar.Background = new LinearGradientBrush(Colors.White, Wpf(FromHue(_hue.Value, 1)), 0);
    }

    public static int? Parse(string text)
    {
        text = text.Trim().TrimStart('#');
        return text.Length == 6 && int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var color) ? color : null;
    }

    public static int FromHue(double hue, double saturation)
    {
        int Channel(double offset)
        {
            var k = (offset + hue / 60) % 6;
            return (int)Math.Round(255 * (1 - saturation * Math.Clamp(Math.Min(k, 4 - k), 0, 1)));
        }
        return Channel(5) << 16 | Channel(3) << 8 | Channel(1);
    }

    static (double Hue, double Saturation) ToHue(int color)
    {
        double r = color >> 16 & 0xFF, g = color >> 8 & 0xFF, b = color & 0xFF, max = Math.Max(r, Math.Max(g, b)), range = max - Math.Min(r, Math.Min(g, b));
        if (range == 0) return (0, 0);
        var hue = max == r ? (g - b) / range : max == g ? 2 + (b - r) / range : 4 + (r - g) / range;
        return ((hue * 60 + 360) % 360, range / max);
    }

    static Color Wpf(int color) => System.Windows.Media.Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color);
    public static SolidColorBrush Brush(int color) => new(Wpf(color));
    static Border Bar() => new() { Height = 8, CornerRadius = new(4), Margin = new(8, 0, 8, 0) };

    static StackPanel Row(string name, Border bar, Slider slider)
    {
        AutomationProperties.SetName(slider, name);
        var row = new StackPanel { Margin = new(0, 4, 0, 0) };
        row.Children.Add(new TextBlock { Text = name });
        row.Children.Add(bar);
        row.Children.Add(slider);
        return row;
    }
}
