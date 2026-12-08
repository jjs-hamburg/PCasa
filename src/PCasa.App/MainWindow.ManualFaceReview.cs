using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;
using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Controls;

namespace PCasa.App;

public partial class MainWindow
{
    private HashSet<long>? _manualFaceReviewImages;
    private string? _manualReviewFaceFilter;
    private string? _manualReviewMinimumCompletedUtc;
    private Task? _manualReviewAnalysisCompletion;
    private bool _manualReviewCorrection,_manualReviewReturnToPeople;
    private HashSet<long>? _manualReviewAllowed;
    private readonly HashSet<long> _manualReviewDone=new();
    private HashSet<long>? _manualAnalysisScope;
    private ManualFaceReviewRow[] _manualFaceRows=Array.Empty<ManualFaceReviewRow>();
    private readonly HashSet<long> _manualPhotoSelection=new();
    private readonly GallerySelection _manualPhotoSelectionModel=new();
    private Dictionary<long,ManualFaceReviewRow[]> _manualRowsByPhoto=new();
    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> _manualAllBounds=new Dictionary<long,FacePersonFilter.Bounds[]>();
    private long? _manualConfirmedPersonId;
    private CancellationTokenSource? _manualReviewLoad;
    private CancellationTokenSource? _manualPreviewLoad;
    // The local viewport and the original-file fallback have independent
    // lifetimes and lanes. Never queue local JPEGs behind NAS reads.
    private readonly Dictionary<Image,ManualFaceReviewRow> _manualPreviewPending=new();
    private readonly Dictionary<long,(FacePersonOperations.Face Face,BitmapSource Bitmap,string Stamp)> _manualPreviewMemory=new();
    private readonly HashSet<(long Id,string Stamp)> _manualPreviewMissing=new();
    private bool _manualPreviewPumpRunning;
    private readonly Dictionary<Image,(ManualFaceReviewRow Row,string Stamp)> _manualPreviewVisible=new();
    private const int ManualPreviewMemoryLimit=192;
    private long[]? _manualReviewOriginalSelection;
    private (long ImageId,double RelativeY)? _manualReviewOriginalAnchor;
    private bool _manualReviewPublishing,_manualFaceMutating;
    private bool _openingManualFaceReview,_closingManualFaceReview;
    private string? _manualReviewPreviousSidebar;
    private bool _manualReviewPreviousGpsFullscreen;
    private bool _manualReviewLayoutActive;
    private System.Windows.Threading.DispatcherTimer? _manualProgressTimer;
    private string? _manualAnalysisKey;
    private int _manualAnalysisProcessed;

    public sealed class ManualFaceReviewRow(FacePersonOperations.Face face,string name,bool ignored=false,bool correction=false)
    {
        public FacePersonOperations.Face Face {get;}=face;
        public string Name {get;}=name;
        public bool Ignored {get;}=ignored;
        public bool Correction {get;}=correction;
        public bool CanConfirm=>!Ignored&&Face.PersonId.HasValue&&(Correction||Face.State==FaceAssignmentState.Automatic)&&Name!="?";
        public bool CanReject=>Correction&&!Ignored&&Face.PersonId.HasValue&&Name!="?";
        public string Label=>Name;
        // Presentation only; face identity and action selection are unchanged.
        public bool Grouped {get;set;}
        public long? DisplayGroupId {get;set;}
    }

    private void PublishManualFaceRows(ManualFaceReviewRow[] rows,bool resetSelection=false)
    {
        // Authoritative scope: auto-close and the upper gallery use ALL rows.
        var old=_manualFaceRows.ToDictionary(r=>r.Face.Id);
        _manualFaceRows=rows.Select(r=>old.TryGetValue(r.Face.Id,out var prior)&&
            prior.Face==r.Face&&prior.Name==r.Name&&prior.Ignored==r.Ignored&&prior.Correction==r.Correction?prior:r).ToArray();
        _manualRowsByPhoto=_manualFaceRows.GroupBy(r=>r.Face.ImageId).ToDictionary(g=>g.Key,g=>g.ToArray());
        _manualAllBounds=BoundsForRows(_manualFaceRows);
        // Keep still-displayed photos selected across incremental results.
        _manualPhotoSelection.IntersectWith(_manualRowsByPhoto.Keys);
        if(_manualPhotoSelection.Count==0)_manualPhotoSelectionModel.Reset();
        PublishManualFaceProjection(resetSelection);
    }

