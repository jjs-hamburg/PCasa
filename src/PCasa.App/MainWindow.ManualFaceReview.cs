using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.ComponentModel;
using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Controls;

namespace PCasa.App;

public partial class MainWindow
{
    private HashSet<long>? _manualFaceReviewImages;
    private string? _manualReviewFaceFilter;
    private bool _manualReviewCorrection,_manualReviewReturnToPeople;
    private HashSet<long>? _manualReviewAllowed;
    private readonly HashSet<long> _manualReviewDone=new();
    private HashSet<long>? _manualAnalysisScope;
    private ManualFaceReviewRow[] _manualFaceRows=Array.Empty<ManualFaceReviewRow>();
    private CancellationTokenSource? _manualReviewLoad;
    private CancellationTokenSource? _manualPreviewLoad;
    private readonly SemaphoreSlim _manualPreviewGate=new(4,4);
    private long[]? _manualReviewOriginalSelection;
    private (long ImageId,double RelativeY)? _manualReviewOriginalAnchor;
    private bool _manualReviewPublishing,_manualFaceMutating;
    // One explicit selection model. The ListBox is only the virtualized
    // presentation; its native selection is not the action's input.
    public sealed class ManualFaceReviewGroup : INotifyPropertyChanged
    {
        public string Label {get;}
        public ManualFaceReviewRow[] Rows {get;}
        public ManualFaceReviewGroup(string label,ManualFaceReviewRow[] rows){Label=label;Rows=rows;}
        public ManualFaceReviewRow[] SelectedRows=>Rows.Where(r=>r.IsSelected).ToArray();
        public bool CanAct=>Rows.Any(r=>r.IsSelected);
        public bool CanConfirm=>CanAct&&Rows.Where(r=>r.IsSelected).All(r=>r.CanConfirm);
        public bool CanReject=>CanAct&&Rows.Where(r=>r.IsSelected).All(r=>r.CanReject);
        public Visibility RejectVisibility=>Rows[0].RejectVisibility;
        public string IgnoreActionLabel=>Rows[0].IgnoreActionLabel;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void NotifySelection()
        {
            PropertyChanged?.Invoke(this,new(nameof(CanAct)));
            PropertyChanged?.Invoke(this,new(nameof(CanConfirm)));
            PropertyChanged?.Invoke(this,new(nameof(CanReject)));
        }
    }

    public sealed class ManualFaceReviewRow : INotifyPropertyChanged
    {
        public FacePersonOperations.Face Face {get;}
        public string Name {get;}
        public bool Ignored {get;}
        public bool Correction {get;}
        public ManualFaceReviewRow(FacePersonOperations.Face face,string name,bool ignored=false,bool correction=false)
        {Face=face;Name=name;Ignored=ignored;Correction=correction;}
        public bool CanConfirm=>!Ignored&&Face.PersonId.HasValue&&(Correction||Face.State==FaceAssignmentState.Automatic)&&Name!="?";
        public bool CanReject=>Correction&&!Ignored&&Face.PersonId.HasValue&&Name!="?";
        public Visibility RejectVisibility=>Correction?Visibility.Visible:Visibility.Collapsed;
        public string Label=>Name;
        public string IgnoreActionLabel=>UiLanguage.T(Ignored?"Wiederherstellen":"Ignorieren");
        private ManualFaceReviewGroup? _groupKey;
        public ManualFaceReviewGroup? GroupKey
        {
            get=>_groupKey;
            internal set
            {
                if(ReferenceEquals(_groupKey,value))return;
                _groupKey=value;
                PropertyChanged?.Invoke(this,new(nameof(GroupKey)));
                PropertyChanged?.Invoke(this,new(nameof(Grouped)));
            }
        }
        public bool Grouped=>GroupKey is not null;
        internal Action? SelectionChanged {get;set;}
        private bool _selected;
        public bool IsSelected
        {
            get=>_selected;
            set
            {
                if(_selected==value)return;
                _selected=value;
                PropertyChanged?.Invoke(this,new(nameof(IsSelected)));
                GroupKey?.NotifySelection();SelectionChanged?.Invoke();
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private void PublishManualFaceRows(ManualFaceReviewRow[] rows,bool resetSelection=false)
    {
        var previous=_manualFaceRows.ToDictionary(r=>r.Face.Id,r=>r.IsSelected);
        var grouped=ManualFaceGroupToggle.IsChecked==true;
        _manualReviewPublishing=true;
        try
        {
            // Detach the old callbacks, including rows reused by a toggle.
            foreach(var row in _manualFaceRows)row.SelectionChanged=null;
            _manualPreviewLoad?.Cancel();_manualPreviewLoad?.Dispose();_manualPreviewLoad=new CancellationTokenSource();
            _manualFaceRows=rows;
            foreach(var row in rows)
            {
                row.GroupKey=null;
                row.IsSelected=resetSelection?grouped:previous.GetValueOrDefault(row.Face.Id,grouped);
            }
            if(grouped)
                foreach(var group in rows.GroupBy(r=>(r.Face.PersonId,Singleton:r.Face.PersonId.HasValue?0:r.Face.Id)))
                {
                    var members=group.ToArray();
                    var model=new ManualFaceReviewGroup(members[0].Name,members);
                    foreach(var row in members)row.GroupKey=model;
                }
            foreach(var row in rows)row.SelectionChanged=ManualFaceSelectionUpdated;
            var view=new ListCollectionView(rows);
            if(grouped)view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ManualFaceReviewRow.GroupKey)));
            ManualFaceReviewList.ItemsSource=view;
        }
        finally{_manualReviewPublishing=false;}
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
        PublishManualReviewBounds();
    }

