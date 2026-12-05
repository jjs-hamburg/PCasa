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
    public bool Changed{get;private set;}
    private bool _mutating;
    private readonly Dictionary<long,(Button Button,TextBlock Label)> _faceTiles=new();
    private readonly HashSet<long> _unavailableTitles=new();
    private readonly Func<Action<FacePersonOperations,CancellationToken>,Task>? _commit;
    public PersonPortraitPickerWindow(LocalDatabase database,long personId,string name,
        Func<Action<FacePersonOperations,CancellationToken>,Task>? commit=null)
    {
        _commit=commit;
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
        Closing+=(_,e)=>{if(_mutating)e.Cancel=true;};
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

    private async Task CorrectAsync(PersonRegister.Portrait portrait,GalleryFaceCorrectionWindow.Decision action)
    {
        if(_mutating||_commit is null||portrait.FaceId is not long id||_closed)return;
        _mutating=true;IsEnabled=false;
        try
        {
            var face=await Task.Run(()=>new FacePersonOperations(_database).ImageFaces(portrait.ImageId)
                .SingleOrDefault(f=>f.Id==id),_lifetime.Token);
            if(face is null)throw new InvalidOperationException("Face selection is stale.");
            var selection=new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)};
            string? name=null,given=null,family=null;bool others=false;
            if(action==GalleryFaceCorrectionWindow.Decision.Assign)
            {
                var picker=new FaceGroupNameWindow(_database,allowIgnoreOthers:true){Owner=this};
                if(picker.ShowDialog()!=true)return;
                name=picker.TagName;given=picker.GivenName;family=picker.FamilyName;others=picker.IgnoreOthers;
            }
            await _commit((ops,t)=>{
                if(action==GalleryFaceCorrectionWindow.Decision.Reject)ops.Reject(selection,t);
                else if(action==GalleryFaceCorrectionWindow.Decision.Ignore)ops.Ignore(selection,t);
                else ops.AssignNamed(selection,name!,given,family,others,t);
            });
            Changed=true;
            // Keep the original candidate in the open picker, even when
            // it ceases to be a portrait of the selected person. Its context
            // menu still addresses the same observation for a new assignment.
            var updated=await Task.Run(()=>new FacePersonOperations(_database).ImageFaces(portrait.ImageId)
                .SingleOrDefault(f=>f.Id==id),_lifetime.Token);
            var label=updated?.State==FaceAssignmentState.Ignored?UiLanguage.T("Ignoriert"):
                updated?.PersonId is long person?await Task.Run(()=>new FacePersonFilter(_database).Names(new[]{person}).GetValueOrDefault(person,"?")):"?";
            if(updated?.PersonId==_personId&&updated.State is FaceAssignmentState.Confirmed or FaceAssignmentState.Corrected)
                _unavailableTitles.Remove(portrait.ImageId);
            else _unavailableTitles.Add(portrait.ImageId);
            if(_faceTiles.TryGetValue(id,out var tile))
            {
                tile.Label.Text=label;tile.Label.Visibility=Visibility.Visible;
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Person.PortraitCorrection",ex);if(!_closed)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally{_mutating=false;IsEnabled=true;}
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

    private async Task FillMissingAsync(PersonRegister.Portrait portrait,Image image,TextBlock unavailable,CancellationToken token)
    {
        try
        {
            var bitmap=await FacePreviewReader.LoadMissingAsync(()=>
            {
                using var reader=new FacePreviewReader(_database);
                return Compact(reader.LoadPortrait(portrait,token));
            },token);
            if(!_closed&&!token.IsCancellationRequested&&bitmap is not null)
            {image.Source=bitmap;unavailable.Visibility=Visibility.Collapsed;}
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Person.PortraitPreview",ex);}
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
                var faces=reader.ReadSources(choices.Where(p=>p.FaceId.HasValue).Select(p=>p.ImageId),token);
                var whole=reader.ReadLocalPhotoPreviews(choices.Where(p=>!p.FaceId.HasValue).Select(p=>p.ImageId).ToArray(),token);
                var photos=new List<(PersonRegister.Portrait Portrait,BitmapSource? Bitmap)>();
                foreach(var p in choices)
                {
                    token.ThrowIfCancellationRequested();
                    var bitmap=p.FaceId.HasValue
                        ?faces.TryGetValue(p.ImageId,out var source)?reader.LoadCached(source,p.X,p.Y,p.Width,p.Height,token):null
                        :whole.GetValueOrDefault(p.ImageId);
                    photos.Add((p,Compact(bitmap)));
                }
                return photos;
            },token);
            if(_closed)return;
            foreach(var (portrait,bitmap) in batch)
            {
                var button=new Button{Width=108,Height=140,Margin=new Thickness(3),Padding=new Thickness(2),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
                var panel=new DockPanel();
                var label=new TextBlock{FontSize=11,TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center,Visibility=Visibility.Collapsed};
                DockPanel.SetDock(label,Dock.Bottom);panel.Children.Add(label);
                var preview=new Grid();
                var image=new Image{Source=bitmap,Stretch=Stretch.Uniform};
                var unavailable=new TextBlock{Text=UiLanguage.T("Vorschau nicht verfügbar"),TextWrapping=TextWrapping.Wrap,
                    TextAlignment=TextAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Visibility=bitmap is null?Visibility.Visible:Visibility.Collapsed};
                preview.Children.Add(image);preview.Children.Add(unavailable);panel.Children.Add(preview);
                button.Content=panel;
                if(portrait.FaceId is long faceId)_faceTiles[faceId]=(button,label);
                // Keep selection gated on a visible preview (or opening
                // the original via the context menu), not a blank button.
                button.Click+=(_,_)=>{if(image.Source is not null&&!_mutating&&!_unavailableTitles.Contains(portrait.ImageId)){SelectedImageId=portrait.ImageId;DialogResult=true;}};
                if(bitmap is null)_=FillMissingAsync(portrait,image,unavailable,token);
                var menu=new ContextMenu();
                void Add(string label,Action action){var item=new MenuItem{Header=UiLanguage.T(label)};item.Click+=(_,_)=>action();menu.Items.Add(item);}
                if(portrait.FaceId.HasValue&&_commit is not null)
                {
                    Add("Personenzuordnung entfernen",()=>_=CorrectAsync(portrait,GalleryFaceCorrectionWindow.Decision.Reject));
                    Add("Personenzuordnung korrigieren",()=>_=CorrectAsync(portrait,GalleryFaceCorrectionWindow.Decision.Assign));
                    Add("Gesicht ignorieren",()=>_=CorrectAsync(portrait,GalleryFaceCorrectionWindow.Decision.Ignore));
                }
                Add("Foto öffnen",()=>FaceReviewPhotoWindow.Show(this,_database,portrait.ImageId,
                    portrait.FaceId is long markerId?new FacePersonOperations.Face(markerId,portrait.ImageId,_personId,FaceAssignmentState.Confirmed,
                        portrait.X,portrait.Y,portrait.Width,portrait.Height):null));
                button.ContextMenu=menu;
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
