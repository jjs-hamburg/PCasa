using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private async Task ShowAssignFaceActionAsync(ContextMenu menu,MenuItem item,long[] images,long[] people,bool review,bool allPhotoFaces=false)
    {
        try
        {
            var exists=await Task.Run(()=>new FacePersonOperations(_database).SelectedFaces(images,people,
                limit:1,reviewOnly:review,allPhotoFaces:allPhotoFaces).Count>0);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted&&menu.Items.Contains(item)&&exists)
                item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.AssignContext",ex);}
    }

    private async Task AssignGalleryPhotoFacesAsync(long[] images,long[] people,bool review)
    {
        try
        {
            if(_shutdownStarted||_viewerOpen||images.Length==0)return;
            var faces=await Task.Run(()=>{
                var ops=new FacePersonOperations(_database);var result=new List<FacePersonOperations.Face>();
                long after=0;
                while(true)
                {
                    var batch=ops.SelectedFaces(images,people,after,128,reviewOnly:review);
                    result.AddRange(batch);
                    if(batch.Count<128)break;after=batch[^1].Id;
                }
                return result;
            });
            if(faces.Count==0)return;
            if(faces.GroupBy(x=>x.ImageId).Any(g=>g.Count()>1))
            {
                await CorrectGalleryFacesAsync(images,people,reviewOnly:review,assignOnly:true);
                return;
            }
            var name=faces.Select(x=>x.PersonId).Distinct().ToArray();
            string? proposed=null;
            if(name.Length==1&&name[0] is long id)
                proposed=await Task.Run(()=>new FacePersonFilter(_database).Names(new[]{id}).GetValueOrDefault(id));
            if(proposed=="?")proposed=null;
            var picker=new FaceGroupNameWindow(_database,proposed,allowIgnoreOthers:true){Owner=this};
            if(picker.ShowDialog()!=true)return;
            var selections=faces.Select(x=>new FacePersonOperations.Selection(x.Id,x.PersonId,x.State)).ToArray();
            var tag=picker.TagName;var given=picker.GivenName;var family=picker.FamilyName;var ignore=picker.IgnoreOthers;
            await _scheduler.EnqueueAsync("face:assign-photo:"+Guid.NewGuid().ToString("N"),
                SchedulerPriority.ManualAction,token=>
                {
                    new FacePersonOperations(_database,tagConfirmed:true).AssignNamed(selections,tag,given,family,ignore,token);
                    return Task.CompletedTask;
                });
            try{await RefreshAfterGalleryFaceCorrectionAsync();}
            finally{StartPendingTagDrain();_=AdmitFaceRegroupAsync();}
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.AssignGalleryPhoto",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }

    private async Task RefreshAfterGalleryFaceCorrectionAsync()
    {
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        var before=_selectedImageIds.ToHashSet();
        // Update the currently visible tags immediately after the catalog
        // commit, even if rebuilding the person's gallery takes longer.
        if(_sidebarMode=="Tags")await RefreshTagSidebarAsync();
        if(FaceReviewActive&&_peopleRegister is not null)
        {
            await _peopleRegister.FinishReviewAsync(_peopleRegister.ReviewSelection.ToArray());
            await PublishPeopleSelectionAsync(preserveSelection:true,previousSelection:before);
        }
        else
        {
            await ApplyTagFilterAsync(preserveFaceAnchor:true);
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        }
        if(_sidebarMode=="Tags"&&!before.SetEquals(_selectedImageIds))await RefreshTagSidebarAsync();
    }

    private async Task CorrectGalleryFacesAsync(long[] images,long[] people,bool ignoredOnly=false,bool pendingOnly=false,bool allImages=false,
        bool reviewOnly=false,bool assignOnly=false)
    {
        if(_shutdownStarted||(!allImages&&images.Length==0)||(!ignoredOnly&&people.Length==0&&allImages))return;
        // Person-directory review stays scoped. An explicit photo correction
        // shows every non-ignored face, even when opened from pending review.
        if(_peopleWorkspace&&_peopleRegister?.PendingOnly==true&&!ignoredOnly&&(allImages||reviewOnly||assignOnly))pendingOnly=true;
        try
        {
            var dialog=new GalleryFaceCorrectionWindow(_database,images,people,
                _appearance.PersonIndexByFamilyName,ignoredOnly,pendingOnly,allImages,reviewOnly,assignOnly){Owner=this};
            if(dialog.ShowDialog()!=true)return;
            var selection=dialog.Selection.ToArray();
            if(selection.Length==0)return;
            var action=dialog.Action;
            var tag=dialog.TargetTag;var given=dialog.TargetGiven;var family=dialog.TargetFamily;var ignore=dialog.IgnoreOthers;
            await _scheduler.EnqueueAsync("face:correction:"+Guid.NewGuid().ToString("N"),
                SchedulerPriority.ManualAction,token=>
                {
                    var ops=new FacePersonOperations(_database,tagConfirmed:true);
                    switch(action)
                    {
                        case GalleryFaceCorrectionWindow.Decision.Confirm:ops.Confirm(selection,token);break;
                        case GalleryFaceCorrectionWindow.Decision.Reject:ops.Reject(selection,token);break;
                        case GalleryFaceCorrectionWindow.Decision.Ignore:ops.Ignore(selection,token);break;
                        case GalleryFaceCorrectionWindow.Decision.Restore:ops.RestoreIgnored(selection,token);break;
                        case GalleryFaceCorrectionWindow.Decision.Assign:
                            if(tag is not null)ops.AssignNamed(selection,tag,given,family,ignore,token);
                            break;
                    }
                    return Task.CompletedTask;
                });
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                // Committed SQLite intent is already durable. Publish the
                // local result before admitting any original-file write.
                try{await RefreshAfterGalleryFaceCorrectionAsync();}
                finally{StartPendingTagDrain();_=AdmitFaceRegroupAsync();}
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.GalleryCorrection",ex);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }
}

internal sealed class GalleryFaceCorrectionWindow : Window
{
    internal enum Decision { Confirm,Reject,Ignore,Assign,Restore }
    private const int PageSize=16;
    private readonly LocalDatabase _database;
    private readonly long[] _images,_people;
    private readonly bool _byFamily;
    private readonly bool _ignoredOnly,_pendingOnly,_allImages,_reviewOnly,_assignOnly;
    private readonly Dictionary<long,FacePersonOperations.Selection> _selection=new();
    private readonly UniformGrid _tiles=new(){Columns=4,Rows=4};
    private readonly Button _previous=new(){Content="‹",Width=36,IsEnabled=false};
    private readonly Button _next=new(){Content="›",Width=36,IsEnabled=false};
    private readonly TextBlock _count=new(){VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,0,0)};
    private readonly List<Button> _commands=new();
    private readonly List<long> _pageStarts=new(){0};
    private int _page;
    private CancellationTokenSource? _load;
    private bool _closed;
    public Decision Action {get;private set;}
    public string? TargetTag {get;private set;}
    public string? TargetGiven {get;private set;}
    public string? TargetFamily {get;private set;}
    public bool IgnoreOthers {get;private set;}
    public IReadOnlyCollection<FacePersonOperations.Selection> Selection=>_selection.Values;

    public GalleryFaceCorrectionWindow(LocalDatabase database,long[] images,long[] people,bool byFamily,bool ignoredOnly=false,bool pendingOnly=false,bool allImages=false,bool reviewOnly=false,bool assignOnly=false)
    {
        _database=database;_images=images;_people=people;_byFamily=byFamily;_ignoredOnly=ignoredOnly;_pendingOnly=pendingOnly;_allImages=allImages;_reviewOnly=reviewOnly;_assignOnly=assignOnly;
        Title=ignoredOnly?UiLanguage.T("Ignorierte Gesichter wiederherstellen"):UiLanguage.T("Gesichter korrigieren");
        Width=860;Height=820;MinWidth=650;MinHeight=550;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(10)};
        Content=root;
        var footer=new StackPanel{Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var nav=new DockPanel{Margin=new Thickness(0,0,0,6)};
        var clear=new Button{Content=UiLanguage.T("Auswahl löschen"),Margin=new Thickness(6,0,0,0)};
        clear.Click+=(_,_)=>{
            _selection.Clear();
            foreach(var tile in _tiles.Children.OfType<ToggleButton>())tile.IsChecked=false;
            Sync();
        };
        DockPanel.SetDock(clear,Dock.Right);nav.Children.Add(clear);
        var selectPage=new Button{Content=UiLanguage.T("Alle auswählen"),Margin=new Thickness(6,0,0,0)};
        selectPage.Click+=(_,_)=>{foreach(var tile in _tiles.Children.OfType<ToggleButton>())if(tile.IsEnabled)tile.IsChecked=true;};
        DockPanel.SetDock(selectPage,Dock.Right);nav.Children.Add(selectPage);
        var pages=new StackPanel{Orientation=Orientation.Horizontal};
        pages.Children.Add(_previous);pages.Children.Add(_next);pages.Children.Add(_count);
        nav.Children.Add(pages);footer.Children.Add(nav);
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        footer.Children.Add(actions);
        void Add(string label,Decision action)
        {
            var button=new Button{Content=UiLanguage.T(label),Margin=new Thickness(3),Padding=new Thickness(7,4,7,4)};
            button.Click+=(_,_)=>Accept(action);
            _commands.Add(button);actions.Children.Add(button);
        }
        if(assignOnly)Add("Person zuordnen",Decision.Assign);
        else if(ignoredOnly)
        {
            Add("Wiederherstellen",Decision.Restore);
            Add("Person zuordnen",Decision.Assign);
        }
        else
        {
            Add("Zuordnung bestätigen",Decision.Confirm);
            Add("Zuordnung entfernen",Decision.Reject);
            Add("Person zuordnen",Decision.Assign);
            Add("Gesicht ignorieren",Decision.Ignore);
        }
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,Margin=new Thickness(3)});
        root.Children.Add(_tiles);
        _previous.Click+=async (_,_)=>{if(_page>0){_page--;await LoadAsync();}};
        _next.Click+=async (_,_)=>{if(_page+1<_pageStarts.Count){_page++;await LoadAsync();}};
        Loaded+=async (_,_)=>await LoadAsync();
        Closed+=(_,_)=>{_closed=true;_load?.Cancel();_load?.Dispose();};
        Sync();
    }

    private void Accept(Decision action)
    {
        if(_selection.Count==0)return;
        if(action==Decision.Assign)
        {
            var picker=new FaceGroupNameWindow(_database,allowIgnoreOthers:true){Owner=this};
            if(picker.ShowDialog()!=true)return;
            TargetTag=picker.TagName;TargetGiven=picker.GivenName;TargetFamily=picker.FamilyName;IgnoreOthers=picker.IgnoreOthers;
        }
        Action=action;
        DialogResult=true;
    }

    private void ShowOriginal(FacePersonOperations.Face face)
    {
        var window=new Window{Owner=this,Title=Title,Width=1000,Height=760,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        window.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        var root=new Grid{Margin=new Thickness(8)};
        var photo=new Image{Stretch=Stretch.Uniform};
        var overlay=new Canvas{IsHitTestVisible=false};
        var marker=new System.Windows.Shapes.Rectangle{Stroke=Brushes.OrangeRed,StrokeThickness=3};
        overlay.Children.Add(marker);root.Children.Add(photo);root.Children.Add(overlay);
        window.Content=root;
        using var cancel=new CancellationTokenSource();
        void Position()
        {
            if(photo.Source is not BitmapSource bitmap||root.ActualWidth<=0||root.ActualHeight<=0)return;
            var scale=Math.Min(root.ActualWidth/bitmap.PixelWidth,root.ActualHeight/bitmap.PixelHeight);
            var w=bitmap.PixelWidth*scale;var h=bitmap.PixelHeight*scale;
            Canvas.SetLeft(marker,(root.ActualWidth-w)/2+face.X*w);
            Canvas.SetTop(marker,(root.ActualHeight-h)/2+face.Y*h);
            marker.Width=face.Width*w;marker.Height=face.Height*h;
        }
        root.SizeChanged+=(_,_)=>Position();
        window.Closed+=(_,_)=>cancel.Cancel();
        window.Loaded+=async (_,_)=>
        {
            try
            {
                var token=cancel.Token;
                var loaded=await Task.Run(()=>
                {
                    var info=new PhotoViewerImageRepository(_database).Get(face.ImageId)
                        ??throw new InvalidOperationException("Image not in catalog.");
                    var result=PhotoViewerImageLoader.LoadVerified(info,4096,token);
                    if(info.ContentFingerprint is not null&&!info.ContentFingerprint.AsSpan().SequenceEqual(result.Hash))
                        throw new InvalidOperationException("Image content changed.");
                    return result.Bitmap;
                },token);
                if(!token.IsCancellationRequested){photo.Source=loaded;Position();}
            }
            catch(OperationCanceledException){}
            catch(Exception ex)
            {
                PCasaDiagnostics.Write("Face.CorrectionOriginal",ex);
                if(window.IsVisible)PcasaDialog.Show(window,UiLanguage.T("Bild konnte nicht geladen werden."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
            }
        };
        window.ShowDialog();
    }

    private void Sync()
    {
        _count.Text=_selection.Count.ToString("N0");
        foreach(var button in _commands)button.IsEnabled=_selection.Count>0;
    }

    private async Task LoadAsync()
    {
        if(_closed)return;
        _load?.Cancel();_load?.Dispose();_load=new CancellationTokenSource();
        var token=_load.Token;var after=_pageStarts[_page];var pageNumber=_page;
        _tiles.Children.Clear();_previous.IsEnabled=false;_next.IsEnabled=false;
        try
        {
            var page=await Task.Run(()=>
            {
                var faces=new FacePersonOperations(_database).SelectedFaces(_images,_people,after,PageSize+1,token,ignoredOnly:_ignoredOnly,pendingOnly:_pendingOnly,allImages:_allImages,reviewOnly:_reviewOnly,
                    allPhotoFaces:!_allImages&&!_ignoredOnly&&!_reviewOnly&&!_assignOnly);
                using var previews=new FacePreviewReader(_database);
                var names=new FacePersonFilter(_database).Names(faces.Where(f=>f.PersonId.HasValue)
                    .Select(f=>f.PersonId!.Value).Distinct().ToArray(),token);
                var result=new List<(FacePersonOperations.Face Face,BitmapSource? Preview,string Name)>();
                foreach(var face in faces.Take(PageSize))
                {
                    token.ThrowIfCancellationRequested();
                    BitmapSource? preview=null;
                    try{preview=previews.Load(face.ImageId,face.X,face.Y,face.Width,face.Height,token);}
                    catch(OperationCanceledException){throw;}
                    catch(Exception ex){PCasaDiagnostics.Write("Face.CorrectionCrop",ex);}
                    result.Add((face,preview,face.PersonId is long person?names.GetValueOrDefault(person,"?"):"?"));
                }
                return (Rows:result,More:faces.Count>PageSize);
            },token);
            if(_closed||token.IsCancellationRequested)return;
            if(_pageStarts.Count>pageNumber+1)
                _pageStarts.RemoveRange(pageNumber+1,_pageStarts.Count-pageNumber-1);
            if(page.More&&page.Rows.Count>0)_pageStarts.Add(page.Rows[^1].Face.Id);
            _previous.IsEnabled=_page>0;_next.IsEnabled=page.More;
            foreach(var (face,preview,name) in page.Rows)
            {
                var content=new Grid();
                content.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
                content.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
                if(preview is not null)content.Children.Add(new Image{Source=preview,Stretch=Stretch.Uniform});
                else content.Children.Add(new TextBlock{Text="👤",FontSize=28,TextAlignment=TextAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
                var label=new TextBlock{Text=(face.State==FaceAssignmentState.Ignored?"– ":face.State==FaceAssignmentState.Automatic?"? ":"✓ ")+name,
                    TextAlignment=TextAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
                Grid.SetRow(label,1);content.Children.Add(label);
                var tile=new ToggleButton{Content=content,Margin=new Thickness(3),Padding=new Thickness(3),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,IsChecked=_selection.ContainsKey(face.Id)};
                bool? beforeClick=tile.IsChecked;
                tile.PreviewMouseLeftButtonDown+=(_,e)=>
                {
                    if(e.ClickCount==1){beforeClick=tile.IsChecked;return;}
                    if(e.ClickCount!=2)return;
                    e.Handled=true;
                    tile.IsChecked=beforeClick;
                    ShowOriginal(face);
                };
                tile.Checked+=(_,_)=>{_selection[face.Id]=new(face.Id,face.PersonId,face.State);Sync();};
                tile.Unchecked+=(_,_)=>{_selection.Remove(face.Id);Sync();};
                _tiles.Children.Add(tile);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.CorrectionPage",ex);}
    }
}
