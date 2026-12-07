using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

// Same virtualized gallery surface and packed thumbnail cache as the main
// gallery. A private projection and slider do not modify normal preferences.
internal sealed class PersonPortraitPickerWindow : Window
{
    private readonly CancellationTokenSource _lifetime=new();
    private readonly BrowseThumbnailPageCache _cache;
    private readonly BrowseGallerySurface _surface=new();
    private readonly ScrollViewer _scroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,CanContentScroll=false};
    private readonly TextBlock _status=new(){Margin=new Thickness(4),VerticalAlignment=VerticalAlignment.Center};
    private bool _closed;
    public long? SelectedImageId{get;private set;}
    public BitmapSource? SelectedPreview{get;private set;}
    private BrowseThumbnailIndexEntry[] _index=Array.Empty<BrowseThumbnailIndexEntry>();
    public PersonPortraitPickerWindow(LocalDatabase database,BrowseCacheRepository locations,
        IReadOnlyList<BrowseThumbnailIndexEntry> gallery,IReadOnlyList<PhotoFolderSummary> folders,
        string name,double width,bool light,string shadow)
    {
        _cache=new BrowseThumbnailPageCache(locations:locations);
        Title=UiLanguage.T("Titelbild auswählen")+" – "+name;
        Width=850;Height=650;MinWidth=400;MinHeight=300;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(10)};Content=root;
        var footer=new DockPanel{Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var close=new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,MinWidth=90,Margin=new Thickness(8,0,0,0)};
        DockPanel.SetDock(close,Dock.Right);footer.Children.Add(close);
        var slider=new Slider{Minimum=72,Maximum=600,Value=Math.Clamp(width,72,600),Width=160,VerticalAlignment=VerticalAlignment.Center};
        slider.SetResourceReference(StyleProperty,"PcasaNeutralSliderStyle");
        DockPanel.SetDock(slider,Dock.Right);footer.Children.Add(slider);footer.Children.Add(_status);
        _surface.SetSingleSection(name);_surface.SetFilteredCounts(true);
        _surface.SetLightTheme(light);_surface.SetShadowStrength(shadow);
        _surface.SetThumbnailWidth(slider.Value);_surface.SetThumbnailAnnotations(true,false);
        _scroll.Content=_surface;root.Children.Add(_scroll);
        _scroll.ScrollChanged+=(_,_)=>UpdateViewport();
        slider.ValueChanged+=(_,_)=>{_surface.SetThumbnailWidth(slider.Value);_scroll.UpdateLayout();UpdateViewport();};
        _surface.ImageClicked+=(_,e)=>_surface.SetSelection(new HashSet<long>{e.ImageId});
        _surface.ImageOpened+=(_,e)=>{
            SelectedImageId=e.ImageId;
            int position=Array.FindIndex(_index,x=>x.ImageId==e.ImageId);
            if(position>=0&&_cache.TryGet(position,out var bitmap))SelectedPreview=bitmap;
            DialogResult=true;
        };
        _surface.EmptyAreaClicked+=(_,_)=>_surface.SetSelection(new HashSet<long>());
        Loaded+=async (_,_)=>{
            if(TryFindResource("PcasaPanelBrush") is Brush background)_surface.SetGalleryBackground(background);
            var token=_lifetime.Token;
            try
            {
                var index=await Task.Run(()=>{
                    var ids=new PersonRegister(database).TaggedImageIds(name,token);
                    return gallery.Where(x=>ids.Contains(x.ImageId)&&!VideoFormats.IsVideo(x.FileName))
                        .OrderByDescending(x=>!x.HasInvalidCaptureDate&&x.TakenUtcTicks is >0)
                        .ThenByDescending(x=>x.HasInvalidCaptureDate?0:x.TakenUtcTicks??0)
                        .ThenBy(x=>x.FileName,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.ImageId).ToArray();
                },token);
                if(_closed||token.IsCancellationRequested)return;
                _index=index;_cache.SetIndex(index);_surface.SetData(index,folders,_cache);
                _status.Text=UiLanguage.Format("{0:N0} Bilder",index.Length);
                _scroll.UpdateLayout();UpdateViewport();
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Person.PortraitGallery",ex);}
        };
        Closed+=(_,_)=>{_closed=true;_lifetime.Cancel();_surface.DeferViewportPageRequests(true);_cache.Dispose();_lifetime.Dispose();};
    }
    private void UpdateViewport()
    {
        if(!_closed)_surface.SetViewport(_scroll.VerticalOffset,Math.Max(1,_scroll.ViewportHeight));
    }
}
