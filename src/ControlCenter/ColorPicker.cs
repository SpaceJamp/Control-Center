using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ControlCenter;

/// <summary>Red, green and blue sliders in percent, with a preview.</summary>
public sealed class ColorPicker : StackPanel
{
    readonly Slider[] _sliders = new Slider[3];

    public ColorPicker()
    {
        var preview = new Border { Height = 20, Margin = new(0, 4, 0, 8), CornerRadius = new(4), HorizontalAlignment = HorizontalAlignment.Stretch };
        void Update() => preview.Background = new SolidColorBrush(Color.FromRgb(Scale(0, 255), Scale(1, 255), Scale(2, 255)));
        foreach (var (i, name) in new[] { "Red", "Green", "Blue" }.Index())
        {
            var row = new DockPanel { Margin = new(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = name, Width = 60, VerticalAlignment = VerticalAlignment.Center });
            _sliders[i] = new Slider { Maximum = 100, Value = 100, SmallChange = 1, LargeChange = 10 };
            AutomationProperties.SetName(_sliders[i], name);
            _sliders[i].ValueChanged += (_, _) => Update();
            row.Children.Add(_sliders[i]);
            Children.Add(row);
        }
        Children.Add(preview);
        Update();
    }

    public byte Scale(int channel, int max) => (byte)Math.Round((_sliders[channel]?.Value ?? 0) * max / 100);
}
