using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCasa.App.Services;

// Keep WPF controls and the virtualized, directly drawn gallery in the
// same type family. Symbol-specific fonts remain explicitly independent.
internal static class PcasaTypography
{
    internal static readonly FontFamily Family = new("Segoe UI Light, Segoe UI");
    internal static readonly Typeface Regular = new(Family, FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    internal static readonly Typeface SemiBold = new(Family, FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);
    internal static readonly Typeface Bold = new(Family, FontStyles.Normal,
        FontWeights.Bold, FontStretches.Normal);

    internal static void Apply(object sender, RoutedEventArgs e)
    {
        if (sender is Control control && ReferenceEquals(sender, e.Source))
            control.SetCurrentValue(Control.FontFamilyProperty, Family);
    }
}
