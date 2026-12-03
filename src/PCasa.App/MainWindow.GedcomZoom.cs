using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace PCasa.App;
public partial class MainWindow
{
    private bool _gedcomFitQueued;

    internal static double GedcomFitZoom(double width,double height,double viewportWidth,double viewportHeight)
    {
        if(width<=0||height<=0||viewportWidth<=0||viewportHeight<=0)return 0;
        return Math.Clamp(100*Math.Min(viewportWidth/width,viewportHeight/height),0.01,150);
    }

    private void GedcomFit_Click(object sender,RoutedEventArgs e)
    {
        if(!_gedcomToolbar)return;
        SetGedcomFitMode(!_appearance.GedcomFitToScreen);
        if(!_appearance.GedcomFitToScreen)ApplyGedcomZoom();
        ScheduleFooterSettingsSave();
    }

    private void SetGedcomFitMode(bool active)
    {
        _appearance.GedcomFitToScreen=active;
        UpdateGedcomFitControls();
        if(active)ScheduleGedcomFit();
    }

    private void UpdateGedcomFitControls()
    {
        if(GedcomFitButton is null||PersonInformationScroll is null)return;
        bool active=_gedcomToolbar&&_appearance.GedcomFitToScreen;
        // Same pressed-state convention as the existing footer controls:
        // a thicker outline and depressed depth, not just a color change.
        GedcomFitButton.BorderThickness=new Thickness(active?2:1);
        if(active)GedcomFitButton.SetResourceReference(Control.BorderBrushProperty,"PcasaAccentBrush");
        else GedcomFitButton.ClearValue(Control.BorderBrushProperty);
        PersonInformationScroll.VerticalScrollBarVisibility=active?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto;
        PersonInformationScroll.HorizontalScrollBarVisibility=active?ScrollBarVisibility.Disabled:
            PersonOverviewTab.IsChecked==true?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto;
    }

    private void ScheduleGedcomFit()
    {
        if(_gedcomFitQueued||!_gedcomToolbar||!_appearance.GedcomFitToScreen||_shutdownStarted)return;
        _gedcomFitQueued=true;
        Dispatcher.BeginInvoke(new Action(()=>
        {
            _gedcomFitQueued=false;
            ApplyGedcomFit();
        }),DispatcherPriority.Loaded);
    }

    private void ApplyGedcomFit()
    {
        if(!_gedcomToolbar||!_appearance.GedcomFitToScreen||
            _gedcomGraphHost?.Content is not FrameworkElement graph||
            PersonInformationPanel.Visibility!=Visibility.Visible)return;
        var panel=_gedcomGraphHost.Parent as StackPanel;
        var margin=panel?.Margin??new Thickness(18);
        double other=panel?.Children.OfType<FrameworkElement>().Where(x=>x!=_gedcomGraphHost)
            .Sum(x=>x.ActualHeight+x.Margin.Top+x.Margin.Bottom)??0;
        double vw=PersonInformationScroll.ViewportWidth-margin.Left-margin.Right-2;
        double vh=PersonInformationScroll.ViewportHeight-margin.Top-margin.Bottom-other-2;
        var zoom=GedcomFitZoom(graph.Width,graph.Height,vw,vh);
        if(zoom<=0)return;
        // Programmatic zoom must not be interpreted as a manual slider
        // action. The global mode remains active across all graph renders.
        _switchingGedcomToolbar=true;
        try
        {
            ThumbnailSizeSlider.Value=zoom;
            _appearance.GedcomZoom=zoom;
            var scale=zoom/100;
            if(_gedcomGraphHost.LayoutTransform is not System.Windows.Media.ScaleTransform old||
                Math.Abs(old.ScaleX-scale)>0.000001)
                _gedcomGraphHost.LayoutTransform=new System.Windows.Media.ScaleTransform(scale,scale);
            _gedcomGraphHost.HorizontalAlignment=HorizontalAlignment.Center;
            double top=Math.Max(0,(vh-graph.Height*scale)/2);
            if(Math.Abs(_gedcomGraphHost.Margin.Top-top)>.1)
                _gedcomGraphHost.Margin=new Thickness(0,top,0,0);
        }
        finally{_switchingGedcomToolbar=false;}
        PersonInformationScroll.ScrollToHorizontalOffset(0);
        PersonInformationScroll.ScrollToVerticalOffset(0);
    }

    private void PersonInformationScroll_ScrollChanged(object sender,ScrollChangedEventArgs e)
    {
        if(e.ViewportWidthChange!=0||e.ViewportHeightChange!=0)ScheduleGedcomFit();
    }

    private void PersonInformationScroll_PreviewMouseWheel(object sender,MouseWheelEventArgs e)
    {
        if(!_gedcomToolbar||(Keyboard.Modifiers&ModifierKeys.Control)==0)return;
        if(_appearance.GedcomFitToScreen)
        {
            SetGedcomFitMode(false);
            ApplyGedcomZoom();
            ScheduleFooterSettingsSave();
        }
        ThumbnailSizeSlider.Value=Math.Clamp(ThumbnailSizeSlider.Value+(e.Delta>0?5:-5),0.01,150);
        e.Handled=true;
    }
}