    private void PublishManualFaceProjection(bool resetSelection=false)
    {
        var previous=resetSelection?new HashSet<long>():SelectedManualFaceRows().Select(r=>r.Face.Id).ToHashSet();
        var rows=_manualPhotoSelection.Count==0?_manualFaceRows:
            _manualPhotoSelection.SelectMany(id=>_manualRowsByPhoto.GetValueOrDefault(id)??Array.Empty<ManualFaceReviewRow>())
                .OrderBy(r=>r.Face.Id).ToArray();
        bool grouped=ManualFaceGroupToggle.IsChecked==true;
        _manualReviewPublishing=true;
        try
        {
            // Single unknowns share a presentation-only null key, not
            // an identity. Repeated unknowns and named people stay separate.
            var repeatedUnknown=grouped?rows.Where(r=>r.Name=="?"&&r.Face.PersonId.HasValue)
                .GroupBy(r=>r.Face.PersonId!.Value).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet():new HashSet<long>();
            foreach(var row in rows)
            {
                row.Grouped=grouped;
                row.DisplayGroupId=row.Name!="?"||row.Face.PersonId is long id&&repeatedUnknown.Contains(id)
                    ?row.Face.PersonId:null;
            }
            var displayed=grouped?rows.GroupBy(r=>r.DisplayGroupId).SelectMany(g=>g).ToArray():rows;
            ManualFaceReviewList.ItemsSource=displayed;
            if(displayed.Length>0&&displayed.All(r=>previous.Contains(r.Face.Id)))ManualFaceReviewList.SelectAll();
            else foreach(var row in displayed.Where(r=>previous.Contains(r.Face.Id)))ManualFaceReviewList.SelectedItems.Add(row);
        }
        finally{_manualReviewPublishing=false;}
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
        UpdateManualFaceActionState();
        UpdateManualFaceSelection();
        UpdateGalleryInformation();
    }

    private void ManualFaceGroupToggle_Changed(object sender,RoutedEventArgs e)
    {
        if(_manualFaceReviewImages is not null&&!_manualFaceMutating)
            PublishManualFaceProjection();
    }

    private IEnumerable<ManualFaceReviewRow> ManualUnconfirmedPhotoFaces()
        =>_manualPhotoSelection.SelectMany(id=>_manualRowsByPhoto.GetValueOrDefault(id)??Array.Empty<ManualFaceReviewRow>())
            .Where(r=>!r.Ignored&&(r.Face.State==FaceAssignmentState.Automatic||
                r.Name=="?"&&r.Face.State!=FaceAssignmentState.Ignored));
    private ManualFaceReviewRow[] ManualIgnoreAllCandidates()=>ManualUnconfirmedPhotoFaces().ToArray();

