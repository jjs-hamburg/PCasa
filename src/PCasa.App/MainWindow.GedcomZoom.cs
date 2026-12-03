using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PCasa.App;
public partial class MainWindow
{
    internal static double GedcomFitZoom(double width,double height,double viewportWidth,double viewportHeight)
    {
        if(width<=0||height<=0||viewportWidth<=0||viewportHeight<=0)return 0;
        return Math.Clamp(100*Math.Min(viewportWidth/width,viewportHeight/height),0.01,150);
    }
    private void GedcomFit_Click(object sender,RoutedEventArgs e)
    {
        if(!_gedcomToolbar||_gedcomGraphHost?.Content is not FrameworkElement graph)return;
        PersonInformationScroll.UpdateLayout();
        var panel=_gedcomGraphHost.Parent as StackPanel;
        var margin=panel?.Margin??new Thickness(18);
        double other=panel?.Children.OfType<FrameworkElement>().Where(x=>x!=_gedcomGraphHost)
            .Sum(x=>x.ActualHeight+x.Margin.Top+x.Margin.Bottom)??0;
        // Reserve scrollbar width only if it exists; viewport is already
        // the usable scroll area. Allow very large graphs below 25 percent.
        double vw=PersonInformationScroll.ViewportWidth-margin.Left-margin.Right-2;
        double vh=PersonInformationScroll.ViewportHeight-margin.Top-margin.Bottom-other-2;
        var zoom=GedcomFitZoom(graph.Width,graph.Height,vw,vh);
        if(zoom<=0)return;
        _gedcomGraphHost.HorizontalAlignment=HorizontalAlignment.Center;
        ThumbnailSizeSlider.Value=zoom;
        _appearance.GedcomZoom=zoom;ApplyGedcomZoom();ScheduleFooterSettingsSave();
        _gedcomGraphHost.Margin=new Thickness(0,Math.Max(0,(vh-graph.Height*zoom/100)/2),0,0);
        PersonInformationScroll.UpdateLayout();
        PersonInformationScroll.ScrollToHorizontalOffset(0);PersonInformationScroll.ScrollToVerticalOffset(0);
    }
    private void PersonInformationScroll_PreviewMouseWheel(object sender,MouseWheelEventArgs e)
    {
        if(!_gedcomToolbar||(Keyboard.Modifiers&ModifierKeys.Control)==0)return;
        ThumbnailSizeSlider.Value=Math.Clamp(ThumbnailSizeSlider.Value+(e.Delta>0?5:-5),0.01,150);
        e.Handled=true;
    }
}
