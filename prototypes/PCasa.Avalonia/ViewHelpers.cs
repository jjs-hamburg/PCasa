using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PCasa.AvaloniaPrototype;

internal static class Ui
{
    public static IBrush B(string name) => App.Brush("Pcasa" + name + "Brush");
    public static TextBlock Text(string text, double size = 12, bool bold = false, IBrush? color = null) =>
        new() { Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = color ?? B("Text"), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
    public static Button Button(string text, Action? action = null, string? tooltip = null)
    {
        var b = new Button { Content = text, IsEnabled = action is not null };
        b.Classes.Add("chrome");
        if (action is not null) b.Click += (_, _) => action();
        if (tooltip is not null) ToolTip.SetTip(b, tooltip);
        return b;
    }
    public static StackPanel Row(params Control[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in controls) panel.Children.Add(c);
        return panel;
    }
    public static StackPanel Column(params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 5 };
        foreach (var c in controls) panel.Children.Add(c);
        return panel;
    }
    public static Border Panel(Control child, string color = "Panel", double padding = 8) =>
        new() { Background = B(color), BorderBrush = B("Divider"), BorderThickness = new Thickness(1),
            Padding = new Thickness(padding), Child = child };
    public static void Put(Grid grid, Control control, int row, int col = 0)
    {
        Grid.SetRow(control, row); Grid.SetColumn(control, col); grid.Children.Add(control);
    }
    public static ScrollViewer Scroll(Control child) => new() { Content = child,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
}
