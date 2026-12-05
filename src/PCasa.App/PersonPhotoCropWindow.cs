using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

namespace PCasa.App;

internal static class PersonPhotoPreview
{
    public static BitmapSource? Load(byte[]? bytes)
    {
        if(bytes is null)return null;
        try
        {
            using var stream=new MemoryStream(bytes,false);
            var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
            var frame=decoder.Frames[0];
            frame.Freeze();return frame;
        }
        catch(Exception ex) when(ex is NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException)
        {return null;}
    }
}

internal sealed class PersonPhotoCropWindow : Window
{
    private readonly BitmapSource _source;
    private readonly Slider _horizontal=new(){Minimum=0,Maximum=1,Value=.5,TickFrequency=.01};
    private readonly Slider _vertical=new(){Minimum=0,Maximum=1,Value=.5,TickFrequency=.01};
    private readonly Slider _zoom=new(){Minimum=1,Maximum=8,Value=1,TickFrequency=.1};
    private readonly Image _preview=new(){Stretch=Stretch.Uniform};
    public ContactPhotoCrop Crop{get;private set;}
    public PersonPhotoCropWindow(BitmapSource source)
    {
        _source=source;Title=UiLanguage.T("Bildausschnitt");Width=760;Height=570;MinWidth=480;MinHeight=400;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=new Button{Content=UiLanguage.T("Übernehmen"),MinWidth=90,IsDefault=true};
        var cancel=new Button{Content=UiLanguage.T("Abbrechen"),MinWidth=90,IsCancel=true,Margin=new Thickness(8,0,0,0)};
        ok.Click+=(_,_)=>DialogResult=true;footer.Children.Add(ok);footer.Children.Add(cancel);
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var controls=new StackPanel{Margin=new Thickness(0,8,0,8)};
        void Add(string name,Slider slider){controls.Children.Add(new TextBlock{Text=UiLanguage.T(name)});controls.Children.Add(slider);slider.ValueChanged+=(_,_)=>Refresh();}
        Add("Horizontal",_horizontal);Add("Vertikal",_vertical);Add("Zoom",_zoom);
        DockPanel.SetDock(controls,Dock.Bottom);root.Children.Add(controls);
        var views=new Grid();views.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
        views.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        views.Children.Add(new Image{Source=source,Stretch=Stretch.Uniform,Margin=new Thickness(0,0,12,0)});
        Grid.SetColumn(_preview,1);views.Children.Add(_preview);root.Children.Add(views);Refresh();
    }
    private void Refresh()
    {
        Crop=ContactPhotoCrop.Fit(_source.PixelWidth,_source.PixelHeight,_zoom.Value,_horizontal.Value,_vertical.Value);
        _preview.Source=new CroppedBitmap(_source,new Int32Rect(Crop.X,Crop.Y,Crop.Width,Crop.Height));
    }
}
