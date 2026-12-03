using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class PersonPortraitPickerWindow : Window
{
    private const int BatchSize=24;
    private readonly LocalDatabase _database;
    private readonly long _personId;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly WrapPanel _photos=new(){HorizontalAlignment=HorizontalAlignment.Left};
    private readonly ScrollViewer _scroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    private bool _hasMore=true;
    private readonly TextBlock _status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6)};
    private IReadOnlyList<PersonRegister.Portrait>? _choices;
    private int _next;
    private bool _busy,_filling,_closed;
    public long? SelectedImageId{get;private set;}
    public PersonPortraitPickerWindow(LocalDatabase database,long personId,string name)
    {
        _database=database;_personId=personId;
        Title=UiLanguage.T("Titelbild auswählen")+" – "+name;
        Width=690;Height=590;MinWidth=400;MinHeight=300;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var footer=new DockPanel{Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var close=new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,MinWidth=90,HorizontalAlignment=HorizontalAlignment.Right};
        footer.Children.Add(close);
        DockPanel.SetDock(_status,Dock.Top);root.Children.Add(_status);
        _scroll.Content=_photos;root.Children.Add(_scroll);
        _scroll.ScrollChanged+=async (_,_)=>await FillViewportAsync();
        Loaded+=async (_,_)=>await FillViewportAsync();
        Closed+=async (_,_)=>{_closed=true;await _lifetime.CancelAsync();};
    }

    private static BitmapSource? Compact(BitmapSource? source)
    {
        if(source is null)return null;
        double scale=Math.Min(1,180.0/Math.Max(source.PixelWidth,source.PixelHeight));
        BitmapSource resized=scale<1?new TransformedBitmap(source,new ScaleTransform(scale,scale)):source;
        var pixels=new FormatConvertedBitmap(resized,PixelFormats.Bgra32,null,0);
        int stride=pixels.PixelWidth*4;
        var buffer=new byte[stride*pixels.PixelHeight];pixels.CopyPixels(buffer,stride,0);
        var result=BitmapSource.Create(pixels.PixelWidth,pixels.PixelHeight,96,96,PixelFormats.Bgra32,null,buffer,stride);
        result.Freeze();return result;
    }

    private async Task FillViewportAsync()
    {
        // Layout can synchronously raise another ScrollChanged event.
        // Own the entire fill loop, including the layout call.
        if(_filling||_closed||!IsLoaded)return;
        _filling=true;
        try
        {
            while(_hasMore&&!_closed&&_scroll.ScrollableHeight-_scroll.VerticalOffset<=Math.Max(160,_scroll.ViewportHeight))
            {
                await LoadMoreAsync();
                if(_closed)return;
                _scroll.UpdateLayout();
            }
        }
        finally{_filling=false;}
    }

    private async Task LoadMoreAsync()
    {
        if(_busy||_closed||!_hasMore)return;
        _busy=true;_status.Text=UiLanguage.T("Vorschaudaten werden vorbereitet");
        var token=_lifetime.Token;
        try
        {
            // Capture the complete candidate list once; only decode
            // small batches of previews as the viewport advances.
            _choices??=await Task.Run(()=>new PersonRegister(_database).PortraitChoices(_personId,0,int.MaxValue,token),token);
            if(_closed)return;
            var choices=_choices.Skip(_next).Take(BatchSize).ToArray();
            var batch=await Task.Run(()=>
            {
                using var reader=new FacePreviewReader(_database);
                var photos=new List<(long Id,BitmapSource? Bitmap)>();
                foreach(var p in choices)
                {
                    token.ThrowIfCancellationRequested();
                    photos.Add((p.ImageId,Compact(reader.Load(p.ImageId,p.X,p.Y,p.Width,p.Height,token))));
                }
                return photos;
            },token);
            if(_closed)return;
            foreach(var (id,bitmap) in batch)
            {
                var button=new Button{Width=108,Height=140,Margin=new Thickness(3),Padding=new Thickness(2),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
                if(bitmap is null)
                {
                    button.Content=new TextBlock{Text=UiLanguage.T("Vorschau nicht verfügbar"),TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center};
                    button.IsEnabled=false;
                }
                else
                {
                    button.Content=new Image{Source=bitmap,Stretch=Stretch.Uniform};
                    button.Click+=(_,_)=>{SelectedImageId=id;DialogResult=true;};
                }
                _photos.Children.Add(button);
            }
            _status.Text=_photos.Children.Count==0?UiLanguage.T("Keine Fotos mit Personentag vorhanden."):"";
            _next+=choices.Length;
            _hasMore=_next<_choices.Count;
        }
        catch(OperationCanceledException){_hasMore=false;}
        catch(Exception ex)
        {
            _hasMore=false;
            PCasaDiagnostics.Write("Person.PortraitPicker",ex);
            if(!_closed)_status.Text=UiLanguage.T("Personendaten konnten nicht geladen werden.");
        }
        finally{_busy=false;}
    }
}
