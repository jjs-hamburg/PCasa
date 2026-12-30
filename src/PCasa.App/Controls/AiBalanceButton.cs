using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App.Controls;

internal static class AiBalanceButton
{
    internal static Button Create(Window owner,AiProvider provider)
    {
        var button=new Button{Name=provider+"BalanceButton",Width=25,Height=25,Padding=new Thickness(0),
            Margin=new Thickness(3,0,0,0),Content=UiLanguage.Current.Code=="en"?"$":"€",
            Foreground=Brushes.White,FontWeight=FontWeights.SemiBold,
            ToolTip=UiLanguage.T("API-Guthaben anzeigen"),VerticalAlignment=VerticalAlignment.Center};
        var template=new ControlTemplate(typeof(Button));
        var ring=new FrameworkElementFactory(typeof(Border));
        ring.SetValue(Border.CornerRadiusProperty,new CornerRadius(14));
        ring.SetValue(Border.BorderThicknessProperty,new Thickness(1));
        ring.SetValue(Border.BorderBrushProperty,new SolidColorBrush(Color.FromRgb(72,159,83)));
        ring.SetValue(Border.BackgroundProperty,new LinearGradientBrush(Color.FromRgb(57,146,69),Color.FromRgb(23,91,36),90));
        var glyph=new FrameworkElementFactory(typeof(ContentPresenter));
        glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
        glyph.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        ring.AppendChild(glyph);template.VisualTree=ring;button.Template=template;
        button.Click+=(_,_)=>{
            try
            {
                var url=provider==AiProvider.OpenAI?"https://platform.openai.com/settings/organization/billing/overview":"https://aistudio.google.com/billing";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url){UseShellExecute=true});
            }
            catch(Exception ex){PcasaDialog.Show(owner,ex.Message,owner.Title,MessageBoxButton.OK,MessageBoxImage.Error);}
        };
        return button;
    }
}