    private void ManualFaceGroupToggle_Changed(object sender,RoutedEventArgs e)
    {
        if(_manualFaceReviewImages is not null&&!_manualFaceMutating)
            PublishManualFaceRows(_manualFaceRows,resetSelection:true);
    }

    private ManualFaceReviewRow[] SelectedManualFaceRows()=>_manualFaceRows.Where(r=>r.IsSelected).ToArray();

    private void ManualFaceSelectionUpdated()
    {
        if(!_manualReviewPublishing&&_manualFaceReviewImages is not null)UpdateManualFaceSelection();
    }

    private ManualFaceReviewRow[] DecisionRows(object sender)
    {
        // Explicit Tag bindings survive grouping, virtualization and the
        // Button template's own DataContext. Never use global SelectedItems.
        if(sender is not Button button)return Array.Empty<ManualFaceReviewRow>();
        var candidates=button.Tag switch
        {
            ManualFaceReviewRow row=>new[]{row},
            ManualFaceReviewGroup group=>group.SelectedRows,
            _=>Array.Empty<ManualFaceReviewRow>()
        };
        return candidates.Where(r=>_manualFaceRows.Any(current=>ReferenceEquals(current,r))).ToArray();
    }
    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> ManualReviewBounds()
    {
        var ids=SelectedManualFaceRows().Select(r=>r.Face.Id).ToHashSet();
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
        return OpenManualFaceWorkspaceAsync(images,filter);
    }

    private async Task OpenManualFaceWorkspaceAsync(HashSet<long> images,string? filter=null,bool correction=false,HashSet<long>? allowed=null)
    {
        if(_shutdownStarted||_manualFaceMutating||images.Count==0)return;
        if(_peopleWorkspace)
        {
            await SwitchWorkspaceAsync(false);
            _manualReviewReturnToPeople=true;
        }
        await BeginManualFaceReviewAsync(images,filter,correction,allowed);
    }

