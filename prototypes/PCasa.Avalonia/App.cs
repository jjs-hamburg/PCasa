using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace PCasa.AvaloniaPrototype;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Read the original solid colours and capsule gradient from the
        // actual WPF source, rather than maintain another palette.
        using var source = typeof(App).Assembly.GetManifestResourceStream("PCasa.WindowsTheme.xaml")
            ?? throw new InvalidOperationException("PCasa Windows theme not embedded.");
        var doc = XDocument.Load(source);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var brush in doc.Descendants().Where(n => n.Name.LocalName == "SolidColorBrush"))
            if (brush.Attribute(x+"Key") is { } key && brush.Attribute("Color") is { } color &&
                key.Value.StartsWith("Pcasa", StringComparison.Ordinal))
                Resources[key.Value] = new SolidColorBrush(Color.Parse(color.Value));
        var capsule = doc.Descendants().Single(n => (string?)n.Attribute(x+"Key") == "PcasaCapsuleButtonStyle");
        var gradient = capsule.Descendants().Single(n => n.Name.LocalName == "LinearGradientBrush");
        var converted = new LinearGradientBrush { StartPoint = new RelativePoint(0,0,RelativeUnit.Relative),
            EndPoint = new RelativePoint(0,1,RelativeUnit.Relative) };
        foreach (var stop in gradient.Descendants().Where(n => n.Name.LocalName == "GradientStop"))
            converted.GradientStops.Add(new GradientStop(Color.Parse((string)stop.Attribute("Color")!),
                double.Parse((string)stop.Attribute("Offset")!, System.Globalization.CultureInfo.InvariantCulture)));
        Resources["PcasaCapsuleGradient"] = converted;
        var depth = doc.Descendants().Single(n => (string?)n.Attribute(x+"Key") == "PcasaButtonDepthBrush");
        var overlay = new LinearGradientBrush { StartPoint = new RelativePoint(0,0,RelativeUnit.Relative), EndPoint = new RelativePoint(0,1,RelativeUnit.Relative) };
        foreach(var stop in depth.Descendants().Where(n=>n.Name.LocalName=="GradientStop"))
            overlay.GradientStops.Add(new GradientStop(Color.Parse((string)stop.Attribute("Color")!),double.Parse((string)stop.Attribute("Offset")!,System.Globalization.CultureInfo.InvariantCulture)));
        Resources["PcasaButtonDepthBrush"] = overlay;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }

    public static IBrush Brush(string key) => (IBrush)(Current?.Resources[key] ??
        throw new InvalidOperationException("Missing WPF resource: " + key));
}
