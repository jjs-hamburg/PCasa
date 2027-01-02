using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;
using System.Collections.ObjectModel;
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
    private readonly ObservableCollection<ManualFaceReviewRow> _manualDisplayedFaces=new();
    private readonly Dictionary<long,int> _manualPhotoOrder=new();
    private object? _manualPhotoOrderSource;
    private readonly List<long?> _manualGroupOrder=new();
    private ManualReviewGroups _manualGroups=new();
    private long[]? _manualDragFaces;
    private long? _manualDraggedGroup;
    private const string ManualFaceDragFormat="PCasa.ManualFaceReview";
    private readonly FaceReviewPhotoWindow.HoldPhotoCache _manualFullPhotoCache=new();
    private bool _manualProjectionGrouped;
    private long? _manualNextFace;
    private bool _manualAdvanceSelection;
    private bool _manualPhotoHoldActive,_manualFaceHoldRefreshDeferred;
    private long _manualProjectionVersion;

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
    private (long ImageId, double RelativeY, long SectionId)? _manualReviewOriginalAnchor;
    private bool _manualReviewPublishing,_manualFaceMutating;
    private bool _openingManualFaceReview,_closingManualFaceReview;
    private string? _manualReviewPreviousSidebar;
    private bool _manualReviewPreviousGpsFullscreen;
    private bool _manualReviewLayoutActive;
    private System.Windows.Threading.DispatcherTimer? _manualProgressTimer;
    private string? _manualAnalysisKey;
    private int _manualAnalysisProcessed;

    public sealed class ManualFaceReviewRow(FacePersonOperations.Face face,string name,bool ignored=false,bool correction=false) : INotifyPropertyChanged
    {
        public FacePersonOperations.Face Face {get;}=face;
        public string Name {get;}=name;
        public bool Ignored {get;}=ignored;
        public bool Correction {get;}=correction;
        public bool CanConfirm=>!Ignored&&Face.PersonId.HasValue&&(Correction||Face.State==FaceAssignmentState.Automatic)&&Name!="?";
        public bool CanReject=>Correction&&!Ignored&&Face.PersonId.HasValue&&Name!="?";
        public string Label=>DisplayGroupName;
        // Presentation only; face identity and action selection are unchanged.
        private bool _grouped;
        private long? _displayGroupId;
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool Grouped
        {
            get=>_grouped;
            set
            {
                if(_grouped==value)return;
                _grouped=value;
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Grouped)));
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(HasDisplayGroup)));
            }
        }
        public long? DisplayGroupId
        {
            get=>_displayGroupId;
            set
            {
                if(_displayGroupId==value)return;
                _displayGroupId=value;
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(HasDisplayGroup)));
            }
        }
        public bool HasDisplayGroup=>Grouped&&DisplayGroupId.HasValue;
        private string _displayGroupName=name;
        public string DisplayGroupName
        {
            get=>_displayGroupName;
            set
            {
                if(_displayGroupName==value)return;
                _displayGroupName=value;
                PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Label)));
            }
        }
        public long? DisplayGroupPersonId {get;set;}
    }

    // Review-local membership is assigned ONCE when an observation first
    // arrives. Catalog suggestions are input for new faces only. Existing
    // placement and proposal can change solely through a manual gesture.
    private sealed class ManualReviewGroups
    {
        private readonly Dictionary<long,long?> _members=new();
        private readonly Dictionary<(long Person,bool Named),long> _automatic=new();
        private readonly Dictionary<long,(string Name,long Person)> _proposals=new();
        private readonly HashSet<long> _established=new();
        private readonly Stack<Dictionary<long,long?>> _undo=new();
        private long _synthetic;

        private static string NameKey(string name)=>name.Trim().Normalize(System.Text.NormalizationForm.FormC);

        public long NewUnnamedGroup()
        {
            var id=--_synthetic;
            _established.Add(id);
            return id;
        }

        public void Reconcile(ManualFaceReviewRow[] rows)
        {
            var live=rows.Select(r=>r.Face.Id).ToHashSet();
            foreach(var id in _members.Keys.Where(id=>!live.Contains(id)).ToArray())_members.Remove(id);
            var named=_proposals.ToDictionary(p=>NameKey(p.Value.Name),p=>p.Key,StringComparer.OrdinalIgnoreCase);
            var allocated=_automatic.Values.ToHashSet();
            foreach(var row in rows)
            {
                if(_members.ContainsKey(row.Face.Id))continue;
                if(row.Face.PersonId is not long person){_members.Add(row.Face.Id,null);continue;}
                bool isNamed=row.Name!="?";
                var key=(person,isNamed);
                if(!_automatic.TryGetValue(key,out var group))
                {
                    if(isNamed&&named.TryGetValue(NameKey(row.Name),out var canonical))
                        group=canonical;
                    else
                    {
                        group=allocated.Contains(person)?--_synthetic:person;
                        if(isNamed)
                        {
                            _proposals.Add(group,(row.Name,person));
                            named.Add(NameKey(row.Name),group);
                            _established.Add(group);
                        }
                    }
                    _automatic.Add(key,group);allocated.Add(group);
                }
                _members.Add(row.Face.Id,group);
            }
            EstablishGroups();
        }

        private void EstablishGroups()
        {
            foreach(var group in _members.Values.Where(id=>id.HasValue).GroupBy(id=>id!.Value))
                if(group.Count()>1)_established.Add(group.Key);
        }

        public (long? Id,string Name,long? Person) Placement(long face)
        {
            if(!_members.TryGetValue(face,out var membership)||membership is not long group||
                !_established.Contains(group))return(null,"?",null);
            return _proposals.TryGetValue(group,out var proposal)
                ?(group,proposal.Name,proposal.Person):(group,"?",null);
        }

        public void Move(IEnumerable<long> faces,long? group)
        {
            var before=faces.Distinct().Where(_members.ContainsKey).ToDictionary(id=>id,id=>_members[id]);
            if(before.Count==0)return;
            _undo.Push(before);
            foreach(var id in before.Keys)_members[id]=group;
            EstablishGroups();
        }

        public bool Undo()
        {
            if(_undo.Count==0)return false;
            foreach(var pair in _undo.Pop())
                if(_members.ContainsKey(pair.Key))_members[pair.Key]=pair.Value;
            EstablishGroups();
            return true;
        }

        public void ClearUndo()=>_undo.Clear();
    }

    // Only explicit decisions/removal paths replace review membership.
    // Background snapshots refresh observation tokens for optimistic writes
    // and append new faces; omissions never silently remove a reviewed face.
    private void MergeManualFaceReviewResults(ManualFaceReviewRow[] incoming)
    {
        var latest=incoming.Where(r=>!_manualReviewDone.Contains(r.Face.Id)).ToDictionary(r=>r.Face.Id);
        // Finish consuming existing IDs before enumerating the remaining
        // dictionary values. Concat may otherwise size its array before
        // Select removes entries from the dictionary.
        var retained=_manualFaceRows.Where(r=>!_manualReviewDone.Contains(r.Face.Id))
            .Select(r=>latest.Remove(r.Face.Id,out var update)?update:r).ToArray();
        var merged=retained.Concat(latest.Values).ToArray();
        if(!_manualFaceRows.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction))
            .SequenceEqual(merged.Select(r=>(r.Face,r.Name,r.Ignored,r.Correction))))
            PublishManualFaceRows(merged);
    }

    private void PublishManualFaceRows(ManualFaceReviewRow[] rows,bool resetSelection=false)
    {
        // Authoritative scope: auto-close and the upper gallery use ALL rows.
        var old=_manualFaceRows.ToDictionary(r=>r.Face.Id);
        _manualFaceRows=rows.Select(r=>old.TryGetValue(r.Face.Id,out var prior)&&
            prior.Face==r.Face&&prior.Name==r.Name&&prior.Ignored==r.Ignored&&prior.Correction==r.Correction?prior:r).ToArray();
        _manualGroups.Reconcile(_manualFaceRows);
        _manualRowsByPhoto=_manualFaceRows.GroupBy(r=>r.Face.ImageId).ToDictionary(g=>g.Key,g=>g.ToArray());
        _manualAllBounds=BoundsForRows(_manualFaceRows);
        // Keep still-displayed photos selected across incremental results.
        var hidden=BrowseSurface.HiddenFolderIds;
        var currentIds=_manualPhotoSelectionModel.FollowsScope&&hidden.Count>0
            ?_browseIndex.Where(i=>!hidden.Contains(i.PhotoFolderId)&&_manualRowsByPhoto.ContainsKey(i.ImageId)).Select(i=>i.ImageId)
            :_manualRowsByPhoto.Keys.AsEnumerable();
        _manualPhotoSelectionModel.ReconcileScope(currentIds,_manualPhotoSelection);
        if(_manualPhotoSelection.Count==0&&!_manualPhotoSelectionModel.FollowsScope)_manualPhotoSelectionModel.Reset();
        PublishManualFaceProjection(resetSelection);
    }

    private void PublishManualFaceProjection(bool resetSelection=false)
    {
        var publication=++_manualProjectionVersion;
        var anchor=ManualFaceReviewList.CaptureReviewAnchor();
        var previous=resetSelection?new HashSet<long>():SelectedManualFaceRows().Select(r=>r.Face.Id).ToHashSet();
        var rows=_manualPhotoSelection.Count==0?_manualFaceRows:
            _manualPhotoSelection.SelectMany(id=>_manualRowsByPhoto.GetValueOrDefault(id)??Array.Empty<ManualFaceReviewRow>()).ToArray();
        // The upper review is a membership projection of the already
        // ordered browse index. Cache ranks for this immutable index/scope.
        if(!ReferenceEquals(_manualPhotoOrderSource,_browseIndex))
        {
            _manualPhotoOrderSource=_browseIndex;_manualPhotoOrder.Clear();
            int position=0;
            foreach(var photo in _browseIndex)
            {
                if(_manualFaceReviewImages?.Contains(photo.ImageId)==true)_manualPhotoOrder[photo.ImageId]=position;
                position++;
            }
        }
        rows=rows.OrderBy(r=>_manualPhotoOrder.GetValueOrDefault(r.Face.ImageId,int.MaxValue))
            .ThenBy(r=>_manualPhotoOrder.ContainsKey(r.Face.ImageId)?r.Face.X:0)
            .ThenBy(r=>_manualPhotoOrder.ContainsKey(r.Face.ImageId)?r.Face.Y:0)
            .ToArray();
        bool grouped=ManualFaceGroupToggle.IsChecked==true;
        bool geometryChanged=grouped!=_manualProjectionGrouped;
        _manualProjectionGrouped=grouped;
        bool collectionChanged=false;
        ManualFaceReviewRow? nextSelection=null;
        _manualReviewPublishing=true;
        try
        {
            var existingGroups=_manualGroupOrder.ToHashSet();
            foreach(var row in _manualFaceRows)
            {
                var placement=_manualGroups.Placement(row.Face.Id);
                geometryChanged|=row.Grouped!=grouped||row.DisplayGroupId!=placement.Id||row.DisplayGroupName!=placement.Name;
                row.Grouped=grouped;row.DisplayGroupId=placement.Id;
                row.DisplayGroupName=placement.Name;row.DisplayGroupPersonId=placement.Person;
            }
            var displayed=rows;
            if(grouped)
            {
                var groups=rows.GroupBy(r=>r.DisplayGroupId).ToArray();
                var order=_manualGroupOrder.Select((id,i)=>(id,i)).Where(x=>x.id.HasValue)
                    .ToDictionary(x=>x.id!.Value,x=>x.i);
                int Category(IGrouping<long?,ManualFaceReviewRow> g)=>g.Key is null?2:g.First().DisplayGroupPersonId.HasValue?0:1;
                var ordered=groups.OrderBy(g=>g.Key is null?2:g.Key is long id&&order.ContainsKey(id)?0:1)
                    .ThenBy(g=>g.Key is long id&&order.TryGetValue(id,out var rank)?rank:int.MaxValue)
                    .ThenBy(Category).ThenByDescending(g=>g.Count())
                    .ThenBy(g=>g.First().Name,StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(g=>g.Key).ToArray();
                displayed=ordered.SelectMany(g=>g).ToArray();
                // Append new groups without reordering established groups.
                foreach(var group in ordered)
                    if(existingGroups.Add(group.Key))_manualGroupOrder.Add(group.Key);
            }
            if(!ReferenceEquals(ManualFaceReviewList.ItemsSource,_manualDisplayedFaces))
                ManualFaceReviewList.ItemsSource=_manualDisplayedFaces;
            var desired=displayed.ToHashSet();
            // Retain existing containers: no ItemsSource replacement and no
            // collection reset when a decision removes one or several faces.
            for(int i=_manualDisplayedFaces.Count-1;i>=0;i--)
                if(!desired.Contains(_manualDisplayedFaces[i]))
                {_manualDisplayedFaces.RemoveAt(i);collectionChanged=true;}
            var retained=_manualDisplayedFaces.ToHashSet();
            for(int i=0;i<displayed.Length;i++)
            {
                if(i<_manualDisplayedFaces.Count&&ReferenceEquals(_manualDisplayedFaces[i],displayed[i]))continue;
                if(retained.Contains(displayed[i]))_manualDisplayedFaces.Move(_manualDisplayedFaces.IndexOf(displayed[i]),i);
                else _manualDisplayedFaces.Insert(i,displayed[i]);
                collectionChanged=true;
            }
            if(geometryChanged)ManualFaceReviewList.RefreshFaceGeometry();
            if(resetSelection)ManualFaceReviewList.ClearFaceSelection(focus:false);
            else
            {
                var restore=displayed.Where(r=>previous.Contains(r.Face.Id)).ToArray();
                if(!SelectedManualFaceRows().ToHashSet().SetEquals(restore))
                    ManualFaceReviewList.RestoreFaceSelection(restore);
            }
            if(_manualAdvanceSelection&&previous.Count>0&&ManualFaceReviewList.SelectedItems.Count==0)
            {
                nextSelection=displayed.FirstOrDefault(r=>r.Face.Id==_manualNextFace)??displayed.FirstOrDefault();
                if(nextSelection is not null)
                {
                    ManualFaceReviewList.SelectAfterDecision(nextSelection);
                    _manualFullPhotoCache.Get(nextSelection.Face.ImageId);
                }
            }
        }
        finally{_manualReviewPublishing=false;_manualNextFace=null;_manualAdvanceSelection=false;}
        if(!resetSelection&&(collectionChanged||geometryChanged||nextSelection is not null))
        {
            var next=nextSelection;
            var scope=_manualFaceReviewImages;
            _=Dispatcher.BeginInvoke(new Action(()=>
            {
                if(publication!=_manualProjectionVersion||!ReferenceEquals(scope,_manualFaceReviewImages)||scope is null)return;
                if(anchor is { } saved)ManualFaceReviewList.RestoreReviewAnchor(saved);
                if(next is not null&&ManualFaceReviewList.SelectedItems.Contains(next))
                {
                    ManualFaceReviewList.ScrollIntoView(next);
                    RevealManualFacePhoto(next);
                }
            }),DispatcherPriority.Loaded);
        }
        ManualFaceReviewCount.Text=UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",rows.Select(r=>r.Face.ImageId).Distinct().Count(),rows.Length);
        UpdateManualFaceActionState();
        UpdateManualFaceSelection();
        UpdateGalleryInformation();
    }

    private void ManualFaceGroupToggle_Changed(object sender,RoutedEventArgs e)
    {
        if(ManualFaceGroupToggle is null||!_manualReviewLayoutActive)return;
        var grouped=ManualFaceGroupToggle.IsChecked==true;
        if(_appearance.GroupFaceReview!=grouped)
        {
            _appearance.GroupFaceReview=grouped;
            SaveAppearance();
        }
        if(_manualFaceReviewImages is not null&&!_manualFaceMutating)
            PublishManualFaceProjection();
    }

    private IEnumerable<ManualFaceReviewRow> ManualUnconfirmedPhotoFaces()
        =>(_manualPhotoSelection.Count>0?_manualPhotoSelection:ManualReviewPhotoHighlights()).SelectMany(id=>_manualRowsByPhoto.GetValueOrDefault(id)??Array.Empty<ManualFaceReviewRow>())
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
        {
            _manualFullPhotoCache.Get(row.Face.ImageId);
            RevealManualFacePhoto(row);
        }
    }

    private void RevealManualFacePhoto(ManualFaceReviewRow row)
    {
        if(_viewerOpen||_manualFaceReviewImages is null)return;
        // A selected crop does not change the upper photo FILTER. Resolve
        // the current layout and cancel older gallery reflow anchors before
        // revealing the actual source image.
        if(BrowseSurface.GetImageAnchorOffset(row.Face.ImageId,-36) is double top)
        {
            if(top>=BrowseScrollViewer.VerticalOffset&&top<=BrowseScrollViewer.VerticalOffset+Math.Max(0,BrowseScrollViewer.ViewportHeight-100))return;
            MarkExplicitGalleryNavigation();
            var destination=Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight);
            BrowseScrollViewer.ScrollToVerticalOffset(destination);
            BrowseSurface.SetViewport(destination,Math.Max(1,BrowseScrollViewer.ViewportHeight));
        }
    }
    private void UpdateManualFaceActionState()
    {
        if(ManualFaceActions is null)return;
        var rows=_manualDraggedGroup.HasValue?ManualDragRows():SelectedManualFaceRows();
        bool available=!_manualFaceMutating&&rows.Length>0;
        bool ignored=_manualReviewFaceFilter=="FacesIgnored";
        ManualFaceSelectionCount.Text=UiLanguage.Format("{0:N0} Gesichter ausgewählt",rows.Length);
        ManualFaceConfirmButton.Visibility=ignored?Visibility.Collapsed:Visibility.Visible;
        ManualFaceAssignButton.Visibility=Visibility.Visible;
        ManualFaceIgnoreAllButton.Visibility=!ignored&&_manualConfirmedPersonId is null
            ?Visibility.Visible:Visibility.Collapsed;
        ManualFaceIgnoreAllButton.IsEnabled=ManualFaceIgnoreAllButton.Visibility==Visibility.Visible&&
            !_manualFaceMutating&&ManualUnconfirmedPhotoFaces().Any();
        ManualFaceRejectButton.Visibility=_manualReviewCorrection&&!ignored?Visibility.Visible:Visibility.Collapsed;
        ManualFaceConfirmButton.IsEnabled=available&&CanConfirmManualRows(rows);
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
        BrowseSurface.SetFaceReviewBoundsVisible(true);
        if(_viewerOpen)ApplyViewerImageLayout();
        if(!_manualReviewLayoutActive||_appearance.ShowFaceReviewBounds==show)return;
        _appearance.ShowFaceReviewBounds=show;SaveAppearance();
    }

    private void EnterManualFaceLayout()
    {
        UpdateEmptyCatalogPanel(false);
        if(!_manualReviewLayoutActive)
        {
            _manualReviewPreviousSidebar=_sidebarMode;
            if(_sidebarMode=="Tags")InvalidateTagSidebarSelection();
            _manualReviewPreviousGpsFullscreen=_gpsFullscreen;
            _manualReviewLayoutActive=true;
            _sidebarMode=null;_gpsFullscreen=false;
        }
        GalleryNavigationCommands.Visibility=Visibility.Collapsed;
        ManualFaceSizeSlider.Value=Math.Clamp(_appearance.FaceTileSize,64,300);
        ManualFaceGroupToggle.IsChecked=_appearance.GroupFaceReview;
        ManualFaceBoundsToggle.IsChecked=_appearance.ShowFaceReviewBounds;
        BrowseSurface.SetFaceReviewBoundsVisible(true);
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
            if(_sidebarMode=="Tags")InvalidateTagSidebarSelection();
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
    private long _manualReviewNextReadTick;
    private string? _manualReviewLastReadStatus;
    private bool _manualReviewAnalysisFinished;
    private bool _manualReviewGalleryPublished;

    private void BeginManualProgress(HashSet<long> images)
    {
        _manualProgressTimer?.Stop();
        ManualFaceProgressText.Text="";
        if(!ReferenceEquals(images,_manualAnalysisScope))return;
        _manualAnalysisProcessed=0;
        _manualReviewNextReadTick=0;
        _manualReviewLastReadStatus=null;
        _manualReviewAnalysisFinished=false;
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
        // Durable completion can change after the last result notification
        // or after a task is resumed. A bounded fallback enters the SAME
        // serialized refresh, never a competing reader or a scheduler job.
        var now=Environment.TickCount64;
        if(!_manualReviewAnalysisFinished&&!_manualFaceMutating&&
           _manualReviewRefreshCompletion is null&&now>=_manualReviewNextReadTick)
        {
            _manualReviewNextReadTick=now+2000;
            _=RefreshManualFaceReviewAsync();
        }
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
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            if(_peopleWorkspace)
            {
                await SwitchWorkspaceAsync(false);
                _manualReviewReturnToPeople=true;
            }
            await StopFaceMatchingFollowUpAsync();
            if(_shutdownStarted||!FaceRecognitionEnabled)return;
            await BeginManualFaceReviewAsync(images,filter,correction,allowed,minimumCompletedUtc,analysisCompletion,confirmedPersonId);
        }
        finally
        {
            _openingManualFaceReview=false;
            if(_manualFaceReviewImages is null&&!_shutdownStarted)_=ResumeFaceMatchingFollowUpAsync();
        }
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
        _manualGroups=new ManualReviewGroups();
        _manualReviewGalleryPublished=false;
        _manualReviewLastReadStatus=null;
        _manualGroupOrder.Clear();_manualPhotoOrder.Clear();_manualPhotoOrderSource=null;
        _manualAnalysisScope=minimumCompletedUtc is null?null:images;
        _manualAnalysisKey=minimumCompletedUtc is null?null:_manualRequestKeys.GetValueOrDefault(minimumCompletedUtc);
        _manualFullPhotoCache.Clear();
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
        var bookmark=minimumCompletedUtc is null?null:_manualReviewBookmarks.GetValueOrDefault(minimumCompletedUtc);
        if(bookmark is not null)
        {
            _manualReviewDone.UnionWith(bookmark.Done);
            _manualGroupOrder.AddRange(bookmark.GroupOrder);
            _manualGroups=bookmark.Groups;
            _manualPhotoSelection.UnionWith(bookmark.Photos);
            _manualPhotoSelectionModel.RestoreScopeMode(bookmark.FollowsScope);
        }
        await RefreshManualFaceReviewAsync();
        if(bookmark is not null&&ReferenceEquals(images,_manualFaceReviewImages))
        {
            _manualReviewPublishing=true;
            try
            {
                var selected=bookmark.Faces.ToHashSet();
                foreach(var row in _manualDisplayedFaces.Where(r=>selected.Contains(r.Face.Id)))
                    ManualFaceReviewList.SelectedItems.Add(row);
            }
            finally{_manualReviewPublishing=false;}
            UpdateManualFaceActionState();UpdateManualFaceSelection();
            ManualFaceReviewList.RestoreReviewOffset(bookmark.LowerOffset);
            if(bookmark.UpperAnchor is { } anchor)
            {
                BrowseScrollViewer.UpdateLayout();
                if(BrowseSurface.GetImageAnchorOffset(anchor.ImageId, anchor.RelativeY, anchor.SectionId) is double top)
                    BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
            }
        }
    }

    // True means a fresh, uncancelled read after successful completion of
    // this exact analysis request, including receipts for zero-face images.
    // A transiently empty list while analysis is running is never final.
    private bool _manualReviewRefreshPending;
    private TaskCompletionSource<bool>? _manualReviewRefreshCompletion;

    // Notifications never cancel another notification's catalog read. Only
    // changing the review scope or starting an actual mutation can cancel it.
    // The single drain owns publication AND the automatic completion decision.
    private Task<bool> RefreshManualFaceReviewAsync()
    {
        if(_manualFaceReviewImages is null||_shutdownStarted)return Task.FromResult(false);
        _manualReviewRefreshPending=true;
        if(_manualReviewRefreshCompletion is { } running)return running.Task;
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _manualReviewRefreshCompletion=completion;
        _=DrainManualFaceReviewRefreshAsync(completion);
        return completion.Task;
    }

    private async Task DrainManualFaceReviewRefreshAsync(TaskCompletionSource<bool> completion)
    {
        await Task.Yield();
        bool fresh=false;
        try
        {
            while(_manualReviewRefreshPending&&!_shutdownStarted)
            {
                _manualReviewRefreshPending=false;
                fresh=await RefreshManualFaceReviewCoreAsync();
            }
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReviewRefresh",ex);}
        finally
        {
            _manualReviewRefreshCompletion=null;
            completion.TrySetResult(fresh);
        }
    }

    private async Task<bool> RefreshManualFaceReviewCoreAsync()
    {
        var scope=_manualFaceReviewImages;
        var faceFilter=_manualReviewFaceFilter;
        var minimumCompletedUtc=_manualReviewMinimumCompletedUtc;
        var analysis=_manualReviewAnalysisCompletion;
        var requestKey=_manualAnalysisKey;
        if(scope is null||_shutdownStarted||_manualFaceMutating)return false;
        if(_manualPhotoHoldActive){_manualFaceHoldRefreshDeferred=true;return false;}
        var correction=_manualReviewCorrection;
        var confirmedPersonId=_manualConfirmedPersonId;
        var allowed=_manualReviewAllowed;
        var done=_manualReviewDone.ToHashSet();
        _manualReviewLoad?.Dispose();
        var token=(_manualReviewLoad=new CancellationTokenSource()).Token;
        try
        {
            var result=await _galleryCatalogReader.ReadAsync(t=>
            {
                // The durable state, not a paused/deferred execution Task,
                // establishes completion after restarting PCasa.
                var completion=requestKey is not null
                    ?DurablePackageJournal.OpenExisting(_database).FaceReviewCompletion(requestKey)
                    :(State:(string?)null,ExactOwnership:false,AnalysisFinished:false);
                bool allAnalyzed=minimumCompletedUtc is null||
                    (requestKey is not null?completion.AnalysisFinished:
                        analysis is {IsCompletedSuccessfully:true}&&
                        new FaceCatalogRepository(_database).AllSelectedAnalysisCompleted(scope,minimumCompletedUtc,t));
                bool legacy=requestKey is not null&&!completion.ExactOwnership;
                var operations=new FacePersonOperations(_database);
                var faces=new List<FacePersonOperations.Face>();
                long after=0;
                while(true)
                {
                    var batch=operations.SelectedFaces(scope,
                        confirmedPersonId is long person?new[]{person}:Array.Empty<long>(),
                        after,128,t,reviewOnly:confirmedPersonId is null,
                        galleryFaceFilter:confirmedPersonId is null?faceFilter:null,
                        minimumCompletedUtc:minimumCompletedUtc,requestKey:requestKey,allowLegacyRequestResults:legacy);
                    faces.AddRange(batch.Where(f=>!done.Contains(f.Id)&&(allowed is null||allowed.Contains(f.Id))&&
                        (confirmedPersonId is null||f.PersonId==confirmedPersonId&&
                         f.State is FaceAssignmentState.Confirmed or FaceAssignmentState.Corrected)));
                    if(batch.Count<128)break;
                    after=batch[^1].Id;
                }
                var names=new FacePersonFilter(_database).Names(faces.Where(f=>f.PersonId.HasValue)
                    .Select(f=>f.PersonId!.Value).Distinct().ToArray(),t);
                return (Rows:faces.Select(f=>new ManualFaceReviewRow(f,f.PersonId is long person?names.GetValueOrDefault(person,"?"):"?",faceFilter=="FacesIgnored",correction)).ToArray(),
                    AllAnalyzed:allAnalyzed,RequestState:completion.State);
            },cancellationToken:token);
            if(token.IsCancellationRequested||_manualFaceMutating||!ReferenceEquals(scope,_manualFaceReviewImages))return false;
            if(_manualPhotoHoldActive){_manualFaceHoldRefreshDeferred=true;return false;}
            if(minimumCompletedUtc!=_manualReviewMinimumCompletedUtc||requestKey!=_manualAnalysisKey)
            {
                _manualReviewRefreshPending=true;
                return false;
            }
            _manualReviewNextReadTick=Environment.TickCount64+2000;
            if(minimumCompletedUtc is not null&&result.AllAnalyzed)
            {
                _manualReviewAnalysisFinished=true;
                _manualProgressTimer?.Stop();
                _manualAnalysisProcessed=scope.Count;
                ManualProgressTick(null,EventArgs.Empty);
            }
            else if(result.RequestState is "failed" or "canceled")
                _manualProgressTimer?.Stop();
            MergeManualFaceReviewResults(result.Rows);

            bool freshFinalRead=result.AllAnalyzed&&!token.IsCancellationRequested&&!_manualFaceMutating&&
                ReferenceEquals(scope,_manualFaceReviewImages)&&_manualReviewMinimumCompletedUtc==minimumCompletedUtc&&
                _manualAnalysisKey==requestKey;
            // Keep a compact state trace even if no previews are requested.
            var status=$"Request={requestKey??"(review)"}; State={result.RequestState??"(none)"}; Scope={scope.Count}; Photos={_manualRowsByPhoto.Count}; Faces={_manualFaceRows.Length}; FinalRead={freshFinalRead}";
            if(!string.Equals(_manualReviewLastReadStatus,status,StringComparison.Ordinal))
            {
                _manualReviewLastReadStatus=status;
                PCasaDiagnostics.WriteMessage("Face.ReviewPublication",status);
            }
            // The authoritative upper-gallery rows are empty. Do not first
            // launch another gallery projection which can cancel or delay
            // closure. A queued membership change receives one fresh read.
            if(!_manualReviewRefreshPending&&CanAutoCloseManualFaceReview(scope,freshFinalRead))
            {
                if(_viewerOpen)ClosePhotoViewer();
                if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_viewerOpen)
                {
                    PCasaDiagnostics.WriteMessage("Face.ReviewClosed",$"Request={requestKey??"(review)"}; Reason=NoOpenFaces");
                    await CloseManualFaceReviewAsync();
                }
                return true;
            }
            if(_viewerOpen)PublishManualReviewBounds();
            else if(!_manualReviewGalleryPublished||
                _displayedBrowseIndex.Count!=_manualRowsByPhoto.Count||
                _displayedBrowseIndex.Any(i=>!_manualRowsByPhoto.ContainsKey(i.ImageId)))
                await PublishManualReviewGalleryAsync(scope,token);
            // Bounds, names and the lower selection have already been
            // published by PublishManualFaceRows. An unchanged heartbeat
            // must not scan the entire gallery index again.
            UpdateGalleryInformation();
            return freshFinalRead;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReview",ex);}
        return false;
    }

    private bool CanAutoCloseManualFaceReview(HashSet<long> scope,bool freshFinalRead)
        =>freshFinalRead&&!_shutdownStarted&&!_manualFaceMutating&&
          ReferenceEquals(scope,_manualFaceReviewImages)&&_manualFaceRows.Length==0;

    // The existing projection can legitimately lose a race to another
    // gallery publication. Retry the current scope, never an old snapshot.
    private async Task PublishManualReviewGalleryAsync(HashSet<long> scope,CancellationToken token=default)
    {
        for(int attempt=0;attempt<4&&ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted&&!_viewerOpen;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if(await ApplyTagFilterAsync(preserveFaceAnchor:true,cancellationToken:token))
                {
                    if(ReferenceEquals(scope,_manualFaceReviewImages))_manualReviewGalleryPublished=true;
                    return;
                }
            }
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
        // Keep only the presentation bookmark; the journal owns the request.
        if(FaceRecognitionEnabled&&!_shutdownStarted&&_manualReviewMinimumCompletedUtc is { } request)
            _manualReviewBookmarks[request]=new ManualReviewBookmark(_manualPhotoSelection.ToArray(),
                _manualPhotoSelectionModel.FollowsScope,SelectedManualFaceRows().Select(r=>r.Face.Id).ToArray(),_manualReviewDone.ToArray(),
                _manualGroupOrder.ToArray(),ManualFaceReviewList.CaptureReviewOffset(),CaptureGalleryAnchor(),_manualGroups);
        _manualAnalysisScope=null;_manualAnalysisKey=null;_manualProjectionVersion++;
        _manualReviewAnalysisFinished=false;_manualReviewLastReadStatus=null;_manualReviewGalleryPublished=false;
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
        _manualGroups=new ManualReviewGroups();
        _manualRowsByPhoto.Clear();_manualAllBounds=new Dictionary<long,FacePersonFilter.Bounds[]>();
        _manualFullPhotoCache.Clear();
        _manualDisplayedFaces.Clear();
        _manualGroupOrder.Clear();_manualPhotoOrder.Clear();_manualPhotoOrderSource=null;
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
            if(BrowseSurface.GetImageAnchorOffset(anchor.ImageId, anchor.RelativeY, anchor.SectionId) is double top)
                BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
        }
        _manualReviewOriginalSelection=null;_manualReviewOriginalAnchor=null;
        if(returnToPeople&&!_switchingWorkspaceMode&&!_shutdownStarted)await SwitchWorkspaceAsync(true);
        }
        finally
        {
            BrowseSurface.ResetFileGesture();
            _closingManualFaceReview=false;
            if(!_openingManualFaceReview&&!_shutdownStarted)_=ResumeFaceMatchingFollowUpAsync();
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
                        string stamp=source.Pixels is null?"":Convert.ToHexString(source.Pixels)+":"+source.ResetGeneration;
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
        {
            BrowseSurface.SetSelection(ManualReviewPhotoHighlights());
            RefreshReviewTagSelection();
        }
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
            captureHost:ManualFaceReviewList,inlineHost:MainLayout,photoCache:_manualFullPhotoCache,
            showBounds:ManualFaceBoundsToggle.IsChecked==true,
            gestureState:SetManualFaceHoldActive,
            drag:modifiers=>BeginManualFaceDrag(row,modifiers),
            heldClick:()=>
            {
                if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_manualFaceMutating&&
                   ManualFaceReviewList.Items.Contains(row))
                    SelectManualReviewCrop(row,ModifierKeys.None);
            });
    }

    private long? ManualFaceConfirmTarget(ManualFaceReviewRow row)
    {
        if(row.Ignored)return null;
        // A detached or newly created nameless group must never confirm
        // the rejected original suggestion, even in the flat view.
        return row.DisplayGroupPersonId;
    }

    private bool CanConfirmManualRows(ManualFaceReviewRow[] rows)
        =>rows.Length>0&&rows.All(r=>ManualFaceConfirmTarget(r).HasValue);

    private void BeginManualFaceDrag(ManualFaceReviewRow row,ModifierKeys modifiers)
    {
        if(_manualFaceReviewImages is null||_manualFaceMutating||!ManualFaceReviewList.Items.Contains(row))return;
        if(!ManualFaceReviewList.SelectedItems.Contains(row))SelectManualReviewCrop(row,modifiers);
        RunManualFaceDrag(SelectedManualFaceRows(),null);
    }

    private ManualFaceReviewRow[] ManualGroupRows(long group)
        =>_manualFaceRows.Where(r=>r.Grouped&&r.DisplayGroupId==group).ToArray();

    private void BeginManualGroupDrag(ManualFaceReviewRow row)
    {
        if(_manualFaceReviewImages is null||_manualFaceMutating||!ManualFaceReviewList.Items.Contains(row)||
           !row.HasDisplayGroup||row.DisplayGroupId is not long group)return;
        // A header represents its entire identity throughout the current
        // review, including members outside the visible photo projection.
        var rows=ManualGroupRows(group);
        ManualFaceReviewList.RestoreFaceSelection(ManualFaceReviewList.Items.Cast<ManualFaceReviewRow>()
            .Where(r=>r.DisplayGroupId==group));
        RunManualFaceDrag(rows,group);
    }

    private void RunManualFaceDrag(ManualFaceReviewRow[] rows,long? group)
    {
        if(rows.Length==0)return;
        _manualDragFaces=rows.Select(r=>r.Face.Id).ToArray();
        _manualDraggedGroup=group;
        UpdateManualFaceActionState();
        SetManualFaceHoldActive(true);
        try{DragDrop.DoDragDrop(ManualFaceReviewList,new DataObject(ManualFaceDragFormat,true),DragDropEffects.Move);}
        finally
        {
            _manualDragFaces=null;_manualDraggedGroup=null;
            StopManualFaceDragScroll();
            ManualFaceReviewList.HighlightFaceDropGroup(-1);
            SetManualFaceHoldActive(false);
            UpdateManualFaceActionState();
        }
    }

    private bool AcceptManualFaceDrag(DragEventArgs e)
        =>_manualDragFaces is { Length:>0 }&&e.Data.GetDataPresent(ManualFaceDragFormat)&&
          _manualFaceReviewImages is not null&&!_manualFaceMutating;

    private ManualFaceReviewRow[] ManualDragRows()
    {
        if(_manualDragFaces is null)return Array.Empty<ManualFaceReviewRow>();
        var ids=_manualDragFaces.ToHashSet();
        return _manualFaceRows.Where(r=>ids.Contains(r.Face.Id)).ToArray();
    }

    private bool CanDropOnFaceAction(object sender,ManualFaceReviewRow[] rows)
    {
        if(sender is not Button {IsEnabled:true,IsVisible:true}||rows.Length==0)return false;
        if(ReferenceEquals(sender,ManualFaceConfirmButton))return CanConfirmManualRows(rows);
        if(ReferenceEquals(sender,ManualFaceRejectButton))return rows.All(r=>r.CanReject);
        if(ReferenceEquals(sender,ManualFaceIgnoreButton))
            return rows.All(r=>r.Ignored)||rows.All(r=>!r.Ignored);
        return ReferenceEquals(sender,ManualFaceAssignButton)||ReferenceEquals(sender,ManualFaceDeleteButton);
    }

    private bool CanMoveManualFaceGroup(long[] ids,ManualFaceReviewRow? target,bool targetIsTile)
    {
        if(target?.Ignored==true||ids.Length==0)return false;
        var selected=ids.ToHashSet();
        var rows=_manualFaceRows.Where(r=>selected.Contains(r.Face.Id)).ToArray();
        if(rows.Length!=ids.Length||rows.Any(r=>r.Ignored))return false;
        if(_manualDraggedGroup.HasValue&&target is null)return false;
        if(target?.DisplayGroupId is long group)
            return rows.Any(r=>r.DisplayGroupId!=group)&&
                (!_manualDraggedGroup.HasValue||ManualGroupRows(group).All(r=>!r.Ignored));
        if(target is not null&&targetIsTile)
            return !ids.Contains(target.Face.Id);
        // Empty viewport area detaches individual faces only.
        return rows.Any(r=>r.DisplayGroupId.HasValue);
    }

    private DispatcherTimer? _manualFaceDragScrollTimer;
    private void StartManualFaceDragScroll()
    {
        if(_manualFaceDragScrollTimer is null)
        {
            _manualFaceDragScrollTimer=new DispatcherTimer(DispatcherPriority.Background)
                {Interval=TimeSpan.FromMilliseconds(30)};
            _manualFaceDragScrollTimer.Tick+=ManualFaceDragScrollTick;
        }
        _manualFaceDragScrollTimer.Start();
    }
    private void StopManualFaceDragScroll()=>_manualFaceDragScrollTimer?.Stop();
    private void ManualFaceDragScrollTick(object? sender,EventArgs e)
    {
        if(_manualDragFaces is not {Length:>0}||_manualFaceMutating||
           !ManualFaceReviewList.IsVisible||ManualFaceGroupToggle.IsChecked!=true||
           FolderDragCursorRelativeTo(ManualFaceReviewList) is not Point pointer)
        {StopManualFaceDragScroll();return;}
        if(!ManualFaceReviewList.ScrollFaceDrag(pointer))
        {StopManualFaceDragScroll();return;}
        ManualFaceReviewList.UpdateLayout();
        var hit=ManualFaceReviewList.FaceGroupDropAt(pointer);
        ManualFaceReviewList.HighlightFaceDropGroup(hit.Inside&&
            CanMoveManualFaceGroup(_manualDragFaces,hit.Target as ManualFaceReviewRow,hit.IsTile)?hit.GroupStart:-1);
    }

    private void ManualFaceDragOver(object sender,DragEventArgs e)
    {
        e.Handled=true;
        e.Effects=DragDropEffects.None;
        int highlight=-1;
        if(!ReferenceEquals(sender,ManualFaceReviewList))StopManualFaceDragScroll();
        if(AcceptManualFaceDrag(e))
        {
            if(ReferenceEquals(sender,ManualFaceReviewList)&&ManualFaceGroupToggle.IsChecked==true)
            {
                StartManualFaceDragScroll();
                var hit=ManualFaceReviewList.FaceGroupDropAt(e.GetPosition(ManualFaceReviewList));
                if(hit.Inside&&CanMoveManualFaceGroup(_manualDragFaces!,hit.Target as ManualFaceReviewRow,hit.IsTile))
                {
                    highlight=hit.GroupStart;
                    e.Effects=DragDropEffects.Move;
                }
            }
            else if(CanDropOnFaceAction(sender,ManualDragRows()))e.Effects=DragDropEffects.Move;
        }
        ManualFaceReviewList.HighlightFaceDropGroup(highlight);
    }

    private void ManualFaceDragLeave(object sender,DragEventArgs e)
    {
        StopManualFaceDragScroll();
        ManualFaceReviewList.HighlightFaceDropGroup(-1);
    }

    private void ManualFaceGroupDrop(object sender,DragEventArgs e)
    {
        e.Handled=true;e.Effects=DragDropEffects.None;
        StopManualFaceDragScroll();
        ManualFaceReviewList.HighlightFaceDropGroup(-1);
        if(!AcceptManualFaceDrag(e)||ManualFaceGroupToggle.IsChecked!=true)return;
        var hit=ManualFaceReviewList.FaceGroupDropAt(e.GetPosition(ManualFaceReviewList));
        var target=hit.Target as ManualFaceReviewRow;
        if(!hit.Inside||!CanMoveManualFaceGroup(_manualDragFaces!,target,hit.IsTile))return;
        if(_manualDraggedGroup is long sourceGroup&&target is not null)
        {
            if(target.DisplayGroupId is long targetGroup)
            {
                var scope=_manualFaceReviewImages;
                e.Effects=DragDropEffects.Move;
                // Modal selection must happen outside the native drag loop.
                _=Dispatcher.BeginInvoke(new Action(()=>
                {
                    if(!ReferenceEquals(scope,_manualFaceReviewImages)||_manualFaceMutating)return;
                    SetManualFaceHoldActive(true);
                    try{ChooseManualFaceGroupName(sourceGroup,targetGroup);}
                    finally{SetManualFaceHoldActive(false);}
                }),DispatcherPriority.Input);
            }
            else
            {
                // Dropping a whole group on a loose face extends that group,
                // rather than discarding its name in a new synthetic group.
                ApplyManualGrouping(_manualDragFaces!.Append(target.Face.Id),sourceGroup);
                e.Effects=DragDropEffects.Move;
            }
        }
        else if(MoveManualFaceGroup(_manualDragFaces!,target,hit.IsTile))
            e.Effects=DragDropEffects.Move;
    }

    // Only canonical named proposals count as names, not an ambiguous list
    // of underlying observations. Different named identities require choice.
    private static long? PreferredManualMergeGroup(ManualFaceReviewRow source,ManualFaceReviewRow target)
    {
        if(source.DisplayGroupPersonId.HasValue&&target.DisplayGroupPersonId.HasValue&&
           source.DisplayGroupPersonId!=target.DisplayGroupPersonId)return null;
        return source.DisplayGroupPersonId.HasValue?source.DisplayGroupId:target.DisplayGroupId;
    }

    private void ChooseManualFaceGroupName(long sourceGroup,long targetGroup)
    {
        var source=ManualGroupRows(sourceGroup).FirstOrDefault();
        var target=ManualGroupRows(targetGroup).FirstOrDefault();
        if(source is null||target is null||sourceGroup==targetGroup)return;
        var chosen=PreferredManualMergeGroup(source,target);
        if(chosen is null)
        {
            var answer=PcasaDialog.Show(_viewerFullscreenWindow??this,
                UiLanguage.Format("Welchen Namen soll die zusammengeführte Gruppe behalten?\n\nQuellgruppe: {0}\nZielgruppe: {1}",
                    source.DisplayGroupName,target.DisplayGroupName),
                UiLanguage.T("Gruppen zusammenführen"),MessageBoxButton.YesNoCancel,MessageBoxImage.Question,
                MessageBoxResult.Cancel,new Dictionary<MessageBoxResult,string>
                {
                    [MessageBoxResult.Yes]=UiLanguage.T("Quellgruppe"),
                    [MessageBoxResult.No]=UiLanguage.T("Zielgruppe")
                });
            chosen=answer switch
            {
                MessageBoxResult.Yes=>sourceGroup,
                MessageBoxResult.No=>targetGroup,
                _=>(long?)null
            };
        }
        if(chosen.HasValue)MergeManualFaceGroups(sourceGroup,targetGroup,chosen.Value);
    }

    private bool MergeManualFaceGroups(long sourceGroup,long targetGroup,long chosenGroup)
    {
        if(sourceGroup==targetGroup||(chosenGroup!=sourceGroup&&chosenGroup!=targetGroup))return false;
        var source=ManualGroupRows(sourceGroup);
        var target=ManualGroupRows(targetGroup);
        if(source.Length==0||target.Length==0||source.Concat(target).Any(r=>r.Ignored))return false;
        var preferred=PreferredManualMergeGroup(source[0],target[0]);
        if(preferred.HasValue&&preferred!=chosenGroup)return false;
        ApplyManualGrouping(source.Concat(target).Select(r=>r.Face.Id),chosenGroup);
        return true;
    }

    private bool MoveManualFaceGroup(long[] ids,ManualFaceReviewRow? target,bool targetIsTile)
    {
        if(!CanMoveManualFaceGroup(ids,target,targetIsTile))return false;
        long? group=target?.DisplayGroupId;
        if(target is not null&&group is null&&targetIsTile)
        {
            group=_manualGroups.NewUnnamedGroup();
            ids=ids.Append(target.Face.Id).ToArray();
        }
        ApplyManualGrouping(ids,group);
        return true;
    }

    private void ApplyManualGrouping(IEnumerable<long> ids,long? group)
    {
        // Undo records only the affected observations, so later arrivals
        // retain their own membership even when the gesture is undone.
        _manualGroups.Move(ids,group);
        PublishManualFaceProjection();
    }

    private void ManualFaceActionDrop(object sender,DragEventArgs e)
    {
        e.Handled=true;e.Effects=DragDropEffects.None;
        ManualFaceReviewList.HighlightFaceDropGroup(-1);
        if(!AcceptManualFaceDrag(e))return;
        var rows=ManualDragRows();
        if(!CanDropOnFaceAction(sender,rows))return;
        var scope=_manualFaceReviewImages;
        var ignore=ReferenceEquals(sender,ManualFaceIgnoreButton);
        var confirm=ReferenceEquals(sender,ManualFaceConfirmButton);
        var reject=ReferenceEquals(sender,ManualFaceRejectButton);
        var delete=ReferenceEquals(sender,ManualFaceDeleteButton);
        e.Effects=DragDropEffects.Move;
        // Leave WPF's drag loop before opening the existing name picker.
        // Capture the dropped observations, not a later selection.
        _=Dispatcher.BeginInvoke(new Action(async ()=>
        {
            if(!ReferenceEquals(scope,_manualFaceReviewImages)||_manualFaceMutating)return;
            await ApplyManualFaceDecisionAsync(rows,ignore,confirm,reject,delete);
        }),DispatcherPriority.Input);
    }

    private void ManualFaceGroupingKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Z&&Keyboard.Modifiers==ModifierKeys.Control&&!_manualFaceMutating&&UndoManualFaceGrouping())e.Handled=true;
    }

    private bool UndoManualFaceGrouping()
    {
        if(!_manualGroups.Undo())return false;
        PublishManualFaceProjection();
        return true;
    }

    private void SetManualFaceHoldActive(bool active)
    {
        _manualPhotoHoldActive=active;
        if(active)return;
        var deferred=_manualFaceHoldRefreshDeferred;
        _manualFaceHoldRefreshDeferred=false;
        if(deferred&&_manualFaceReviewImages is not null&&!_shutdownStarted)
            _=Dispatcher.BeginInvoke(new Action(()=>_=RefreshManualFaceReviewAsync()),DispatcherPriority.Background);
    }

    private void SelectManualReviewCrop(ManualFaceReviewRow row,ModifierKeys modifiers)
        =>ManualFaceReviewList.SelectFaceItem(row,modifiers);

    private async void ManualFaceConfirm_Click(object sender,RoutedEventArgs e)
    {
        var rows=DecisionRows(sender);
        if(rows.Length>0&&CanConfirmManualRows(rows))await ApplyManualFaceDecisionAsync(rows,false,true);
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
        if(ManualFaceBoundsToggle.IsChecked!=true||_viewerSequence is null||_viewerCurrentIndex<0||_viewerCurrentIndex>=_viewerSequence.Count)return false;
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
        var confirmTargets=confirm?rows.ToDictionary(r=>r.Face.Id,r=>ManualFaceConfirmTarget(r)):null;
        if(confirmTargets is not null&&confirmTargets.Values.Any(id=>!id.HasValue))return;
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
                var proposal=rows.Select(r=>r.DisplayGroupName)
                    .Where(candidateName=>candidateName!="?").Distinct().ToArray();
                var picker=new FaceGroupNameWindow(_database,proposal.Length==1&&proposal[0]!="?"?proposal[0]:null,
                    allowIgnoreOthers:false){Owner=_viewerFullscreenWindow??this};
                if(picker.ShowDialog()!=true)return;
                name=picker.TagName;given=picker.GivenName;family=picker.FamilyName;
            }
            await FaceDecisionCommitter.CommitForReviewAsync(_scheduler,_database,(ops,t)=>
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
                else if(confirm)ops.ConfirmAs(selected,confirmTargets!.ToDictionary(p=>p.Key,p=>p.Value!.Value),t);
                else if(reject)ops.Reject(selected,t);
                else ops.AssignNamed(selected,name!,given,family,false,t);
            },FaceRecognitionEnabled?FinishExplicitFaceWork:null);
            committed=true;
            if(ReferenceEquals(scope,_manualFaceReviewImages))
            {
                // Invalidate any snapshot started before the decision committed.
                _manualReviewLoad?.Cancel();
                var decided=rows.Select(r=>r.Face.Id).ToHashSet();
                _manualGroups.ClearUndo();
                var before=ManualFaceReviewList.Items.Cast<ManualFaceReviewRow>().ToArray();
                int last=Array.FindLastIndex(before,r=>decided.Contains(r.Face.Id));
                int first=Array.FindIndex(before,r=>decided.Contains(r.Face.Id));
                _manualAdvanceSelection=true;
                _manualNextFace=before.Skip(last+1).FirstOrDefault(r=>!decided.Contains(r.Face.Id))?.Face.Id
                    ??before.Take(Math.Max(0,first)).LastOrDefault(r=>!decided.Contains(r.Face.Id))?.Face.Id
                    ??before.FirstOrDefault(r=>!decided.Contains(r.Face.Id))?.Face.Id;
                _manualReviewDone.UnionWith(decided);
                PublishManualFaceRows(_manualFaceRows.Where(r=>!_manualReviewDone.Contains(r.Face.Id)).ToArray());
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualDecision",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally
        {
            _manualFaceMutating=false;
            ManualFaceReviewList.IsEnabled=ManualFaceGroupToggle.IsEnabled=true;
            if(committed&&ReferenceEquals(scope,_manualFaceReviewImages)&&!_viewerOpen)ManualFaceReviewList.Focus();
            UpdateManualFaceActionState();
            try
            {
                if(ReferenceEquals(scope,_manualFaceReviewImages)&&!_shutdownStarted)
                {
                    // Re-read after the commit before closing: new analysis
                    // results may have arrived while this decision was queued.
                    await RefreshManualFaceReviewAsync();
                }
                else if(committed&&!_shutdownStarted)await ApplyTagFilterAsync(preserveFaceAnchor:true);
                if(committed&&_sidebarMode=="Tags"&&!_viewerOpen)await RefreshTagSidebarAsync();
            }
            finally{if(committed)SchedulePersonGroupFollowUp();}
        }
    }
}