    private async Task BeginManualFaceReviewAsync(HashSet<long> images,string? filter=null,bool correction=false,HashSet<long>? allowed=null)
    {
        _manualReviewFaceFilter=filter;
        _manualReviewCorrection=correction;
        _manualReviewAllowed=allowed;
        _manualReviewDone.Clear();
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
        if(scope is null||_shutdownStarted||_manualFaceMutating)return;
        var correction=_manualReviewCorrection;
        var allowed=_manualReviewAllowed;
        var done=_manualReviewDone.ToHashSet();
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
                    faces.AddRange(batch.Where(f=>!done.Contains(f.Id)&&(allowed is null||allowed.Contains(f.Id))));
                    if(batch.Count<128)break;
                    after=batch[^1].Id;
                }
                var names=new FacePersonFilter(_database).Names(faces.Where(f=>f.PersonId.HasValue)
                    .Select(f=>f.PersonId!.Value).Distinct().ToArray(),t);
                return faces.Select(f=>new ManualFaceReviewRow(f,f.PersonId is long person?names.GetValueOrDefault(person,"?"):"?",faceFilter=="FacesIgnored",correction)).ToArray();
            },cancellationToken:token);
            if(token.IsCancellationRequested||_manualFaceMutating||!ReferenceEquals(scope,_manualFaceReviewImages))return;
            if(!_manualFaceRows.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction)).SequenceEqual(rows.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction))))PublishManualFaceRows(rows);
            else ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
            if(_viewerOpen)
            {
                PublishManualReviewBounds();
            }
            else await PublishManualReviewGalleryAsync(scope,token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReview",ex);}
    }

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
        if(_manualFaceReviewImages is null)return;
        // Closing the presentation must never depend on scheduler progress.
        // An explicitly accepted transaction remains visible in Task Manager.
        Volatile.Write(ref _manualFaceReviewImages,null);
        _manualReviewFaceFilter=null;
        _manualReviewCorrection=false;_manualReviewAllowed=null;_manualReviewDone.Clear();
        var returnToPeople=_manualReviewReturnToPeople;_manualReviewReturnToPeople=false;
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
        if(returnToPeople&&!_switchingWorkspaceMode&&!_shutdownStarted)await SwitchWorkspaceAsync(true);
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

    private void UpdateManualFaceSelection()
    {
        PublishManualReviewBounds();
        if(_viewerOpen)return;
        var rows=SelectedManualFaceRows();
        _selectedImageIds.Clear();_selectedImageIds.UnionWith(rows.Select(r=>r.Face.ImageId));ApplyGallerySelection();
    }

    private void ManualFaceReview_DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(sender is FrameworkElement{Tag:ManualFaceReviewRow row})
        {
            e.Handled=true;
            BrowseSurface_ImageOpened(BrowseSurface,new BrowseImageClickedEventArgs(row.Face.ImageId,ModifierKeys.None));
        }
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
        _manualReviewPublishing=true;
        try{foreach(var current in _manualFaceRows)current.IsSelected=ReferenceEquals(current,row);}
        finally{_manualReviewPublishing=false;}
        PublishManualReviewBounds();
        _=ApplyManualFaceDecisionAsync(new[]{row},false);
        return true;
    }

    private async Task ApplyManualFaceDecisionAsync(ManualFaceReviewRow[] rows,bool ignore,bool confirm=false,bool reject=false)
    {
        if(_manualFaceMutating||rows.Length==0||_manualFaceReviewImages is null||_shutdownStarted)return;
        var scope=_manualFaceReviewImages;
        _manualFaceMutating=true;
        _manualReviewLoad?.Cancel();
        bool committed=false;
        try
        {
            ManualFaceReviewList.IsEnabled=false;
            ManualFaceGroupToggle.IsEnabled=false;
            // The close button remains usable even while a P0 waits.
            var selected=rows.Select(r=>new FacePersonOperations.Selection(r.Face.Id,r.Face.PersonId,r.Face.State)).ToArray();
            string? name=null,given=null,family=null;
            bool others=false;
            if(!ignore&&!confirm&&!reject)
            {
                var proposal=rows.Select(r=>r.Name).Distinct().ToArray();
                var picker=new FaceGroupNameWindow(_database,proposal.Length==1&&proposal[0]!="?"?proposal[0]:null,
                    allowIgnoreOthers:rows.Length==1&&rows[0].GroupKey is null){Owner=_viewerFullscreenWindow??this};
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
                else if(reject)ops.Reject(selected,t);
                else ops.AssignNamed(selected,name!,given,family,others,t);
            },true);
            committed=true;
            if(ReferenceEquals(scope,_manualFaceReviewImages))
            {
                // Invalidate any snapshot started before the decision committed.
                _manualReviewLoad?.Cancel();
                var decided=rows.Select(r=>r.Face.Id).ToHashSet();
                var affected=rows.Select(r=>r.Face.ImageId).ToHashSet();
                var removed=_manualFaceRows.Where(r=>decided.Contains(r.Face.Id)||
                    (others&&affected.Contains(r.Face.ImageId)&&r.Face.State==FaceAssignmentState.Automatic)).Select(r=>r.Face.Id);
                _manualReviewDone.UnionWith(removed);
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
            try
            {
                if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted)
                {
                    // Re-read after the commit before closing: new analysis
                    // results may have arrived while this decision was queued.
                    if(committed)await RefreshManualFaceReviewAsync();
                    if(committed&&ReferenceEquals(scope,_manualFaceReviewImages)&&_manualFaceRows.Length==0&&
                        !ReferenceEquals(scope,_manualAnalysisScope))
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