    private async void ManualFaceIgnoreAll_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(ManualIgnoreAllCandidates(),true);
    private ManualFaceReviewRow[] SelectedManualFaceRows()=>ManualFaceReviewList?.SelectedItems.OfType<ManualFaceReviewRow>().ToArray()??Array.Empty<ManualFaceReviewRow>();
    private ManualFaceReviewRow[] DecisionRows(object sender)=>SelectedManualFaceRows();
    private void ManualFaceReviewList_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(_manualReviewPublishing||_manualFaceReviewImages is null)return;
        UpdateManualFaceActionState();
        UpdateManualFaceSelection();
        if(e.AddedItems.OfType<ManualFaceReviewRow>().LastOrDefault() is { } row)
            RevealManualFacePhoto(row);
    }

    private void RevealManualFacePhoto(ManualFaceReviewRow row)
    {
        if(_viewerOpen||_manualFaceReviewImages is null)return;
        // A selected crop does not change the upper photo FILTER. Resolve
        // the current layout and cancel older gallery reflow anchors before
        // revealing the actual source image.
        BrowseScrollViewer.UpdateLayout();
        if(BrowseSurface.GetImageAnchorOffset(row.Face.ImageId,-36) is double top)
        {
            MarkExplicitGalleryNavigation();
            var destination=Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight);
            BrowseScrollViewer.ScrollToVerticalOffset(destination);
            BrowseSurface.SetViewport(destination,Math.Max(1,BrowseScrollViewer.ViewportHeight));
        }
    }
    private void UpdateManualFaceActionState()
    {
        if(ManualFaceActions is null)return;
        var rows=SelectedManualFaceRows();
        bool available=!_manualFaceMutating&&rows.Length>0;
        bool ignored=_manualReviewFaceFilter=="FacesIgnored";
        ManualFaceSelectionCount.Text=UiLanguage.Format("{0:N0} Gesichter ausgewählt",rows.Length);
        ManualFaceConfirmButton.Visibility=ignored?Visibility.Collapsed:Visibility.Visible;
        ManualFaceAssignButton.Visibility=Visibility.Visible;
        ManualFaceIgnoreAllButton.Visibility=!ignored&&_manualConfirmedPersonId is null&&_manualPhotoSelection.Count>0
            ?Visibility.Visible:Visibility.Collapsed;
        ManualFaceIgnoreAllButton.IsEnabled=ManualFaceIgnoreAllButton.Visibility==Visibility.Visible&&
            !_manualFaceMutating&&ManualUnconfirmedPhotoFaces().Any();
        ManualFaceRejectButton.Visibility=_manualReviewCorrection&&!ignored?Visibility.Visible:Visibility.Collapsed;
        ManualFaceConfirmButton.IsEnabled=available&&rows.All(r=>r.CanConfirm);
        ManualFaceAssignButton.IsEnabled=available;
        ManualFaceRejectButton.IsEnabled=available&&rows.All(r=>r.CanReject);
        ManualFaceIgnoreButton.IsEnabled=ManualFaceDeleteButton.IsEnabled=available;
        ManualFaceIgnoreButton.Content=UiLanguage.T(ignored?"Wiederherstellen":"Ignorieren");
        ManualFaceDeleteButton.Content=UiLanguage.T("Kein Gesicht");
    }
    private void ManualFaceBoundsToggle_Changed(object sender,RoutedEventArgs e)
    {
        if(ManualFaceBoundsToggle is null||BrowseSurface is null)return;
        var show=ManualFaceBoundsToggle.IsChecked==true;
        BrowseSurface.SetFaceReviewBoundsVisible(show);
        if(!_manualReviewLayoutActive||_appearance.ShowFaceReviewBounds==show)return;
        _appearance.ShowFaceReviewBounds=show;SaveAppearance();
    }

    private void EnterManualFaceLayout()
    {
        if(!_manualReviewLayoutActive)
        {
            _manualReviewPreviousSidebar=_sidebarMode;
            _manualReviewPreviousGpsFullscreen=_gpsFullscreen;
            _manualReviewLayoutActive=true;
            _sidebarMode=null;_gpsFullscreen=false;
        }
        GalleryNavigationCommands.Visibility=Visibility.Collapsed;
        ManualFaceSizeSlider.Value=Math.Clamp(_appearance.FaceTileSize,64,300);
        ManualFaceBoundsToggle.IsChecked=_appearance.ShowFaceReviewBounds;
        double fraction=WorkspaceFraction(_appearance.FaceWorkspaceFraction,.48,.2,.8);
        ManualFaceGalleryRow.Height=new GridLength(1-fraction,GridUnitType.Star);
        ManualFaceListRow.Height=new GridLength(fraction,GridUnitType.Star);
        ManualFaceGalleryRow.MinHeight=100;ManualFaceListRow.MinHeight=110;
        ManualFaceSplitter.Visibility=Visibility.Visible;
        ManualFaceReviewPanel.Visibility=Visibility.Visible;
        UpdateWorkspaceLayoutPreservingGallery();
    }
    private void LeaveManualFaceLayout()
    {
        _manualProgressTimer?.Stop();
        GalleryNavigationCommands.Visibility=Visibility.Visible;
        ManualFaceSplitter.Visibility=ManualFaceReviewPanel.Visibility=Visibility.Collapsed;
        ManualFaceGalleryRow.MinHeight=ManualFaceListRow.MinHeight=0;
        ManualFaceGalleryRow.Height=new GridLength(1,GridUnitType.Star);
        ManualFaceListRow.Height=new GridLength(0);
        if(_manualReviewLayoutActive)
        {
            _manualReviewLayoutActive=false;
            _sidebarMode=_manualReviewPreviousSidebar;_gpsFullscreen=_manualReviewPreviousGpsFullscreen;
            UpdateWorkspaceLayoutPreservingGallery();
            if(_sidebarMode is not null)_=UpdateSidebarContentAsync();
        }
    }
    private void ManualFaceSizeSlider_ValueChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if(!_manualReviewLayoutActive||_appearance.FaceTileSize==e.NewValue)return;
        _appearance.FaceTileSize=e.NewValue;SaveAppearance();
    }
    private void ManualFaceSplitter_DragCompleted(object sender,System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        double total=ManualFaceGalleryRow.ActualHeight+ManualFaceListRow.ActualHeight;
        if(total>0&&_manualReviewLayoutActive)
        {
            _appearance.FaceWorkspaceFraction=Math.Clamp(ManualFaceListRow.ActualHeight/total,.2,.8);
            SaveAppearance();
        }
    }
    private void BeginManualProgress(HashSet<long> images)
    {
        _manualProgressTimer?.Stop();
        ManualFaceProgressText.Text="";
        if(!ReferenceEquals(images,_manualAnalysisScope))return;
        _manualAnalysisProcessed=0;
        _manualProgressTimer??=new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(250)};
        _manualProgressTimer.Tick-=ManualProgressTick;
        _manualProgressTimer.Tick+=ManualProgressTick;
        ManualProgressTick(null,EventArgs.Empty);
        _manualProgressTimer.Start();
    }
    private void ManualProgressTick(object? sender,EventArgs e)
    {
        var scope=_manualAnalysisScope;
        if(scope is null||!ReferenceEquals(scope,_manualFaceReviewImages)){_manualProgressTimer?.Stop();return;}
        if(_manualAnalysisKey is { } key)
        {
            var snapshot=_scheduler.Snapshot().LastOrDefault(x=>x.Key==key);
            if(snapshot is not null)
                _manualAnalysisProcessed=Math.Max(_manualAnalysisProcessed,Math.Min(scope.Count,snapshot.Processed));
        }
        ManualFaceProgressText.Text=UiLanguage.Format("Bild {0:N0}/{1:N0}",_manualAnalysisProcessed,scope.Count);
    }
    private static IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> BoundsForRows(IEnumerable<ManualFaceReviewRow> rows)
        =>rows.GroupBy(r=>r.Face.ImageId).ToDictionary(g=>g.Key,
            g=>g.Select(r=>new FacePersonFilter.Bounds(r.Face.X,r.Face.Y,r.Face.Width,r.Face.Height){FaceId=r.Face.Id}).ToArray());

    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> ManualReviewBounds()=>_manualAllBounds;
    private void PublishManualReviewBounds()
    {
        // Retain the authoritative bounds, but the surface draws and hit-tests only
        // selected faces while a crop selection exists.
        var selected=SelectedManualFaceRows();
        BrowseSurface.SetFaceReviewBounds(ManualReviewBounds());
        BrowseSurface.SetSelectedReviewFaces(selected.Select(r=>r.Face.Id).ToHashSet());
        if(_viewerOpen)
        {
            _viewerFaceReviewBounds=selected.Length==0?_manualAllBounds:BoundsForRows(selected);
            ApplyViewerImageLayout();
        }
    }

    private bool SelectFaceFromGalleryFrame(long imageId,long faceId,ModifierKeys modifiers)
    {
        if(_manualFaceReviewImages is null||_manualFaceMutating||
            !_manualRowsByPhoto.TryGetValue(imageId,out var rows))return false;
        var row=rows.FirstOrDefault(r=>r.Face.Id==faceId);
        if(row is null)return false;
        if(_manualPhotoSelection.Count>0&&!_manualPhotoSelection.Contains(imageId))
        {
            if((modifiers&ModifierKeys.Control)==0)_manualPhotoSelection.Clear();
            _manualPhotoSelection.Add(imageId);_manualPhotoSelectionModel.Reset();
            PublishManualFaceProjection();
        }
        _manualReviewPublishing=true;
        try{ManualFaceReviewList.SelectFaceItem(row,modifiers);}
        finally{_manualReviewPublishing=false;}
        ManualFaceReviewList.ScrollIntoView(row);
        UpdateManualFaceActionState();UpdateManualFaceSelection();
        return true;
    }

    private Task ResumeManualFaceReviewAsync(HashSet<long> images)
    {
        if(!FaceRecognitionEnabled||images.Count==0||_shutdownStarted)return Task.CompletedTask;
        string? filter=!_appearance.GalleryAttributeFilterInverted&&CurrentAttributeFilter is "FacesUnknown" or "FacesPending" or "FacesIgnored"
            ?CurrentAttributeFilter:null;
        return OpenManualFaceWorkspaceAsync(images,filter);
    }

    private async Task OpenManualFaceWorkspaceAsync(HashSet<long> images,string? filter=null,bool correction=false,HashSet<long>? allowed=null,string? minimumCompletedUtc=null,Task? analysisCompletion=null,long? confirmedPersonId=null)
    {
        if(!FaceRecognitionEnabled||_shutdownStarted||_manualFaceMutating||images.Count==0||
            _openingManualFaceReview||_closingManualFaceReview)return;
        _openingManualFaceReview=true;
        BrowseSurface.ResetFileGesture();
        try
        {
            if(_peopleWorkspace)
            {
                await SwitchWorkspaceAsync(false);
                _manualReviewReturnToPeople=true;
            }
            await BeginManualFaceReviewAsync(images,filter,correction,allowed,minimumCompletedUtc,analysisCompletion,confirmedPersonId);
        }
        finally{_openingManualFaceReview=false;}
    }

    private async Task BeginManualFaceReviewAsync(HashSet<long> images,string? filter=null,bool correction=false,HashSet<long>? allowed=null,string? minimumCompletedUtc=null,Task? analysisCompletion=null,long? confirmedPersonId=null)
    {
        _manualReviewFaceFilter=filter;
        _manualConfirmedPersonId=confirmedPersonId;
        _manualPhotoSelection.Clear();_manualPhotoSelectionModel.Reset();
        _manualReviewMinimumCompletedUtc=minimumCompletedUtc;
        _manualReviewAnalysisCompletion=analysisCompletion;
        _manualReviewCorrection=correction;
        _manualReviewAllowed=allowed;
        _manualReviewDone.Clear();
        if(_manualFaceReviewImages is null)
        {
            _manualReviewOriginalSelection=_selectedImageIds.ToArray();
            _manualReviewOriginalAnchor=CaptureGalleryAnchor();
        }
        _manualPreviewLoad?.Cancel();_manualPreviewLoad?.Dispose();_manualPreviewLoad=new CancellationTokenSource();
        _manualPreviewPending.Clear();_manualPreviewVisible.Clear();_manualPreviewMissing.Clear();_manualPreviewMemory.Clear();
        Volatile.Write(ref _manualFaceReviewImages,images);
        BrowseSurface.ResetFileGesture();
        _selectedImageIds.Clear();
        _gallerySelection.Reset();
        PublishManualFaceRows(Array.Empty<ManualFaceReviewRow>(),resetSelection:true);
        EnterManualFaceLayout();
        BeginManualProgress(images);
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder",images.Count);
        await RefreshManualFaceReviewAsync();
    }

    // True means a fresh, uncancelled read after successful completion of
    // this exact analysis request, including receipts for zero-face images.
    // A transiently empty list while analysis is running is never final.
    private async Task<bool> RefreshManualFaceReviewAsync()
    {
        var scope=_manualFaceReviewImages;
        var faceFilter=_manualReviewFaceFilter;
        var minimumCompletedUtc=_manualReviewMinimumCompletedUtc;
        var analysis=_manualReviewAnalysisCompletion;
        bool finalRead=minimumCompletedUtc is null||analysis is {IsCompletedSuccessfully:true};
        if(scope is null||_shutdownStarted||_manualFaceMutating)return false;
        var correction=_manualReviewCorrection;
        var confirmedPersonId=_manualConfirmedPersonId;
        var allowed=_manualReviewAllowed;
        var done=_manualReviewDone.ToHashSet();
        _manualReviewLoad?.Cancel();_manualReviewLoad?.Dispose();
        var token=(_manualReviewLoad=new CancellationTokenSource()).Token;
        try
        {
            var result=await _galleryCatalogReader.ReadAsync(t=>
            {
                bool allAnalyzed=finalRead&&(minimumCompletedUtc is null||
                    new FaceCatalogRepository(_database).AllSelectedAnalysisCompleted(scope,minimumCompletedUtc,t));
                var operations=new FacePersonOperations(_database);
                var faces=new List<FacePersonOperations.Face>();
                long after=0;
                while(true)
                {
                    var batch=operations.SelectedFaces(scope,
                        confirmedPersonId is long person?new[]{person}:Array.Empty<long>(),
                        after,128,t,reviewOnly:confirmedPersonId is null,
                        galleryFaceFilter:confirmedPersonId is null?faceFilter:null,
                        minimumCompletedUtc:minimumCompletedUtc);
                    faces.AddRange(batch.Where(f=>!done.Contains(f.Id)&&(allowed is null||allowed.Contains(f.Id))&&
                        (confirmedPersonId is null||f.PersonId==confirmedPersonId&&
                         f.State is FaceAssignmentState.Confirmed or FaceAssignmentState.Corrected)));
                    if(batch.Count<128)break;
                    after=batch[^1].Id;
                }
                var names=new FacePersonFilter(_database).Names(faces.Where(f=>f.PersonId.HasValue)
                    .Select(f=>f.PersonId!.Value).Distinct().ToArray(),t);
                return (Rows:faces.Select(f=>new ManualFaceReviewRow(f,f.PersonId is long person?names.GetValueOrDefault(person,"?"):"?",faceFilter=="FacesIgnored",correction)).ToArray(),
                    AllAnalyzed:allAnalyzed);
            },cancellationToken:token);
            if(token.IsCancellationRequested||_manualFaceMutating||!ReferenceEquals(scope,_manualFaceReviewImages))return false;
            var rows=result.Rows;
            if(!_manualFaceRows.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction)).SequenceEqual(rows.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction))))PublishManualFaceRows(rows);

            if(_viewerOpen)
            {
                PublishManualReviewBounds();
            }
            else await PublishManualReviewGalleryAsync(scope,token);
            UpdateGalleryInformation();
            return result.AllAnalyzed&&!token.IsCancellationRequested&&!_manualFaceMutating&&
                ReferenceEquals(scope,_manualFaceReviewImages)&&ReferenceEquals(analysis,_manualReviewAnalysisCompletion);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReview",ex);}
        return false;
    }

    private bool CanAutoCloseManualFaceReview(HashSet<long> scope,bool freshFinalRead)
        =>freshFinalRead&&!_shutdownStarted&&!_manualFaceMutating&&
          ReferenceEquals(scope,_manualFaceReviewImages)&&_manualReviewDone.Count>0&&_manualFaceRows.Length==0&&
          (_manualReviewMinimumCompletedUtc is null||_manualReviewAnalysisCompletion is {IsCompletedSuccessfully:true});

    // The existing projection can legitimately lose a race to another
    // gallery publication. Retry the current scope, never an old snapshot.
    private async Task PublishManualReviewGalleryAsync(HashSet<long> scope,CancellationToken token=default)
    {
        for(int attempt=0;attempt<4&&ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted&&!_viewerOpen;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try{if(await ApplyTagFilterAsync(preserveFaceAnchor:true,cancellationToken:token))return;}
            catch(OperationCanceledException)when(!token.IsCancellationRequested){}
        }
        if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted)
        {
            Interlocked.Exchange(ref _faceFilterRefreshDirty,1);
            ScheduleFaceFilterRefresh();
        }
    }

    private async void CloseManualFaceReview_Click(object sender,RoutedEventArgs e)=>await CloseManualFaceReviewAsync();
    private async Task CloseManualFaceReviewAsync()
    {
        if(_manualFaceReviewImages is null||_closingManualFaceReview)return;
        _closingManualFaceReview=true;
        BrowseSurface.ResetFileGesture();
        try
        {
        // Closing the presentation must never depend on scheduler progress.
        // An explicitly accepted transaction remains visible in Task Manager.
        Volatile.Write(ref _manualFaceReviewImages,null);
        _manualReviewFaceFilter=null;
        _manualConfirmedPersonId=null;
        _manualPhotoSelection.Clear();_manualPhotoSelectionModel.Reset();
        _manualReviewMinimumCompletedUtc=null;
        _manualReviewAnalysisCompletion=null;
        _manualReviewCorrection=false;_manualReviewAllowed=null;_manualReviewDone.Clear();
        var returnToPeople=_manualReviewReturnToPeople;_manualReviewReturnToPeople=false;
        _manualReviewLoad?.Cancel();_manualPreviewLoad?.Cancel();
        _manualPreviewPending.Clear();_manualPreviewVisible.Clear();_manualPreviewMissing.Clear();_manualPreviewMemory.Clear();
        _manualFaceRows=Array.Empty<ManualFaceReviewRow>();
        _manualRowsByPhoto.Clear();_manualAllBounds=new Dictionary<long,FacePersonFilter.Bounds[]>();
        ManualFaceReviewList.ItemsSource=null;
        BrowseSurface.SetSelectedReviewFaces(new HashSet<long>());
        LeaveManualFaceLayout();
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
        if(returnToPeople&&!_switchingWorkspaceMode&&!_shutdownStarted)await SwitchWorkspaceAsync(true);
        }
        finally
        {
            BrowseSurface.ResetFileGesture();
            _closingManualFaceReview=false;
        }
    }

    private void ManualFacePreview_Loaded(object sender,RoutedEventArgs e)
    {if(sender is Image image)QueueManualFacePreview(image);}
    private void ManualFacePreview_DataContextChanged(object sender,DependencyPropertyChangedEventArgs e)
    {if(sender is Image image&&image.IsLoaded)QueueManualFacePreview(image);}
    private void ManualFacePreview_Unloaded(object sender,RoutedEventArgs e)
    {
        if(sender is not Image image)return;
        _manualPreviewPending.Remove(image);_manualPreviewVisible.Remove(image);
        image.Source=null;
    }
    private void QueueManualFacePreview(Image image)
    {
        if(image.DataContext is not ManualFaceReviewRow row||_manualPreviewLoad is null)return;
        if(_manualPreviewVisible.TryGetValue(image,out var prior)&&ReferenceEquals(prior.Row,row)&&image.Source is not null)return;
        image.Source=null;
        _manualPreviewVisible.Remove(image);
        _manualPreviewPending[image]=row;
        if(_manualPreviewPumpRunning)return;
        _manualPreviewPumpRunning=true;
        _=Dispatcher.BeginInvoke(new Action(async()=>await PumpManualFacePreviewsAsync()),DispatcherPriority.Background);
    }
    private static BitmapSource CompactManualPreview(BitmapSource bitmap)
    {
        double scale=Math.Min(1,320d/Math.Max(bitmap.PixelWidth,bitmap.PixelHeight));
        BitmapSource result=scale<1?new TransformedBitmap(bitmap,new ScaleTransform(scale,scale)):bitmap;
        result.Freeze();return result;
    }
    private bool IsCurrentManualPreview(Image image,ManualFaceReviewRow row,CancellationToken token)
        =>!token.IsCancellationRequested&&image.IsLoaded&&ReferenceEquals(image.DataContext,row)&&_manualFaceReviewImages is not null;
    private void RememberManualPreview(ManualFaceReviewRow row,string stamp,BitmapSource bitmap)
    {
        _manualPreviewMemory.Remove(row.Face.Id);
        _manualPreviewMemory[row.Face.Id]=(row.Face,bitmap,stamp);
        while(_manualPreviewMemory.Count>ManualPreviewMemoryLimit)_manualPreviewMemory.Remove(_manualPreviewMemory.Keys.First());
    }
    private async Task PumpManualFacePreviewsAsync()
    {
        try
        {
            while(_manualPreviewPending.Count>0&&_manualPreviewLoad is {IsCancellationRequested:false})
            {
                var token=_manualPreviewLoad.Token;
                var requests=_manualPreviewPending.Take(16).ToArray();
                foreach(var request in requests)_manualPreviewPending.Remove(request.Key);
                requests=requests.Where(x=>IsCurrentManualPreview(x.Key,x.Value,token)).ToArray();
                if(requests.Length==0)continue;
                var rows=requests.Select(x=>x.Value).Distinct().ToArray();
                var memory=new Dictionary<long,(FacePersonOperations.Face Face,BitmapSource Bitmap,string Stamp)>(_manualPreviewMemory);
                var clock=System.Diagnostics.Stopwatch.StartNew();
                var local=await Task.Run(()=>
                {
                    using var reader=new FacePreviewReader(_database);
                    var sources=reader.ReadSources(rows.Select(r=>r.Face.ImageId),token);
                    var result=new List<(ManualFaceReviewRow Row,string Stamp,BitmapSource? Bitmap)>();
                    foreach(var row in rows)
                    {
                        token.ThrowIfCancellationRequested();
                        var f=row.Face;
                        if(!sources.TryGetValue(f.ImageId,out var source))continue;
                        // The immutable pixel fingerprint is the cache
                        // identity; never reuse an old crop after reanalysis.
                        string stamp=source.Stale||source.Pixels is null?"":Convert.ToHexString(source.Pixels)+":"+source.ResetGeneration;
                        BitmapSource? bitmap=null;
                        if(stamp.Length>0&&memory.TryGetValue(f.Id,out var cached)&&cached.Face.ImageId==f.ImageId&&cached.Face.X==f.X&&cached.Face.Y==f.Y&&cached.Face.Width==f.Width&&cached.Face.Height==f.Height&&cached.Stamp==stamp)
                            bitmap=cached.Bitmap;
                        else
                        {
                            var crop=reader.LoadCached(source,f.X,f.Y,f.Width,f.Height,token);
                            if(crop is not null)bitmap=CompactManualPreview(crop);
                        }
                        result.Add((row,stamp,bitmap));
                    }
                    return result;
                },token);
                if(token.IsCancellationRequested)continue;
                int hits=0;
                var byRow=requests.ToLookup(x=>x.Value);
                foreach(var (row,stamp,bitmap) in local)
                {
                    foreach(var (image,requested) in byRow[row])
                    {
                        if(!IsCurrentManualPreview(image,requested,token))continue;
                        _manualPreviewVisible[image]=(row,stamp);
                        if(bitmap is not null)image.Source=bitmap;
                    }
                    if(bitmap is not null)
                    {
                        hits++;if(stamp.Length>0)RememberManualPreview(row,stamp,bitmap);
                    }
                }
                PCasaDiagnostics.WriteMessage("Face.ManualPreviewTiming",$"Visible={rows.Length}; localHits={hits}; localMs={clock.ElapsedMilliseconds}.");
                // Only after ALL local hits are on screen: independently
                // schedule missing originals. Reuse the reader's existing
                // globally bounded fallback gate and per-source file lease.
                foreach(var group in local.Where(x=>x.Bitmap is null).GroupBy(x=>x.Row.Face.ImageId))
                    _=FillMissingManualPreviewsAsync(group.Select(x=>(x.Row,x.Stamp)).ToArray(),token);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualPreview",ex);}
        finally
        {
            _manualPreviewPumpRunning=false;
            if(_manualPreviewPending.Count>0&&_manualPreviewLoad is {IsCancellationRequested:false})
            {
                _manualPreviewPumpRunning=true;
                _=Dispatcher.BeginInvoke(new Action(async()=>await PumpManualFacePreviewsAsync()),DispatcherPriority.Background);
            }
        }
    }
    private async Task FillMissingManualPreviewsAsync((ManualFaceReviewRow Row,string Stamp)[] rows,CancellationToken token)
    {
        foreach(var (row,stamp) in rows)
        {
            var key=(row.Face.Id,stamp);
            if(token.IsCancellationRequested||!_manualPreviewVisible.Any(x=>ReferenceEquals(x.Value.Row,row)&&IsCurrentManualPreview(x.Key,row,token))||
                !_manualPreviewMissing.Add(key))continue;
            try
            {
                var f=row.Face;
                var bitmap=await FacePreviewReader.LoadMissingAsync(()=>
                {
                    using var reader=new FacePreviewReader(_database);
                    var crop=reader.Load(f.ImageId,f.X,f.Y,f.Width,f.Height,token);
                    return crop is null?null:CompactManualPreview(crop);
                },token);
                if(bitmap is null||token.IsCancellationRequested)continue;
                if(stamp.Length>0)RememberManualPreview(row,stamp,bitmap);
                foreach(var (image,visible) in _manualPreviewVisible.ToArray())
                    if(ReferenceEquals(visible.Row,row)&&visible.Stamp==stamp&&IsCurrentManualPreview(image,row,token))
                        image.Source=bitmap;
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.ManualPreviewMissing",ex);}
            finally{if(!token.IsCancellationRequested)_manualPreviewMissing.Remove(key);}
        }
    }

    // A lower crop selection highlights its source photos without turning
    // that selection into the upper photo filter or the global file selection.
    private IReadOnlySet<long> ManualReviewPhotoHighlights()
    {
        var selected=SelectedManualFaceRows();
        return selected.Length==0?_manualPhotoSelection:selected.Select(r=>r.Face.ImageId).ToHashSet();
    }

    private void UpdateManualFaceSelection()
    {
        PublishManualReviewBounds();
        if(_viewerOpen)return;
        if(_manualFaceReviewImages is not null)
            BrowseSurface.SetSelection(ManualReviewPhotoHighlights());
    }

    private void ManualFaceTile_PreviewMouseLeftButtonDown(object sender,MouseButtonEventArgs e)
    {
        // Own the gesture at the list, BEFORE the container's normal WPF
        // selection/mouse-capture handlers. The tick mark, image, padding and
        // caption are all part of the same tile, including recycled tiles.
        if(e.ChangedButton!=MouseButton.Left||_manualFaceReviewImages is null||_manualFaceMutating||
           e.OriginalSource is not DependencyObject source||
           ItemsControl.ContainerFromElement(ManualFaceReviewList,source) is not ListBoxItem tile||
           tile.DataContext is not ManualFaceReviewRow row)return;
        if(e.ClickCount==2)
        {
            e.Handled=true;
            BrowseSurface_ImageOpened(BrowseSurface,new BrowseImageClickedEventArgs(row.Face.ImageId,ModifierKeys.None));
            return;
        }
        var face=row.Face;
        var scope=_manualFaceReviewImages;
        FaceReviewPhotoWindow.BeginHold(tile,e,this,_database,face.ImageId,face.X,face.Y,face.Width,face.Height,
            modifiers=>
            {
                if(!ReferenceEquals(scope,_manualFaceReviewImages)||_manualFaceMutating||
                    !ManualFaceReviewList.Items.Contains(row))return;
                SelectManualReviewCrop(row,modifiers);
            },()=>ReferenceEquals(scope,_manualFaceReviewImages)&&ReferenceEquals(tile.DataContext,row)&&!_manualFaceMutating,
            captureHost:ManualFaceReviewList,inlineHost:MainLayout);
    }

    private void SelectManualReviewCrop(ManualFaceReviewRow row,ModifierKeys modifiers)
    {
        if(modifiers==ModifierKeys.None&&ManualFaceReviewList.SelectedItems.Contains(row))
        {
            // Only the clicked crop is deselected; the final deselection restores
            // the complete upper bounds without changing the explicit photo filter.
            ManualFaceReviewList.SelectedItems.Remove(row);
            return;
        }
        ManualFaceReviewList.SelectFaceItem(row,modifiers);
    }

    private async void ManualFaceConfirm_Click(object sender,RoutedEventArgs e)
    {
        var rows=DecisionRows(sender);
        if(rows.Length>0&&rows.All(r=>r.CanConfirm))await ApplyManualFaceDecisionAsync(rows,false,true);
    }
    private async void ManualFaceAssign_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(DecisionRows(sender),false);
    private async void ManualFaceIgnore_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(DecisionRows(sender),true);
    private async void ManualFaceReject_Click(object sender,RoutedEventArgs e)
    {
        var rows=DecisionRows(sender);
        if(rows.Length>0&&rows.All(r=>r.CanReject))await ApplyManualFaceDecisionAsync(rows,false,reject:true);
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
        if(_manualPhotoSelection.Count>0&&!_manualPhotoSelection.Contains(id))
        {
            _manualPhotoSelection.Clear();_manualPhotoSelection.Add(id);_manualPhotoSelectionModel.Reset();
            PublishManualFaceProjection();
        }
        _manualReviewPublishing=true;
        try{ManualFaceReviewList.SelectedItems.Clear();ManualFaceReviewList.SelectedItems.Add(row);}
        finally{_manualReviewPublishing=false;}
        PublishManualReviewBounds();
        UpdateManualFaceActionState();
        _=ApplyManualFaceDecisionAsync(new[]{row},false);
        return true;
    }

    private async void ManualFaceDelete_Click(object sender,RoutedEventArgs e)
        =>await ApplyManualFaceDecisionAsync(DecisionRows(sender),false,delete:true);

    private async Task ApplyManualFaceDecisionAsync(ManualFaceReviewRow[] rows,bool ignore,bool confirm=false,bool reject=false,bool delete=false)
    {
        if(!FaceRecognitionEnabled||_manualFaceMutating||rows.Length==0||_manualFaceReviewImages is null||_shutdownStarted)return;
        var scope=_manualFaceReviewImages;
        _manualFaceMutating=true;
        _manualReviewLoad?.Cancel();
        bool committed=false;
        try
        {
            ManualFaceReviewList.IsEnabled=false;
            ManualFaceGroupToggle.IsEnabled=false;
            UpdateManualFaceActionState();
            // The close button remains usable even while a P0 waits.
            var selected=rows.Select(r=>new FacePersonOperations.Selection(r.Face.Id,r.Face.PersonId,r.Face.State)).ToArray();
            string? name=null,given=null,family=null;
            if(!ignore&&!confirm&&!reject&&!delete)
            {
                var proposal=rows.Select(r=>r.Name).Distinct().ToArray();
                var picker=new FaceGroupNameWindow(_database,proposal.Length==1&&proposal[0]!="?"?proposal[0]:null,
                    allowIgnoreOthers:false){Owner=_viewerFullscreenWindow??this};
                if(picker.ShowDialog()!=true)return;
                name=picker.TagName;given=picker.GivenName;family=picker.FamilyName;
            }
            await RunPersonGroupMutationAsync((ops,t)=>
            {
                if(delete)ops.DeleteObservations(selected,t);
                else if(ignore&&rows.All(r=>r.Ignored))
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
                else if(reject)ops.Reject(selected,t);
                else ops.AssignNamed(selected,name!,given,family,false,t);
            },true);
            committed=true;
            if(ReferenceEquals(scope,_manualFaceReviewImages))
            {
                // Invalidate any snapshot started before the decision committed.
                _manualReviewLoad?.Cancel();
                var decided=rows.Select(r=>r.Face.Id).ToHashSet();
                _manualReviewDone.UnionWith(decided);
                PublishManualFaceRows(_manualFaceRows.Where(r=>!_manualReviewDone.Contains(r.Face.Id)).ToArray());
                if(!_viewerOpen)await PublishManualReviewGalleryAsync(scope);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualDecision",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally
        {
            _manualFaceMutating=false;
            ManualFaceReviewList.IsEnabled=ManualFaceGroupToggle.IsEnabled=true;
            UpdateManualFaceActionState();
            try
            {
                if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted)
                {
                    // Re-read after the commit before closing: new analysis
                    // results may have arrived while this decision was queued.
                    var finalRead=await RefreshManualFaceReviewAsync();
                    if(committed&&CanAutoCloseManualFaceReview(scope,finalRead))
                    {
                        if(_viewerOpen)ClosePhotoViewer();
                        await CloseManualFaceReviewAsync();
                    }
                }
                else if(committed&&!_shutdownStarted)await ApplyTagFilterAsync(preserveFaceAnchor:true);
                if(committed&&_sidebarMode=="Tags"&&!_viewerOpen)await RefreshTagSidebarAsync();
            }
            finally{if(committed)SchedulePersonGroupFollowUp();}
        }
    }
}
