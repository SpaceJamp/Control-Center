using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ControlCenter;

/// <summary>One square per light. Click, drag, or use the arrow keys and Space to paint.</summary>
public sealed class KeyGrid : UniformGrid
{
    readonly Border[] _cells = new Border[IteKeyboard.Rows * IteKeyboard.Columns];
    readonly int[] _colors = new int[IteKeyboard.Rows * IteKeyboard.Columns];

    public int Brush { get; set; } = 0xFFFFFF;
    public event Action? Changed;

    public int[] Colors
    {
        get => [.. _colors];
        set { for (var i = 0; i < _colors.Length; i++) Show(i, i < value.Length ? value[i] : 0); }
    }

    public KeyGrid()
    {
        (base.Rows, base.Columns) = (IteKeyboard.Rows, IteKeyboard.Columns);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.Contained);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        for (var row = IteKeyboard.Rows - 1; row >= 0; row--) // The hardware counts rows from the bottom.
            for (var column = 0; column < IteKeyboard.Columns; column++)
            {
                var i = row * IteKeyboard.Columns + column;
                var cell = _cells[i] = new() { Height = 26, Margin = new(1.5), CornerRadius = new(4), BorderThickness = new(1), BorderBrush = System.Windows.Media.Brushes.Gray, Focusable = true };
                AutomationProperties.SetName(cell, $"Light row {IteKeyboard.Rows - row}, column {column + 1}");
                cell.MouseLeftButtonDown += (_, _) => { cell.Focus(); Paint(i); };
                cell.MouseEnter += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) Paint(i); };
                cell.KeyDown += (_, e) => { if (e.Key is Key.Space or Key.Enter) { Paint(i); e.Handled = true; } };
                Children.Add(cell);
                Show(i, 0);
            }
    }

    public void Fill(int color) { for (var i = 0; i < _colors.Length; i++) Show(i, color); Changed?.Invoke(); }
    void Paint(int i) { Show(i, Brush); Changed?.Invoke(); }
    void Show(int i, int color) { _colors[i] = color; _cells[i].Background = ColorPicker.Brush(color); }
}
