using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Controls;

namespace PCasa.App;

public partial class MainWindow
{
    private HashSet<long>? _manualFaceReviewImages;
    private string? _manualReviewFaceFilter;
    private ManualFaceReviewRow[] _manualFaceRows=Array.Empty<ManualFaceReviewRow>();
    private CancellationTokenSource? _manualReviewLoad;
    private CancellationTokenSource? _manualPreviewLoad;
    private readonly SemaphoreSlim _manualPreviewGate=new(4,4);
    private long[]? _manualReviewOriginalSelection;
    private (long ImageId,double RelativeY)? _manualReviewOriginalAnchor;
    private bool _manualReviewPublishing,_manualFaceMutating;
    public sealed record ManualFaceReviewGroup(long? PersonId,long SingletonId,string Label);
    public sealed record ManualFaceReviewRow(FacePersonOperations.Face Face,string Name,bool Ignored=false)
    {
        public bool CanConfirm=>!Ignored&&Face.PersonId.HasValue&&Face.State==FaceAssignmentState.Automatic&&Name!="?";
        public string Label=>Name;
        public string IgnoreActionLabel=>UiLanguage.T(Ignored?"Wiederherstellen":"Ignorieren");
        // Never merge distinct unknown clusters just because both are labelled '?'.
        public ManualFaceReviewGroup GroupKey=>new(Face.PersonId,Face.PersonId.HasValue?0:Face.Id,Name);
    }
    private void PublishManualFaceRows(ManualFaceReviewRow[] rows)
    {
        var selected=ManualFaceReviewList.SelectedItems.Cast<ManualFaceReviewRow>().Select(r=>r.Face.Id).ToHashSet();
        _manualReviewPublishing=true;
        try
        {
            _manualPreviewLoad?.Cancel();_manualPreviewLoad?.Dispose();_manualPreviewLoad=new CancellationTokenSource();
            _manualFaceRows=rows;
            var view=new ListCollectionView(rows);
            if(ManualFaceGroupToggle.IsChecked==true)
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ManualFaceReviewRow.GroupKey)));
            ManualFaceReviewList.ItemsSource=view;
            foreach(var row in rows.Where(r=>selected.Contains(r.Face.Id)))ManualFaceReviewList.SelectedItems.Add(row);
        }
        finally{_manualReviewPublishing=false;}
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
        UpdateManualFaceActions();
        PublishManualReviewBounds();
    }

    private void ManualFaceGroupToggle_Changed(object sender,RoutedEventArgs e)
    {
        if(_manualFaceReviewImages is not null)PublishManualFaceRows(_manualFaceRows);
    }
    private void SelectManualFaceGroup_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not FrameworkElement{DataContext:CollectionViewGroup group}||_manualFaceMutating)return;
        _manualReviewPublishing=true;
        try
        {
            ManualFaceReviewList.SelectedItems.Clear();
            foreach(var row in group.Items.OfType<ManualFaceReviewRow>())ManualFaceReviewList.SelectedItems.Add(row);
        }
        finally{_manualReviewPublishing=false;}
        UpdateManualFaceSelection();
    }
    private ManualFaceReviewRow[] SelectedManualFaceRows()
        =>ManualFaceReviewList.SelectedItems.Cast<ManualFaceReviewRow>().ToArray();
    private void UpdateManualFaceActions()
    {
        var rows=SelectedManualFaceRows();
        ManualFaceConfirmSelected.IsEnabled=!_manualFaceMutating&&rows.Length>0&&rows.All(r=>r.CanConfirm);
        ManualFaceAssignSelected.IsEnabled=ManualFaceIgnoreSelected.IsEnabled=!_manualFaceMutating&&rows.Length>0;
        ManualFaceIgnoreSelected.SetBinding(ContentControl.ContentProperty,UiLanguage.BindingFor(
            _manualReviewFaceFilter=="FacesIgnored"?"Wiederherstellen":"Ignorieren"));
    }
    private async void ManualFaceConfirmSelected_Click(object sender,RoutedEventArgs e)
    {
        var rows=SelectedManualFaceRows();
        if(rows.Length>0&&rows.All(r=>r.CanConfirm))await ApplyManualFaceDecisionAsync(rows,false,true);
    }
    private async void ManualFaceAssignSelected_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(SelectedManualFaceRows(),false);
    private async void ManualFaceIgnoreSelected_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(SelectedManualFaceRows(),true);
    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> ManualReviewBounds()
    {
        var ids=ManualFaceReviewList.SelectedItems.Cast<ManualFaceReviewRow>().Select(r=>r.Face.Id).ToHashSet();
        return _manualFaceRows.Where(r=>ids.Count==0||ids.Contains(r.Face.Id)).GroupBy(r=>r.Face.ImageId).ToDictionary(g=>g.Key,
            g=>g.Select(r=>new FacePersonFilter.Bounds(r.Face.X,r.Face.Y,r.Face.Width,r.Face.Height)).ToArray());
    }
    private void PublishManualReviewBounds()
    {
        var bounds=ManualReviewBounds();
        BrowseSurface.SetFaceReviewBounds(bounds);
        if(_viewerOpen){_viewerFaceReviewBounds=bounds;ApplyViewerImageLayout();}
    }

    private Task ResumeManualFaceReviewAsync(HashSet<long> images)
    {
        if(images.Count==0||_shutdownStarted)return Task.CompletedTask;
        string? filter=!_appearance.GalleryAttributeFilterInverted&&CurrentAttributeFilter is "FacesUnknown" or "FacesPending" or "FacesIgnored"
            ?CurrentAttributeFilter:null;
        return BeginManualFaceReviewAsync(images,filter);
    }

    private async Task BeginManualFaceReviewAsync(HashSet<long> images,string? filter=null)
    {
        _manualReviewFaceFilter=filter;
        if(_manualFaceReviewImages is null)
        {
            _manualReviewOriginalSelection=_selectedImageIds.ToArray();
            _manualReviewOriginalAnchor=CaptureGalleryAnchor();
        }
        Volatile.Write(ref _manualFaceReviewImages,images);
        PublishManualFaceRows(Array.Empty<ManualFaceReviewRow>());
        ManualFaceReviewPanel.Visibility=Visibility.Visible;
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder",images.Count);
        await RefreshManualFaceReviewAsync();
    }

    private async Task RefreshManualFaceReviewAsync()
    {
        var scope=_manualFaceReviewImages;
        var faceFilter=_manualReviewFaceFilter;
        if(scope is null||_shutdownStarted)return;
        _manualReviewLoad?.Cancel();_manualReviewLoad?.Dispose();
        var token=(_manualReviewLoad=new CancellationTokenSource()).Token;
        try
        {
            var rows=await _galleryCatalogReader.ReadAsync(t=>
            {
                var operations=new FacePersonOperations(_database);
                var faces=new List<FacePersonOperations.Face>();
                long after=0;
                while(true)
                {
                    var batch=operations.SelectedFaces(scope,Array.Empty<long>(),after,128,t,reviewOnly:true,galleryFaceFilter:faceFilter);
                    faces.AddRange(batch);
                    if(batch.Count<128)break;
                    after=batch[^1].Id;
                }
                var names=new FacePersonFilter(_database).Names(faces.Where(f=>f.PersonId.HasValue)
                    .Select(f=>f.PersonId!.Value).Distinct().ToArray(),t);
                return faces.Select(f=>new ManualFaceReviewRow(f,f.PersonId is long person?names.GetValueOrDefault(person,"?"):"?",faceFilter=="FacesIgnored")).ToArray();
            },cancellationToken:token);
            if(token.IsCancellationRequested||!ReferenceEquals(scope,_manualFaceReviewImages))return;
            if(!_manualFaceRows.SequenceEqual(rows))PublishManualFaceRows(rows);
            else ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
            if(_viewerOpen)
            {
                PublishManualReviewBounds();
            }
            else await ApplyTagFilterAsync(preserveFaceAnchor:true,cancellationToken:token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReview",ex);}
    }

    private async void CloseManualFaceReview_Click(object sender,RoutedEventArgs e)=>await CloseManualFaceReviewAsync();
    private async Task CloseManualFaceReviewAsync()
    {
        if(_manualFaceReviewImages is null)return;
        Volatile.Write(ref _manualFaceReviewImages,null);
        _manualReviewFaceFilter=null;
        _manualReviewLoad?.Cancel();_manualPreviewLoad?.Cancel();
        _manualFaceRows=Array.Empty<ManualFaceReviewRow>();
        ManualFaceReviewList.ItemsSource=null;ManualFaceReviewPanel.Visibility=Visibility.Collapsed;
        await ApplyTagFilterAsync(preserveFaceAnchor:true);
        if(_manualReviewOriginalSelection is { } ids)
        {
            var visible=_displayedBrowseIndex.Select(i=>i.ImageId).ToHashSet();
            _selectedImageIds.Clear();_selectedImageIds.UnionWith(ids.Where(visible.Contains));
            ApplyGallerySelection();
        }
        if(_manualReviewOriginalAnchor is { } anchor)
        {
            BrowseScrollViewer.UpdateLayout();
            if(BrowseSurface.GetImageAnchorOffset(anchor.ImageId,anchor.RelativeY) is double top)
                BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
        }
        _manualReviewOriginalSelection=null;_manualReviewOriginalAnchor=null;
    }

    private async void ManualFacePreview_Loaded(object sender,RoutedEventArgs e)
    {if(sender is Image image)await LoadManualFacePreviewAsync(image);}
    private async void ManualFacePreview_DataContextChanged(object sender,DependencyPropertyChangedEventArgs e)
    {if(sender is Image image&&image.IsLoaded)await LoadManualFacePreviewAsync(image);}
    private async Task LoadManualFacePreviewAsync(Image image)
    {
        image.Source=null;
        if(image.DataContext is not ManualFaceReviewRow row||_manualPreviewLoad is null)return;
        var token=_manualPreviewLoad.Token;
        try
        {
            await _manualPreviewGate.WaitAsync(token);
            try
            {
                if(!ReferenceEquals(image.DataContext,row)||!image.IsLoaded)return;
                var face=row.Face;
                var bitmap=await Task.Run(()=>
                {
                    using var reader=new FacePreviewReader(_database);
                    return reader.LoadCached(face.ImageId,face.X,face.Y,face.Width,face.Height,token);
                },token);
                if(bitmap is null&&ReferenceEquals(image.DataContext,row)&&image.IsLoaded)
                    bitmap=await FacePreviewReader.LoadMissingAsync(()=>
                    {
                        using var reader=new FacePreviewReader(_database);
                        return reader.Load(face.ImageId,face.X,face.Y,face.Width,face.Height,token);
                    },token);
                if(!token.IsCancellationRequested&&ReferenceEquals(image.DataContext,row))image.Source=bitmap;
            }
            finally{_manualPreviewGate.Release();}
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualPreview",ex);}
    }

    private void ManualFaceSelection_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(_manualReviewPublishing||_manualFaceReviewImages is null)return;
        UpdateManualFaceSelection();
    }
    private void UpdateManualFaceSelection()
    {
        UpdateManualFaceActions();
        PublishManualReviewBounds();
        if(_viewerOpen)return;
        var rows=SelectedManualFaceRows();
        if(rows.Length==0)return;
        _selectedImageIds.Clear();_selectedImageIds.UnionWith(rows.Select(r=>r.Face.ImageId));ApplyGallerySelection();
        var id=rows[^1].Face.ImageId;
        if(BrowseSurface.GetImageAnchorOffset(id,0) is double top)
            BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
    }

    private void ManualFaceReview_DoubleClick(object sender,MouseButtonEventArgs e)
    {
        for(var element=e.OriginalSource as DependencyObject;element is not null;)
        {
            if(element is Button)return;
            element=element is System.Windows.Media.Visual?System.Windows.Media.VisualTreeHelper.GetParent(element):LogicalTreeHelper.GetParent(element);
        }
        if(ManualFaceReviewList.SelectedItem is ManualFaceReviewRow row)
            BrowseSurface_ImageOpened(BrowseSurface,new BrowseImageClickedEventArgs(row.Face.ImageId,ModifierKeys.None));
    }

    private async void ManualFaceConfirm_Click(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement{DataContext:ManualFaceReviewRow row}&&row.CanConfirm)
            await ApplyManualFaceDecisionAsync(new[]{row},false,true);
    }
    private async void ManualFaceAssign_Click(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement{DataContext:ManualFaceReviewRow row})
            await ApplyManualFaceDecisionAsync(new[]{row},false);
    }
    private async void ManualFaceIgnore_Click(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement{DataContext:ManualFaceReviewRow row})
            await ApplyManualFaceDecisionAsync(new[]{row},true);
    }

    private bool TrySelectManualFaceInViewer(MouseButtonEventArgs e)
    {
        if(_viewerSequence is null||_viewerCurrentIndex<0||_viewerCurrentIndex>=_viewerSequence.Count)return false;
        var image=ActiveViewerImage;
        if(image.ActualWidth<=0||image.ActualHeight<=0)return false;
        var p=e.GetPosition(image);
        double x=p.X/image.ActualWidth,y=p.Y/image.ActualHeight;
        var id=_viewerSequence.At(_viewerCurrentIndex).ImageId;
        var row=_manualFaceRows.Where(r=>r.Face.ImageId==id&&x>=r.Face.X&&x<=r.Face.X+r.Face.Width&&
            y>=r.Face.Y&&y<=r.Face.Y+r.Face.Height).OrderBy(r=>r.Face.Width*r.Face.Height).FirstOrDefault();
        if(row is null)return false;
        e.Handled=true;CancelViewerPendingClose();
        ManualFaceReviewList.SelectedItems.Clear();ManualFaceReviewList.SelectedItems.Add(row);
        _=ApplyManualFaceDecisionAsync(new[]{row},false);
        return true;
    }

    private async Task ApplyManualFaceDecisionAsync(ManualFaceReviewRow[] rows,bool ignore,bool confirm=false)
    {
        if(_manualFaceMutating||rows.Length==0||_manualFaceReviewImages is null||_shutdownStarted)return;
        var scope=_manualFaceReviewImages;
        _manualFaceMutating=true;
        UpdateManualFaceActions();
        bool committed=false;
        try
        {
            var selected=rows.Select(r=>new FacePersonOperations.Selection(r.Face.Id,r.Face.PersonId,r.Face.State)).ToArray();
            string? name=null,given=null,family=null;
            bool others=false;
            if(!ignore&&!confirm)
            {
                var proposal=rows.Select(r=>r.Name).Distinct().ToArray();
                var picker=new FaceGroupNameWindow(_database,proposal.Length==1&&proposal[0]!="?"?proposal[0]:null,
                    allowIgnoreOthers:true){Owner=_viewerFullscreenWindow??this};
                if(picker.ShowDialog()!=true)return;
                name=picker.TagName;given=picker.GivenName;family=picker.FamilyName;others=picker.IgnoreOthers;
            }
            await RunPersonGroupMutationAsync((ops,t)=>
            {
                if(ignore&&rows.All(r=>r.Ignored))
                {
                    // Individual ignore and legacy ignored identities are
                    // restored only for the explicitly selected observations.
                    var individual=selected.Where(x=>x.ExpectedState==FaceAssignmentState.Ignored).ToArray();
                    var legacy=selected.Where(x=>x.ExpectedState!=FaceAssignmentState.Ignored).ToArray();
                    if(individual.Length>0)ops.RestoreIgnored(individual,t);
                    if(legacy.Length>0)ops.Reject(legacy,t);
                }
                else if(ignore)ops.Ignore(selected,t);
                else if(confirm)ops.Confirm(selected,t);
                else ops.AssignNamed(selected,name!,given,family,others,t);
            },true);
            committed=true;
            if(ReferenceEquals(scope,_manualFaceReviewImages))
            {
                // Invalidate any snapshot started before the decision committed.
                _manualReviewLoad?.Cancel();
                var decided=rows.Select(r=>r.Face.Id).ToHashSet();
                var affected=rows.Select(r=>r.Face.ImageId).ToHashSet();
                PublishManualFaceRows(_manualFaceRows.Where(r=>!decided.Contains(r.Face.Id)&&
                    !(others&&affected.Contains(r.Face.ImageId)&&r.Face.State==FaceAssignmentState.Automatic)).ToArray());
                if(!_viewerOpen)await ApplyTagFilterAsync(preserveFaceAnchor:true);
                await RefreshManualFaceReviewAsync();
            }
            if(_sidebarMode=="Tags"&&!_viewerOpen)await RefreshTagSidebarAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualDecision",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally
        {
            _manualFaceMutating=false;
            UpdateManualFaceActions();
            if(committed)SchedulePersonGroupFollowUp();
        }
    }
}
