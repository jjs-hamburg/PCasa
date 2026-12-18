using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PCasa.App;

internal static class TypographyContract
{
    private static FontFamily CommonFamily
        => (FontFamily)typeof(MainWindow).Assembly.GetType("PCasa.App.Services.PcasaTypography")!
            .GetField("Family", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    internal static void CheckWindowFamily(Window window)
    {
        if (window.FontFamily.Source != CommonFamily.Source)
            throw new Exception("Detached window did not receive the common Readex Pro font.");
    }

    internal static void Check(Window owner)
    {
        var type = typeof(MainWindow).Assembly.GetType("PCasa.App.Services.PcasaTypography")!;
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var family = CommonFamily;
        foreach (var (field, file, weight) in new[]
        {
            ("Regular", "ReadexPro-Regular.ttf", FontWeights.Normal),
            ("SemiBold", "ReadexPro-SemiBold.ttf", FontWeights.SemiBold),
            ("Bold", "ReadexPro-Bold.ttf", FontWeights.Bold)
        })
        {
            var face = (Typeface)type.GetField(field, flags)!.GetValue(null)!;
            if (!face.TryGetGlyphTypeface(out var glyph) ||
                !glyph.FontUri.OriginalString.Contains(file, StringComparison.OrdinalIgnoreCase) ||
                glyph.Weight != weight ||
                !glyph.CharacterToGlyphMap.ContainsKey('ä') ||
                !glyph.CharacterToGlyphMap.ContainsKey('ß'))
                throw new Exception($"Bundled Readex Pro face not resolved: {field}.");
        }

        var button = new Button { Content = "Position wählen" };
        var tree = new TreeView();
        var folder = new TreeViewItem { Header = "Bilder" };
        tree.Items.Add(folder);
        var label = new TextBlock { Text = "Aus GPX-Datei", FontWeight = FontWeights.SemiBold };
        var symbol = new TextBlock { Text = "✓", FontFamily = new FontFamily("Segoe UI Symbol") };
        var panel = new StackPanel();
        panel.Children.Add(button);
        panel.Children.Add(tree);
        panel.Children.Add(label);
        panel.Children.Add(symbol);
        var host = new Window { Owner = owner, ShowInTaskbar = false, Content = panel,
            Width = 260, Height = 200 };
        try
        {
            host.Show();
            host.UpdateLayout();
            host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (button.FontFamily.Source != family.Source ||
                folder.FontFamily.Source != family.Source ||
                label.FontFamily.Source != family.Source ||
                button.FontWeight != FontWeights.Normal ||
                label.FontWeight != FontWeights.SemiBold ||
                symbol.FontFamily.Source != "Segoe UI Symbol")
                throw new Exception("WPF controls lost Readex Pro, existing weight, or explicit symbol font.");
        }
        finally { host.Close(); }

        Console.WriteLine("PASS: Embedded Readex Pro faces, WPF controls, folder tree and symbol-font preservation.");
    }
}
