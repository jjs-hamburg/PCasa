using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCasa.App.Services;

// Keep WPF controls and the virtualized, directly drawn gallery in the
// same type family. Symbol-specific fonts remain explicitly independent.
internal static class PcasaTypography
{
    internal static readonly FontFamily Family = new(
        new Uri("pack://application:,,,/PCasa.App;component/"),
        "./Assets/Fonts/#Readex Pro, Segoe UI");
    internal static readonly Typeface Regular = new(Family, FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    internal static readonly Typeface SemiBold = new(Family, FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    internal static readonly Typeface Bold = new(Family, FontStyles.Normal,
        FontWeights.Bold, FontStretches.Normal);

    internal static void Apply(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source) || sender is not FrameworkElement element)
            return;
        var property = sender is TextBlock ? TextBlock.FontFamilyProperty : Control.FontFamilyProperty;
        // Keep explicitly assigned symbol families and bindings. Most
        // controls inherit the already-applied family without any write.
        var current = element.GetValue(property) as FontFamily;
        if (current?.Source == Family.Source ||
            current?.Source is "Segoe UI Symbol" or "Cambria Math" or "Segoe Fluent Icons" or "Segoe MDL2 Assets")
            return;
        if (DependencyPropertyHelper.GetValueSource(element, property).BaseValueSource == BaseValueSource.Local)
            return;
        element.SetCurrentValue(property, Family);
    }
}
