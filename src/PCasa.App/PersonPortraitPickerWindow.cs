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
    private readonly Button _more=new(){MinWidth=110};
    private readonly TextBlock _status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6)};
    private long _after;
    private bool _busy,_closed;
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
        _more.Content=UiLanguage.T("Weitere Fotos");
        _more.Click+=async (_,_)=>await LoadMoreAsync();
        DockPanel.SetDock(_more,Dock.Left);footer.Children.Add(_more);
        var close=new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,MinWidth=90,HorizontalAlignment=HorizontalAlignment.Right};
        footer.Children.Add(close);
        DockPanel.SetDock(_status,Dock.Top);root.Children.Add(_status);
        root.Children.Add(new ScrollViewer{Content=_photos,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        Loaded+=async (_,_)=>await LoadMoreAsync();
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

    private async Task LoadMoreAsync()
    {
        if(_busy||_closed)return;
        _busy=true;_more.IsEnabled=false;_status.Text=UiLanguage.T("Vorschaudaten werden vorbereitet");
        var token=_lifetime.Token;var after=_after;
        try
        {
            var batch=await Task.Run(()=>
            {
                var choices=new PersonRegister(_database).PortraitChoices(_personId,after,BatchSize+1,token);
                using var reader=new FacePreviewReader(_database);
                var photos=new List<(long Id,BitmapSource? Bitmap)>();
                foreach(var p in choices.Take(BatchSize))
                {
                    token.ThrowIfCancellationRequested();
                    photos.Add((p.ImageId,Compact(reader.Load(p.ImageId,p.X,p.Y,p.Width,p.Height,token))));
                }
                return (photos,hasMore:choices.Count>BatchSize);
            },token);
            if(_closed)return;
            foreach(var (id,bitmap) in batch.photos)
            {
                _after=id;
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
            _status.Text=_photos.Children.Count==0?UiLanguage.T("Keine bestätigten Gesichter vorhanden."):"";
            _more.Visibility=batch.hasMore?Visibility.Visible:Visibility.Collapsed;
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Person.PortraitPicker",ex);
            if(!_closed)_status.Text=UiLanguage.T("Personendaten konnten nicht geladen werden.");
        }
        finally{_busy=false;if(!_closed)_more.IsEnabled=true;}
    }
}
