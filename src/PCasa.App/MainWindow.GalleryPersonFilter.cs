using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly HashSet<long> _personFilterIds = new();

    private async Task OpenGalleryPersonFilterAsync()
    {
        if(_shutdownStarted)return;
        var dialog=new GalleryPersonFilterWindow(_database,_personFilterIds,
            _appearance.PersonIndexByFamilyName,groupWrite:RunPersonGroupMutationAsync,namedOnly:true){Owner=this};
        bool accepted=dialog.ShowDialog()==true;
        foreach(var (source,target) in dialog.MergedGroups)
            if(_personFilterIds.Remove(source))_personFilterIds.Add(target);
        if(accepted)
        {
            _appearance.PersonIndexByFamilyName=dialog.ByFamilyName;
            _personFilterIds.Clear();_personFilterIds.UnionWith(dialog.Selection);
            if(_peopleWorkspace&&_peopleRegister is not null)
                await _peopleRegister.ReplaceSelectionAsync(_personFilterIds);
            await ChangeGalleryAttributeFilterAsync(_personFilterIds.Count==0?"None":"People",false,force:true);
        }
        else if(dialog.GroupsChanged&&!_shutdownStarted)await ApplyTagFilterAsync();
        if(dialog.GroupsChanged&&_sidebarMode=="Tags")await RefreshTagSidebarAsync();
    }

    private Task RunPersonGroupMutationAsync(Action<FacePersonOperations,CancellationToken> mutation)
        =>RunPersonGroupMutationAsync(mutation,false);

    private async Task RunPersonGroupMutationAsync(Action<FacePersonOperations,CancellationToken> mutation,bool deferFollowUp)
    {
        await FaceDecisionCommitter.CommitAsync(_scheduler,_database,mutation,FaceRecognitionEnabled?FinishExplicitFaceWork:null);
        if(!deferFollowUp)SchedulePersonGroupFollowUp();
    }

    private void SchedulePersonGroupFollowUp()
    {
        if(!_shutdownStarted)
        {
            _=Dispatcher.BeginInvoke(new Action(()=>{if(!_shutdownStarted)StartPendingTagDrain();}),System.Windows.Threading.DispatcherPriority.Background);
        }
    }
}

// One bounded page of people/crops at a time. Letter and page switches
// never change the draft selection. Only OK applies it to the gallery.
internal sealed class GalleryPersonFilterWindow : Window
{
    private readonly PersonRegisterPanel _panel;
    public bool ByFamilyName=>_panel.ByFamilyName;
    public bool GroupsChanged=>_panel.GroupsChanged;
    public IReadOnlyList<(long Source,long Target)> MergedGroups=>_panel.MergedGroups;
    public IReadOnlyCollection<long> Selection=>_panel.Selection;
    public GalleryPersonFilterWindow(LocalDatabase database,IEnumerable<long> selected,bool byFamily,
        bool singleSelection=false,Func<Action<FacePersonOperations,CancellationToken>,Task>? groupWrite=null,
        bool registryOnly=false,int initialRegistryTab=0,string? initialLetter=null,bool namedOnly=false)
    {
        Title=UiLanguage.T("Personen");Width=690;Height=740;MinWidth=520;MinHeight=450;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        _panel=new PersonRegisterPanel(database,selected,byFamily,this,singleSelection,groupWrite,registryOnly,initialRegistryTab,initialLetter);
        _panel.NamedOnly=namedOnly;
        _panel.AcceptRequested+=()=>DialogResult=true;
        _panel.CancelRequested+=()=>DialogResult=false;
        Content=_panel;
        Closing+=(_,e)=>{if(_panel.Busy)e.Cancel=true;};
        Closed+=(_,_)=>_panel.ClosePanel();
    }
}

internal sealed class PersonRegisterPanel : UserControl
{
    private readonly Window _owner;
    private readonly bool _embedded;
    public bool Busy=>_groupBusy;
    public event Action? AcceptRequested,CancelRequested,IgnoredFacesRequested,SelectionChanged,RegisterChanged;
    public event Action<long>? PersonDetailsRequested,ReviewRequested,PersonRenameRequested,ConfirmedReviewRequested;
    public event Func<FacePersonFilter.Tile,bool,Task>? NameReviewRequested;
    public event Func<FacePersonFilter.Tile,Task>? ConfirmReviewRequested;
    private int _openTileMenus;
    private bool _refreshAfterMenu;
    private double _visibleTileOffset;
    private bool _hiddenNeedsRefresh;
    private bool _restoringVisibility;
    private readonly HashSet<long> _reviewSelection=new();
    private readonly HashSet<long> _registerSelection=new();
    private long? _registerAnchor;
    private bool _emptyReview;
    public bool NamedOnly {get;set;}
    public bool FaceFunctionsEnabled {get;set;}=true;
    public async Task SetFaceFunctionsEnabledAsync(bool enabled)
    {
        FaceFunctionsEnabled=enabled;
        if(!enabled){_cropLoad?.Cancel();_cropCache.Clear();}
        if(!enabled&&(_ignoredPeopleOnly||PendingOnly||_letter=="?"))
        {
            _ignoredPeopleOnly=false;PendingOnly=false;_letter=null;
            ClearTransient();SelectionChanged?.Invoke();
        }
        await RefreshAsync();
    }
    public long? ReviewPersonId=>_reviewSelection.Count==0?null:_reviewSelection.First();
    public IReadOnlyCollection<long> ReviewSelection=>_reviewSelection;
    public bool ReviewActive=>_embedded&&_reviewSelection.Count>0;
    public bool EmptyReview=>_embedded&&_emptyReview&&_reviewSelection.Count==0;
    public const string PersonDragFormat="PCasa.PersonId";
    private bool _syncingTiles;
    private readonly LocalDatabase _database;
    private readonly HashSet<long> _selection;
    private readonly bool _singleSelection;
    private readonly bool _registryOnly;
    public bool PendingOnly {get;private set;}
    public int RegistryTab=>_ignoredPeopleOnly?2:PendingOnly?1:0;
    public string? ActiveLetter=>_letter;
    public bool OpenIgnored {get;private set;}
    private bool _ignoredPeopleOnly;
    private readonly Func<Action<FacePersonOperations,CancellationToken>,Task>? _groupWrite;
    private bool _groupBusy;
    private readonly List<(long Source,long Target)> _mergedGroups=new();
    public IReadOnlyList<(long Source,long Target)> MergedGroups=>_mergedGroups;
    public bool GroupsChanged { get; private set; }
    private readonly UniformGrid _alphabet = new() { Columns = 9 };
    private readonly UniformGrid _tiles = new() { Columns = 1 };
    private bool _portraitLayout;
    // The full scroll extent is cheap catalog metadata. The child grid only
    // contains the current viewport plus a small overscan, not every person.
    private readonly Canvas _tileExtent=new(){Height=0,ClipToBounds=true,VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=HorizontalAlignment.Stretch};
    private FacePersonFilter.Tile[] _tileRows=Array.Empty<FacePersonFilter.Tile>();
    private int _realizedFirst=-1,_realizedLast=-1,_realizedColumns;
    private bool _realizingTiles;
    private readonly record struct PreviewKey(long ImageId,long FaceId,double X,double Y,double W,double H,string? Revision)
    {
        public static PreviewKey Of(FacePersonFilter.Tile t)=>new(t.ImageId,t.FaceId,t.X,t.Y,t.Width,t.Height,t.PreviewRevision);
    }
    private readonly Dictionary<PreviewKey,BitmapSource> _cropCache=new();
    private readonly System.Windows.Threading.DispatcherTimer _previewRetry=new(){Interval=TimeSpan.FromSeconds(8)};
    private double TileHeight=>_portraitLayout?140:23;
    private double TileViewportWidth
    {
        get
        {
            double width=double.IsFinite(_scroll.ViewportWidth)&&_scroll.ViewportWidth>0
                ?_scroll.ViewportWidth:Math.Max(1,_scroll.ActualWidth);
            // Measure against the actual content presenter and scrollbar
            // boundary, not the enclosing control or a guessed fixed margin.
            if(_scroll.Template?.FindName("PART_ScrollContentPresenter",_scroll) is FrameworkElement presenter&&presenter.ActualWidth>0)
                width=Math.Min(width,presenter.ActualWidth);
            if(_scroll.Template?.FindName("PART_VerticalScrollBar",_scroll) is ScrollBar bar&&bar.IsVisible&&bar.ActualWidth>0)
            {
                double left=bar.TranslatePoint(new Point(0,0),_scroll).X;
                if(left>0)width=Math.Min(width,left);
            }
            return Math.Max(1,width);
        }
    }
    private int TileColumns=>_portraitLayout?Math.Max(1,(int)(TileViewportWidth/124)):1;

    private void UpdateTileExtent()
    {
        int columns=TileColumns;
        _tileExtent.Height=Math.Ceiling((double)_tileRows.Length/columns)*TileHeight;
        _tileExtent.Width=_tiles.Width=TileViewportWidth;
    }

    private void RealizeTiles(double? requestedOffset=null,bool force=false)
    {
        if(_closed||!IsVisible||_realizingTiles||_openTileMenus>0||(_restoringTiles&&!force))return;
        _realizingTiles=true;
        try
        {
            int columns=TileColumns;
            UpdateTileExtent();
            double rowHeight=TileHeight;
            double offset=Math.Clamp(requestedOffset??_scroll.VerticalOffset,0,Math.Max(0,_tileExtent.Height-_scroll.ViewportHeight));
            int first=Math.Max(0,((int)(offset/rowHeight)-2)*columns);
            int last=Math.Min(_tileRows.Length,
                ((int)Math.Ceiling((offset+Math.Max(rowHeight,_scroll.ViewportHeight))/rowHeight)+2)*columns);
            if(!force&&first==_realizedFirst&&last==_realizedLast&&columns==_realizedColumns)return;
            _cropLoad?.Cancel();
            _realizedFirst=first;_realizedLast=last;_realizedColumns=columns;
            _tiles.Children.Clear();_portraits.Clear();
            _tiles.Columns=columns;_tiles.Rows=Math.Max(1,(int)Math.Ceiling((double)(last-first)/columns));
            _tiles.Height=last>first?_tiles.Rows*rowHeight:0;
            Canvas.SetTop(_tiles,first/columns*rowHeight);
            bool review=_portraitLayout&&_embedded&&!_ignoredPeopleOnly;
            for(int i=first;i<last;i++)CreateTile(_tileRows[i],_portraitLayout,review);
        }
        finally{_realizingTiles=false;}
        if(!_restoringTiles)_=LoadVisibleCropsAsync();
    }
    private readonly Button _previous = new() { Content = "‹", Width = 35 };
    private readonly Button _next = new() { Content = "›", Width = 35 };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _first = new() { Content = "«", Width = 35 };
    private readonly Button _last = new() { Content = "»", Width = 35 };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
    private readonly Dictionary<long,(FacePersonFilter.Tile Person,Image Image,TextBlock Placeholder)> _portraits=new();
    private CancellationTokenSource? _cropLoad;
    private bool _restoringTiles;
    private string? _renderedLetter;
    private bool _renderedByFamily;
    private bool _renderedIgnored;
    private bool _renderedPending;
    private string _reviewSort="Count";
    private bool _reviewDescending=true;
    private string _renderedReviewSort="";
    private bool _renderedReviewDescending;
    private readonly StackPanel _reviewSortBar=new(){Orientation=Orientation.Horizontal,Visibility=Visibility.Collapsed};
    private readonly ComboBox _reviewSortChoice=new(){FontSize=11,MinWidth=105};
    private readonly Button _reviewDirection=new(){FontSize=11,Width=28};
    public event Action<string,bool>? ReviewSortChanged;
    public void SetReviewSort(string sort,bool descending)
    {
        _reviewSort=sort=="Recent"?"Recent":"Count";_reviewDescending=descending;
        _reviewSortChoice.SelectedIndex=_reviewSort=="Recent"?1:0;
        _reviewDirection.Content=descending?"↓":"↑";
    }
    private void SyncReviewSortBar()=>_reviewSortBar.Visibility=_embedded&&_letter=="?"&&!_ignoredPeopleOnly?Visibility.Visible:Visibility.Collapsed;
    internal (long? Person,double Relative,double Offset) CaptureReviewViewport()
    {
        var offset=_scroll.VerticalOffset;
        int index=Math.Max(0,(int)(offset/TileHeight)*Math.Max(1,TileColumns));
        return (index<_tileRows.Length?_tileRows[index].PersonId:null,offset%TileHeight,offset);
    }
    private (long? Person,double Relative,double Offset)? _viewerViewport;
    internal void SuspendForViewer(){_viewerViewport=CaptureReviewViewport();_restoringVisibility=true;_cropLoad?.Cancel();}
    internal void RestoreFromViewer()
    {
        if(_viewerViewport is not { } view)return;
        _viewerViewport=null;
        _restoringVisibility=true;
        _=Dispatcher.BeginInvoke(new Action(()=>
        {
            if(_closed||!IsVisible){_restoringVisibility=false;return;}
            _scroll.UpdateLayout();UpdateTileExtent();
            int index=Array.FindIndex(_tileRows,r=>r.PersonId==view.Person);
            double offset=index>=0?index/TileColumns*TileHeight+view.Relative:view.Offset;
            _visibleTileOffset=Math.Clamp(offset,0,Math.Max(0,_tileExtent.Height-_scroll.ViewportHeight));
            _scroll.ScrollToVerticalOffset(_visibleTileOffset);
            RealizeTiles(_visibleTileOffset,force:true);
            _restoringVisibility=false;SyncNav();_=LoadVisibleCropsAsync();
        }),System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private readonly Dictionary<string,int> _letters = new(StringComparer.Ordinal);
    private CancellationTokenSource? _load;
    private string? _letter;
    private bool _closed;
    private int _registerRefreshQueued;
    public bool ByFamilyName { get; private set; }
    public IReadOnlyCollection<long> Selection => ReviewActive?_reviewSelection:
        _embedded&&(_registerSelection.Count>0||_emptyReview)?_registerSelection:_selection;
    public IReadOnlyCollection<long> NamedSelection=>_selection;

    private void ClearTransient()
    {
        _reviewSelection.Clear();_registerSelection.Clear();_registerAnchor=null;_emptyReview=false;
    }
    public async Task RemoveSelectedAsync(long id)
    {
        ClearTransient();_selection.Remove(id);SyncCount();
        await LoadPageAsync();SelectionChanged?.Invoke();
    }
    public async Task ClearSelectionAsync()
    {
        ClearTransient();_selection.Clear();SyncCount();
        await LoadPageAsync();SelectionChanged?.Invoke();
    }
    public Task AddNamedSelectionAsync(long id)=>AddNamedSelectionsAsync(new[]{id});
    public async Task AddNamedSelectionsAsync(IEnumerable<long> ids)
    {
        var added=ids.ToArray();ClearTransient();_selection.UnionWith(added);SyncCount();
        await LoadPageAsync();SelectionChanged?.Invoke();
    }
    public async Task<bool> FinishReviewAsync(IReadOnlyCollection<long> sources)
    {
        var counts=await Task.Run(()=>new FacePersonFilter(_database).ReviewCounts(sources));
        var remaining=sources.Where(counts.ContainsKey).ToArray();
        if(!_reviewSelection.SetEquals(sources))return false; // newer user selection wins
        var selectedAnchor=_registerAnchor;
        ClearTransient();_reviewSelection.UnionWith(remaining);
        if(selectedAnchor is long anchor&&_reviewSelection.Contains(anchor))_registerAnchor=anchor;
        _emptyReview=remaining.Length==0;
        _letter="?";
        // Publish the confirmed state before starting expensive portrait refresh.
        _load?.Cancel();
        if(_renderedLetter=="?")
        {
            var completed=sources.Except(remaining).ToHashSet();
            _tileRows=_tileRows.Where(row=>!completed.Contains(row.PersonId))
                .Select(row=>counts.TryGetValue(row.PersonId,out var count)?row with {ImageCount=count}:row).ToArray();
            _letters["?"]=_tileRows.Length;
            UpdateTileExtent();
            if(IsVisible)RealizeTiles(force:true);else _hiddenNeedsRefresh=true;
        }
        SyncCount();
        if(IsVisible)_=ReloadLettersAsync(preservePage:true);else _hiddenNeedsRefresh=true;
        return true;
    }

    private void ExplorerSelect(long id,bool review,ModifierKeys modifiers)
    {
        var target=review?_reviewSelection:_registerSelection;
        var other=review?_registerSelection:_reviewSelection;
        other.Clear();_emptyReview=review;
        var ctrl=modifiers.HasFlag(ModifierKeys.Control);
        if(modifiers.HasFlag(ModifierKeys.Shift))
        {
            var order=_tileRows.Select(t=>t.PersonId).ToArray();
            int end=Array.IndexOf(order,id),begin=_registerAnchor is long anchor?Array.IndexOf(order,anchor):-1;
            if(begin<0)begin=end;
            if(!ctrl)target.Clear();
            if(end>=0)for(int i=Math.Min(begin,end);i<=Math.Max(begin,end);i++)target.Add(order[i]);
        }
        else if(ctrl)
        {
            if(!target.Add(id))target.Remove(id);
            _registerAnchor??=id;
        }
        else{target.Clear();target.Add(id);_registerAnchor=id;}
    }

    public PersonRegisterPanel(LocalDatabase database,IEnumerable<long> selected,bool byFamily,Window owner,
        bool singleSelection=false,Func<Action<FacePersonOperations,CancellationToken>,Task>? groupWrite=null,
        bool registryOnly=false,int initialRegistryTab=0,string? initialLetter=null,bool embedded=false)
    {
        _owner=owner;_embedded=embedded;
        NamedOnly=embedded;
        _tiles.Columns=1;_tiles.Rows=1;_tiles.VerticalAlignment=VerticalAlignment.Top;
        _tileExtent.Children.Add(_tiles);
        if(embedded)_alphabet.Columns=7;
        _database=database;
        _registryOnly=registryOnly;
        _letter=NamedOnly&&initialLetter=="?"?null:initialLetter;
        PendingOnly=registryOnly&&initialRegistryTab==1;
        _ignoredPeopleOnly=registryOnly&&initialRegistryTab==2;
        _singleSelection=singleSelection;
        _groupWrite=groupWrite;
        _selection=selected.ToHashSet();
        ByFamilyName=byFamily;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel { Margin=new Thickness(embedded?5:10) };
        Content=root;
        var header=new StackPanel();
        DockPanel.SetDock(header,Dock.Top);
        root.Children.Add(header);
        var order=new StackPanel { Orientation=Orientation.Horizontal, Margin=new Thickness(0,0,0,6) };
        var first=new RadioButton { Content=UiLanguage.T("Vorname"),GroupName="FaceNameOrder",IsChecked=!byFamily,Margin=new Thickness(0,0,1,0) };
        first.SetResourceReference(StyleProperty,"PcasaNameOrderStyle");
        var last=new RadioButton { Content=UiLanguage.T("Nachname"),GroupName="FaceNameOrder",IsChecked=byFamily };
        last.SetResourceReference(StyleProperty,"PcasaNameOrderStyle");
        order.Children.Add(first);order.Children.Add(last);
        if(registryOnly)
        {
            var recovery=new ContextMenu();
            var ignored=new MenuItem{Header=UiLanguage.T("Ignoriert")};
            ignored.Click+=async (_,_)=>{
                _ignoredPeopleOnly=!_ignoredPeopleOnly;PendingOnly=false;
                ClearTransient();_selection.Clear();_letter=null;
                ignored.Header=UiLanguage.T(_ignoredPeopleOnly?"Personen":"Ignoriert");
                SyncCount();SelectionChanged?.Invoke();await ReloadLettersAsync();
            };
            var ignoredFaces=new MenuItem{Header=UiLanguage.T("Ignorierte Gesichter wiederherstellen")};
            ignoredFaces.Click+=(_,_)=>IgnoredFacesRequested?.Invoke();
            recovery.Items.Add(ignored);
            if(!embedded)recovery.Items.Add(ignoredFaces);
            ContextMenu=recovery;
            recovery.Opened+=(_,_)=>{if(!FaceFunctionsEnabled)recovery.IsOpen=false;};
        }
        header.Children.Add(order);
        header.Children.Add(_alphabet);
        if(embedded)
        {
            _reviewSortChoice.Items.Add(UiLanguage.T("Gruppengröße"));
            _reviewSortChoice.Items.Add(UiLanguage.T("Zuletzt hinzugefügt"));
            SetReviewSort(_reviewSort,_reviewDescending);
            _reviewSortBar.Children.Add(_reviewSortChoice);_reviewSortBar.Children.Add(_reviewDirection);
            header.Children.Add(_reviewSortBar);
            _reviewSortChoice.SelectionChanged+=async (_,_)=>{
                var next=_reviewSortChoice.SelectedIndex==1?"Recent":"Count";
                if(next==_reviewSort)return;_reviewSort=next;ReviewSortChanged?.Invoke(_reviewSort,_reviewDescending);
                await LoadPageAsync();
            };
            _reviewDirection.Click+=async (_,_)=>{
                _reviewDescending=!_reviewDescending;_reviewDirection.Content=_reviewDescending?"↓":"↑";
                ReviewSortChanged?.Invoke(_reviewSort,_reviewDescending);await LoadPageAsync();
            };
        }
        first.Checked+=async (_,_)=>{ByFamilyName=false;await ReloadLettersAsync();};
        last.Checked+=async (_,_)=>{ByFamilyName=true;await ReloadLettersAsync();};

        var footer=new DockPanel { Margin=new Thickness(0,8,0,0) };
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var actions=new StackPanel { Orientation=Orientation.Horizontal };
        DockPanel.SetDock(actions,Dock.Right);
        footer.Children.Add(actions);
        var clear=new Button { Content=UiLanguage.T("Auswahl löschen"),Margin=new Thickness(0,0,6,0) };
        clear.Click+=async (_,_)=>await ClearSelectionAsync();
        var cancel=new Button { Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0) };
        var ok=new Button { Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65 };
        ok.Click+=(_,_)=>{if(!_ignoredPeopleOnly)AcceptRequested?.Invoke();};
        cancel.Click+=(_,_)=>CancelRequested?.Invoke();
        if(!embedded){actions.Children.Add(clear);actions.Children.Add(cancel);actions.Children.Add(ok);}
        else DockPanel.SetDock(actions,Dock.Bottom);
        var nav=new StackPanel { Orientation=Orientation.Horizontal };
        nav.Children.Add(_first);nav.Children.Add(_previous);nav.Children.Add(_next);nav.Children.Add(_last);nav.Children.Add(_count);
        footer.Children.Add(nav);
        _count.Margin=new Thickness(8,0,0,0);
        _first.Click+=(_,_)=>_scroll.ScrollToTop();
        _previous.Click+=(_,_)=>_scroll.PageUp();
        _next.Click+=(_,_)=>_scroll.PageDown();
        _last.Click+=(_,_)=>_scroll.ScrollToEnd();
        _scroll.VerticalContentAlignment=VerticalAlignment.Top;
        _scroll.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        var scrollContent=new Grid{VerticalAlignment=VerticalAlignment.Stretch,HorizontalAlignment=HorizontalAlignment.Stretch};
        scrollContent.Children.Add(_tileExtent);
        _scroll.Content=scrollContent;
        _scroll.SizeChanged+=(_,_)=>{
            scrollContent.MinHeight=double.IsFinite(_scroll.ViewportHeight)?Math.Max(0,_scroll.ViewportHeight):0;
            if(IsVisible&&!_restoringVisibility)RealizeTiles();
        };
        _scroll.ScrollChanged+=(_,_)=>scrollContent.MinHeight=double.IsFinite(_scroll.ViewportHeight)?Math.Max(0,_scroll.ViewportHeight):0;
        _scroll.ScrollChanged+=(_,_)=>{
            if(!IsVisible||_restoringVisibility)return;
            _visibleTileOffset=_scroll.VerticalOffset;
            SyncNav();RealizeTiles();
        };
        // The viewer temporarily hides the left gallery panel. WPF may
        // measure a zero viewport and reset its ScrollViewer offset then.
        // Never treat that layout transition as a user navigation.
        IsVisibleChanged+=(_,_)=>{
            if(!IsVisible){_cropLoad?.Cancel();_restoringVisibility=true;return;}
            _restoringVisibility=true;
            _=Dispatcher.BeginInvoke(new Action(async ()=>{
                try
                {
                    if(_closed||!IsVisible)return;
                    _scroll.UpdateLayout();_scroll.ScrollToVerticalOffset(_visibleTileOffset);
                    RealizeTiles(_visibleTileOffset,force:true);
                    if(_hiddenNeedsRefresh)
                    {
                        _hiddenNeedsRefresh=false;await ReloadLettersAsync(preservePage:true);
                    }
                }
                finally{_restoringVisibility=false;SyncNav();_=LoadVisibleCropsAsync();}
            }),System.Windows.Threading.DispatcherPriority.Loaded);
        };
        root.Children.Add(_scroll);
        DrawAlphabet();
        SyncCount();SyncNav();
        // A modal filter and the embedded register share the same initial read.
        // Loaded may occur before the parent is visible. The host also calls
        // RefreshAsync explicitly when it reveals the register.
        Loaded+=async (_,_)=>{if(!_embedded)await ReloadLettersAsync(preservePage:true);};
        _database.FaceMembershipCommitted+=OnRegisterMembershipChanged;
        if(embedded)
        {
            _previewRetry.Tick+=(_,_)=>{
                if(IsVisible&&_portraitLayout&&_portraits.Values.Any(p=>p.Person.ImageId!=0&&p.Image.Source is null))
                    _=LoadVisibleCropsAsync();
            };
            _previewRetry.Start();
        }
    }
    public void ClosePanel()
    {
        _closed=true;_previewRetry.Stop();_database.FaceMembershipCommitted-=OnRegisterMembershipChanged;
        _load?.Cancel();_load?.Dispose();_load=null;
        _cropLoad?.Cancel();_cropLoad?.Dispose();_cropLoad=null;
    }
    public Task RefreshAsync()=>ReloadLettersAsync(preservePage:true);
    public async Task ReplaceSelectionAsync(IEnumerable<long> ids)
    {
        var selection=ids.ToArray();
        ClearTransient();_selection.Clear();_selection.UnionWith(selection);SyncCount();
        await ReloadLettersAsync(preservePage:true);
    }

    public async Task SelectRegisteredPersonAsync(long id)
    {
        var sort=ByFamilyName;
        var letter=await Task.Run(()=>new FacePersonFilter(_database).LetterForPerson(id,sort));
        if(letter is null||_closed)return;
        ClearTransient();_registerSelection.Add(id);_registerAnchor=id;
        _ignoredPeopleOnly=false;PendingOnly=false;
        if(_letter!="*")_letter=letter;
        DrawAlphabet();await ReloadLettersAsync(preservePage:true);
        SelectionChanged?.Invoke();
    }

    private void OnRegisterMembershipChanged(IReadOnlyCollection<long> people)
    {
        if(Dispatcher.HasShutdownStarted||Interlocked.Exchange(ref _registerRefreshQueued,1)!=0)return;
        _=Dispatcher.BeginInvoke(new Action(async ()=>
        {
            try
            {
                await Task.Delay(750);
                if(!_closed&&!_groupBusy)
                {
                    if(IsVisible)await ReloadLettersAsync(preservePage:true);
                    else _hiddenNeedsRefresh=true;
                }
            }
            finally{Interlocked.Exchange(ref _registerRefreshQueued,0);}
        }),System.Windows.Threading.DispatcherPriority.Background);
    }

    private CancellationToken NewLoad()
    {
        _load?.Cancel();_load?.Dispose();
        _load=new CancellationTokenSource();
        return _load.Token;
    }

    private async Task ReloadLettersAsync(bool preservePage=false)
    {
        if(_closed)return;
        if(_openTileMenus>0){_refreshAfterMenu=true;return;}
        var token=NewLoad();var sort=ByFamilyName;
        try
        {
            var letters=await Task.Run(()=>new FacePersonFilter(_database).Letters(sort,token,includeRegisteredWithoutFaces:true,registryOnly:_registryOnly,pendingOnly:PendingOnly,ignoredPeopleOnly:_ignoredPeopleOnly,reviewQueue:_embedded&&!NamedOnly),token);
            if(token.IsCancellationRequested||_closed)return;
            var previousLetter=_letter;
            var nextLetters=letters.Where(pair=>!NamedOnly||pair.Key!="?").ToDictionary(pair=>pair.Key,pair=>pair.Value);
            var allCount=nextLetters.Where(pair=>pair.Key!="?").Sum(pair=>pair.Value);
            if(allCount>0)nextLetters["*"]=allCount;
            bool alphabetChanged=!_letters.Keys.ToHashSet().SetEquals(nextLetters.Keys);
            _letters.Clear();
            foreach(var pair in nextLetters)_letters.Add(pair.Key,pair.Value);
            if(_letter is null||(NamedOnly&&_letter=="?")||(!preservePage&&!_letters.ContainsKey(_letter)))
            {
                _letter="ABCDEFGHIJKLMNOPQRSTUVWXYZ?#".Select(c=>c.ToString()).FirstOrDefault(_letters.ContainsKey);
                
            }
            if(alphabetChanged||previousLetter!=_letter||_alphabet.Children.Count==0)DrawAlphabet();
            SyncCount();
            await LoadPageAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterLetters",ex);}
    }

    private void DrawAlphabet()
    {
        SyncReviewSortBar();
        _alphabet.Children.Clear();
        var alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ"+(NamedOnly?"":"?")+(_letters.ContainsKey("#")?"#":"");
        foreach(var letter in new[]{"*"}.Concat(alphabet.Select(c=>c.ToString())))
        {
            var button=new Button
            {
                Content=letter=="*"?UiLanguage.T("Alle"):letter,Margin=new Thickness(1),Height=25,
                IsEnabled=_letters.ContainsKey(letter),
                FontWeight=letter==_letter?FontWeights.Bold:FontWeights.Normal
            };
            button.Click+=async (_,_)=>{
                if(_embedded&&_letter!=letter){ClearTransient();_emptyReview=letter=="?";SyncCount();SelectionChanged?.Invoke();}
                _letter=letter;DrawAlphabet();await LoadPageAsync();
            };
            _alphabet.Children.Add(button);
        }
    }

    private void SyncCount()=>_count.Text=(_letter is null?0:_letters.GetValueOrDefault(_letter)).ToString("N0");

    private void SyncNav()
    {
        SyncCount();
        _first.IsEnabled=_previous.IsEnabled=_scroll.VerticalOffset>0.5;
        _last.IsEnabled=_next.IsEnabled=_scroll.VerticalOffset+0.5<_scroll.ScrollableHeight;
    }

    // Only decode portraits within the viewport and one adjacent row.
    // Releasing off-screen bitmap references bounds image memory.
    private static bool RevisionMatches(FacePersonFilter.Tile person,FacePreviewReader.Source source)
        =>person.PreviewRevision is null||source.Pixels is { } pixels&&
            string.Equals(person.PreviewRevision,Convert.ToHexString(pixels),StringComparison.OrdinalIgnoreCase);

    private void PublishCrop(FacePersonFilter.Tile person,BitmapSource bitmap)
    {
        if(_closed||!FaceFunctionsEnabled)return;
        if(_cropCache.Count>=256)_cropCache.Remove(_cropCache.Keys.First());
        var key=PreviewKey.Of(person);_cropCache[key]=bitmap;
        if(_portraits.TryGetValue(person.PersonId,out var item)&&PreviewKey.Of(item.Person)==key)
        {item.Image.Source=bitmap;item.Placeholder.Visibility=Visibility.Collapsed;}
    }

    internal async void FacePreviewReady(long imageId)
    {
        if(_closed||!IsVisible||!_portraitLayout)return;
        var work=_portraits.Values.Where(p=>p.Person.ImageId==imageId&&p.Image.Source is null).Select(p=>p.Person).ToArray();
        if(work.Length==0)return;
        try
        {
            using var reader=new FacePreviewReader(_database);
            var results=await Task.Run(()=>
            {
                var sources=reader.ReadSources(new[]{imageId},default);
                return work.Select(person=>(person,bitmap:sources.TryGetValue(imageId,out var source)
                    &&RevisionMatches(person,source)
                    ?reader.LoadCached(source,person.X,person.Y,person.Width,person.Height,default):null)).ToArray();
            });
            foreach(var (person,bitmap) in results)if(bitmap is not null)PublishCrop(person,bitmap);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreviewReady",ex);}
    }

    private async Task LoadVisibleCropsAsync()
    {
        if(_closed||_restoringTiles||!_portraitLayout||_portraits.Count==0||!IsVisible)return;
        // A refresh of a counter or a retry tick must not repeatedly cancel
        // exactly the same active viewport. RealizeTiles cancels only when
        // the realized slice genuinely changes.
        if(_cropLoad is {IsCancellationRequested:false})return;
        _cropLoad?.Dispose();
        var owner=_cropLoad=new CancellationTokenSource();var token=owner.Token;
        var work=_portraits.Values.Where(item=>item.Person.ImageId!=0&&item.Image.Source is null)
            .Select(item=>item.Person).ToArray();
        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if(work.Length==0)return;
            using var reader=new FacePreviewReader(_database);
            var sources=await Task.Run(()=>reader.ReadSources(work.Select(p=>p.ImageId),token),token);
            long catalogMs=clock.ElapsedMilliseconds;
            int hits=0,misses=0;
            // Decode small local JPEGs on bounded worker capacity. Publish
            // each completed crop without waiting for the rest of the batch.
            await Parallel.ForEachAsync(work,new ParallelOptions{MaxDegreeOfParallelism=4,CancellationToken=token},async (person,t)=>
            {
                if(!sources.TryGetValue(person.ImageId,out var source)||!RevisionMatches(person,source))return;
                var bitmap=reader.LoadCached(source,person.X,person.Y,person.Width,person.Height,t);
                if(bitmap is null)
                {
                    Interlocked.Increment(ref misses);
                    // A missing visible crop is a cancellable presentation
                    // read, not a durable or independently scheduled face job.
                    bitmap=await FacePreviewReader.LoadMissingAsync(()=>reader.Load(person.ImageId,person.X,person.Y,person.Width,person.Height,t),t);
                }
                else Interlocked.Increment(ref hits);
                if(bitmap is not null)
                    await Dispatcher.InvokeAsync(()=>{if(!token.IsCancellationRequested)PublishCrop(person,bitmap);});
            });
            PCasaDiagnostics.WriteMessage("Face.RegisterTiming",$"Tiles={work.Length}; cacheHits={hits}; cacheMisses={misses}; catalogMs={catalogMs}; cacheAndPublishMs={clock.ElapsedMilliseconds-catalogMs}.");
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterCrop",ex);}
        finally
        {
            if(ReferenceEquals(_cropLoad,owner))_cropLoad=null;
            owner.Dispose();
        }
    }

    private async Task LoadPageAsync()
    {
        if(_closed)return;
        if(_openTileMenus>0){_refreshAfterMenu=true;return;}
        var token=NewLoad();var letter=_letter;var sort=ByFamilyName;
        var reviewSort=_reviewSort;var reviewDescending=_reviewDescending;
        SyncReviewSortBar();
        bool same=letter==_renderedLetter&&sort==_renderedByFamily&&_ignoredPeopleOnly==_renderedIgnored&&PendingOnly==_renderedPending;
        if(!same)
        {
            _cropLoad?.Cancel();_tileRows=Array.Empty<FacePersonFilter.Tile>();
            _portraits.Clear();_tiles.Children.Clear();_tileExtent.Height=0;
            _realizedFirst=-1;_scroll.ScrollToTop();
        }
        bool portraits=letter=="?";
        bool review=portraits&&_embedded&&!_ignoredPeopleOnly;
        try
        {
            var page=letter is null?Array.Empty<FacePersonFilter.Tile>():await Task.Run(()=>
            {
                var filter=new FacePersonFilter(_database);
                // Review metadata is one consistent SQLite statement, not
                // repeated OFFSET scans over an evolving queue.
                if(review)return filter.Page(letter,sort,0,token,includeRegisteredWithoutFaces:true,
                    registryOnly:_registryOnly,pendingOnly:PendingOnly,ignoredPeopleOnly:_ignoredPeopleOnly,
                    reviewQueue:true,limit:int.MaxValue,reviewSort:reviewSort,descending:reviewDescending).ToArray();
                return filter.Page(letter,sort,0,token,includeRegisteredWithoutFaces:true,registryOnly:_registryOnly,pendingOnly:PendingOnly,ignoredPeopleOnly:_ignoredPeopleOnly,reviewQueue:_embedded&&!NamedOnly,limit:int.MaxValue).ToArray();
            },token);
            if(token.IsCancellationRequested||_closed)return;
            if(same&&page.SequenceEqual(_tileRows)&&_renderedReviewSort==reviewSort&&_renderedReviewDescending==reviewDescending){SyncNav();return;}
            double offsetBefore=same?(_restoringVisibility||!IsVisible?_visibleTileOffset:_scroll.VerticalOffset):0;
            int oldColumns=Math.Max(1,_realizedColumns);
            int oldIndex=Math.Clamp((int)(offsetBefore/TileHeight)*oldColumns,0,_tileRows.Length);
            var oldRows=_tileRows;
            double relative=offsetBefore%TileHeight;
            _restoringTiles=true;
            _portraitLayout=portraits;_tileRows=page;
            _renderedReviewSort=reviewSort;_renderedReviewDescending=reviewDescending;
            _renderedLetter=letter;_renderedByFamily=sort;_renderedIgnored=_ignoredPeopleOnly;_renderedPending=PendingOnly;
            if(letter is not null)_letters[letter]=page.Length;
            UpdateTileExtent();
            _scroll.UpdateLayout();
            var positions=page.Select((person,index)=>(person.PersonId,index)).ToDictionary(x=>x.PersonId,x=>x.index);
            int anchor=-1;
            if(same)
            {
                for(int i=oldIndex;i<oldRows.Length;i++)
                    if(positions.TryGetValue(oldRows[i].PersonId,out anchor))break;else anchor=-1;
                if(anchor<0)for(int i=oldIndex-1;i>=0;i--)
                    if(positions.TryGetValue(oldRows[i].PersonId,out anchor))break;else anchor=-1;
            }
            double target=anchor>=0?anchor/TileColumns*TileHeight+relative:offsetBefore;
            if(same&&review&&_reviewSelection.Count>0)
            {
                // A shrinking group may change its sort rank. Preserve the
                // selected visible tile at its former screen position.
                var selected=_registerAnchor??_reviewSelection.First();
                int prior=Array.FindIndex(oldRows,row=>row.PersonId==selected);
                if(prior>=0&&positions.TryGetValue(selected,out int next))
                {
                    double screenY=prior/oldColumns*TileHeight-offsetBefore;
                    if(screenY>=-TileHeight&&screenY<_scroll.ViewportHeight)
                        target=next/TileColumns*TileHeight-screenY;
                }
            }
            target=Math.Clamp(target,0,Math.Max(0,_tileExtent.Height-_scroll.ViewportHeight));
            _visibleTileOffset=target;
            _scroll.ScrollToVerticalOffset(target);
            // The currently materialized slice is the only set of controls
            // that needs replacing. A changed offscreen count is not reason
            // to recreate controls or cancel their portrait reads.
            bool sliceSame=same&&_realizedColumns==TileColumns&&
                _realizedFirst>=0&&_realizedLast<=page.Length&&_realizedLast<=oldRows.Length&&
                page.Skip(_realizedFirst).Take(_realizedLast-_realizedFirst)
                    .SequenceEqual(oldRows.Skip(_realizedFirst).Take(_realizedLast-_realizedFirst));
            RealizeTiles(target,force:!sliceSame);
            SyncNav();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterPage",ex);}
        finally{_restoringTiles=false;}
        _=LoadVisibleCropsAsync();
    }

    internal static ToggleButton CreateNameTile(FacePersonFilter.Tile person,bool selected)
    {
        var panel=new DockPanel{LastChildFill=true};
        var count=new TextBlock{Text=person.ImageCount.ToString("N0"),TextAlignment=TextAlignment.Right,
            Margin=new Thickness(8,0,2,0),VerticalAlignment=VerticalAlignment.Center};
        DockPanel.SetDock(count,Dock.Right);panel.Children.Add(count);
        panel.Children.Add(new TextBlock{Text=person.DisplayName,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center});
        return new ToggleButton{Content=panel,Tag=person.PersonId,IsChecked=selected,Height=22,
            Margin=new Thickness(0,0,0,1),Padding=new Thickness(3,0,3,0),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Center};
    }

    private void CreateTile(FacePersonFilter.Tile person,bool portraits,bool review)
    {
        var panel=new DockPanel{LastChildFill=true};
        if(portraits)
        {
            var portrait=new Grid{ClipToBounds=true};
            portrait.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
            portrait.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            var image=new Image{Stretch=Stretch.Uniform,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            var placeholder=new TextBlock{Text="?",FontSize=30,VerticalAlignment=VerticalAlignment.Center,TextAlignment=TextAlignment.Center};
            portrait.Children.Add(image);portrait.Children.Add(placeholder);
            if(_cropCache.TryGetValue(PreviewKey.Of(person),out var cached))
            {image.Source=cached;placeholder.Visibility=Visibility.Collapsed;}
            _portraits[person.PersonId]=(person,image,placeholder);
            var countLabel=new TextBlock{Text=(person.Tag is null?"":person.Tag+" · ")+person.ImageCount.ToString("N0"),TextTrimming=TextTrimming.CharacterEllipsis,
                TextAlignment=TextAlignment.Center,FontSize=11,Padding=new Thickness(1)};
            Grid.SetRow(countLabel,1);portrait.Children.Add(countLabel);
            panel.Children.Add(portrait);
        }
        bool Selected(long id)=>review?_reviewSelection.Contains(id):
            _embedded?_registerSelection.Contains(id):_selection.Contains(id);
        var tile=!portraits?CreateNameTile(person,Selected(person.PersonId)):new ToggleButton{Content=panel,Tag=person.PersonId,
            IsChecked=Selected(person.PersonId),
            Width=portraits?120:double.NaN,Height=portraits?136:22,Margin=portraits?new Thickness(2):new Thickness(0,0,0,1),
            Padding=portraits?new Thickness(0):new Thickness(3,0,3,0),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            VerticalContentAlignment=portraits?VerticalAlignment.Stretch:VerticalAlignment.Center};
        async Task ConfirmProposal()
        {
            if(!_reviewSelection.Contains(person.PersonId))
            {
                ExplorerSelect(person.PersonId,true,ModifierKeys.None);SyncTiles();
            }
            if(ConfirmReviewRequested is not null)await ConfirmReviewRequested(person);
        }
        if(review&&person.Tag is not null)
        {
            var accept=new Button{Content="✓",Width=25,Height=23,Padding=new Thickness(0),
                HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top};
            accept.Click+=async (_,e)=>{e.Handled=true;await ConfirmProposal();};
            if(panel.Children.Count>0&&panel.Children[0] is Grid portrait)portrait.Children.Add(accept);
        }
        void SyncTiles()
        {
            _syncingTiles=true;
            try
            {
                foreach(var other in _tiles.Children.OfType<ToggleButton>())
                    if(other.Tag is long id)
                        other.IsChecked=Selected(id);
            }
            finally{_syncingTiles=false;}
            SyncCount();SelectionChanged?.Invoke();
        }
        if(portraits&&person.ImageId!=0&&person.FaceId!=0&&_portraits.TryGetValue(person.PersonId,out var portraitEntry))
        {
            portraitEntry.Image.PreviewMouseLeftButtonDown+=(_,e)=>{
                if(Window.GetWindow(this) is not Window owner)return;
                FaceReviewPhotoWindow.BeginHold(portraitEntry.Image,e,owner,_database,person.ImageId,
                    person.X,person.Y,person.Width,person.Height,modifiers=>{
                        if(_embedded)ExplorerSelect(person.PersonId,review,modifiers);
                        else if(Selected(person.PersonId))_selection.Remove(person.PersonId);
                        else{if(_singleSelection)_selection.Clear();_selection.Add(person.PersonId);}
                        SyncTiles();
                    });
            };
        }
        tile.Checked+=(_,_)=>{
            if(_syncingTiles)return;
            if(_embedded)ExplorerSelect(person.PersonId,review,Keyboard.Modifiers);
            else
            {
                if(_singleSelection)_selection.Clear();
                _selection.Add(person.PersonId);
            }
            SyncTiles();
        };
        tile.Unchecked+=(_,_)=>{
            if(_syncingTiles)return;
            if(_embedded)ExplorerSelect(person.PersonId,review,Keyboard.Modifiers);
            else _selection.Remove(person.PersonId);
            SyncTiles();
        };
        if(NamedOnly&&_singleSelection&&!portraits&&person.Tag is not null)
            tile.PreviewMouseLeftButtonDown+=(_,e)=>
            {
                if(e.ClickCount!=2)return;
                _selection.Clear();_selection.Add(person.PersonId);
                SyncTiles();e.Handled=true;AcceptRequested?.Invoke();
            };
        if(_embedded&&!portraits&&!_ignoredPeopleOnly)
        {
            Point dragStart=default;
            bool dragReady=false;
            tile.PreviewMouseLeftButtonDown+=(_,e)=>{dragStart=e.GetPosition(tile);dragReady=true;};
            tile.PreviewMouseLeftButtonUp+=(_,_)=>dragReady=false;
            tile.PreviewMouseMove+=(_,e)=>{
                if(!dragReady||e.LeftButton!=MouseButtonState.Pressed)return;
                var pos=e.GetPosition(tile);
                if(Math.Abs(pos.X-dragStart.X)<SystemParameters.MinimumHorizontalDragDistance&&
                   Math.Abs(pos.Y-dragStart.Y)<SystemParameters.MinimumVerticalDragDistance)return;
                dragReady=false;
                if(!_registerSelection.Contains(person.PersonId))
                {
                    ExplorerSelect(person.PersonId,false,ModifierKeys.None);SyncTiles();
                }
                DragDrop.DoDragDrop(tile,new DataObject(PersonDragFormat,string.Join(",",_registerSelection)),DragDropEffects.Copy);
            };
        }
        if(_groupWrite is not null && (!_singleSelection||_registryOnly))
        {
            var menu=new ContextMenu();
            if(_ignoredPeopleOnly)
            {
                var restore=new MenuItem{Header=UiLanguage.T("Wiederherstellen")};
                restore.Click+=async (_,_)=>await IgnorePersonAsync(person.PersonId,false);
                menu.Items.Add(restore);
            }
            else
            {
                if(review)
                {
                    async Task NameReview(bool useRegister)
                    {
                        if(!_reviewSelection.Contains(person.PersonId))
                        {
                            ExplorerSelect(person.PersonId,true,ModifierKeys.None);SyncTiles();
                        }
                        if(NameReviewRequested is not null)await NameReviewRequested(person,useRegister);
                    }
                    if(person.Tag is not null)
                    {
                        var confirm=new MenuItem{Header=UiLanguage.T("Zuordnung bestätigen")};
                        confirm.Click+=async (_,_)=>await ConfirmProposal();menu.Items.Add(confirm);
                    }
                    var assign=new MenuItem{Header=UiLanguage.T("Person zuordnen")};
                    assign.Click+=async (_,_)=>await NameReview(true);
                    menu.Items.Add(assign);
                }
                if(_embedded&&!review)
                {
                    if(person.Tag is not null)
                    {
                        var details=new MenuItem{Header=UiLanguage.T("Name bearbeiten")};
                        details.Click+=(_,_)=>PersonRenameRequested?.Invoke(person.PersonId);menu.Items.Add(details);
                        var info=new MenuItem{Header=UiLanguage.T("Personendetails")};
                        info.Click+=(_,_)=>PersonDetailsRequested?.Invoke(person.PersonId);menu.Items.Add(info);
                    }
                    if(person.Tag is not null)
                    {
                        var merge=new MenuItem{Header=UiLanguage.T("Personen zusammenführen")};
                        merge.Click+=async (_,_)=>await MergeNamedAsync(person.PersonId);
                        menu.Items.Add(merge);
                        var delete=new MenuItem{Header=UiLanguage.T("Person löschen")};
                        delete.Click+=async (_,_)=>await DeleteNamedAsync(person.PersonId,person.Tag);
                        menu.Items.Add(delete);
                    }
                    bool confirmedReview=person.Tag is not null&&!PendingOnly;
                    var reviewMenu=new MenuItem{Header=confirmedReview?UiLanguage.T("Gesichtszuordnungen überprüfen"):
                        UiLanguage.T(PendingOnly?"Zuordnung bestätigen":"Gesichter korrigieren")};
                    reviewMenu.Click+=(_,_)=>{
                        if(!FaceFunctionsEnabled)return;
                        if(confirmedReview)ConfirmedReviewRequested?.Invoke(person.PersonId);
                        else ReviewRequested?.Invoke(person.PersonId);
                    };
                    menu.Opened+=(_,_)=>reviewMenu.Visibility=FaceFunctionsEnabled?Visibility.Visible:Visibility.Collapsed;
                    menu.Items.Add(reviewMenu);
                }
                if(!review&&person.Tag is null && person.ImageId!=0)
                {
                    var name=new MenuItem{Header=UiLanguage.T("Person benennen")};
                    name.Click+=async (_,_)=>await NameGroupAsync(person.PersonId);
                    var merge=new MenuItem{Header=UiLanguage.T("Personen zusammenführen")};
                    merge.Click+=async (_,_)=>await MergeGroupAsync(person.PersonId);
                    menu.Items.Add(name);menu.Items.Add(merge);
                }
                if(review&&_letter=="?"&&person.FaceId!=0&&person.ImageId!=0)
                {
                    var notFace=new MenuItem{Header=UiLanguage.T("Kein Gesicht")};
                    notFace.Click+=async (_,_)=>await CommitGroupAsync((o,t)=>o.DeleteObservations(new[]{new FacePersonOperations.Selection(person.FaceId,person.PersonId,person.State)},t),null);
                    menu.Items.Add(notFace);
                }
                if(review&&_letter=="?")
                {
                    var ignore=new MenuItem{Header=UiLanguage.T("Person ignorieren")};
                    ignore.Click+=async (_,_)=>await IgnorePersonAsync(person.PersonId,true);
                    menu.Items.Add(ignore);
                }
            }
            menu.Opened+=(_,_)=>{_openTileMenus++;_refreshAfterMenu=true;_load?.Cancel();};
            menu.Closed+=(_,_)=>{
                _openTileMenus=Math.Max(0,_openTileMenus-1);
                if(_openTileMenus==0&&_refreshAfterMenu)
                {
                    _refreshAfterMenu=false;
                    _=Dispatcher.BeginInvoke(new Action(async ()=>await ReloadLettersAsync(preservePage:true)),
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            };
            tile.ContextMenu=menu;
            tile.PreviewMouseRightButtonDown+=(_,_)=>{
                if(_embedded&&!Selected(person.PersonId))
                {ExplorerSelect(person.PersonId,review,ModifierKeys.None);SyncTiles();}
            };
        }
        _tiles.Children.Add(tile);
    }

    private async Task IgnorePersonAsync(long personId,bool ignore)
    {
        if(_groupBusy||_groupWrite is null)return;
        // A right click on a selected tile keeps the whole captured selection.
        var ids=ignore&&_reviewSelection.Contains(personId)?_reviewSelection.ToArray():
            !ignore&&_registerSelection.Contains(personId)?_registerSelection.ToArray():new[]{personId};
        await CommitGroupAsync((o,t)=>o.SetPeopleIgnored(ids,ignore,t),null,afterCommit:()=>
        {
            foreach(var id in ids){_reviewSelection.Remove(id);_registerSelection.Remove(id);_selection.Remove(id);}
            SyncCount();
        });
    }

    private async Task NameGroupAsync(long source)
    {
        if(_groupBusy||_groupWrite is null)return;
        var dialog=new FaceGroupNameWindow(_database){Owner=_owner};
        if(dialog.ShowDialog()!=true)return;
        var tag=dialog.TagName;var given=dialog.GivenName;var family=dialog.FamilyName;
        var existing=await Task.Run(()=>new FacePersonOperations(_database).FindRegistered(tag));
        if(existing is long target&&target!=source)
            await CommitGroupAsync((o,token)=>o.MergeUnknown(source,target,token),(source,target));
        else await CommitGroupAsync((o,token)=>
        {
            token.ThrowIfCancellationRequested();
            o.Register(tag,given,family,source);
        },null);
    }

    private async Task DeleteNamedAsync(long id,string tag)
    {
        if(_groupBusy||_groupWrite is null)return;
        var answer=PcasaDialog.Show(_owner,UiLanguage.Format(
            "Person „{0}“ löschen? Lokale Personendaten und Verknüpfungen werden entfernt. Fotos und Stichwörter bleiben erhalten; Gesichter werden einer unbekannten Gruppe zugeordnet. Externe Kontakte bleiben unverändert.",tag),
            UiLanguage.T("Person löschen"),MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No);
        if(answer!=MessageBoxResult.Yes)return;
        await CommitGroupAsync((ops,token)=>ops.DeletePerson(id,token),null,afterCommit:()=>
        {
            _selection.Remove(id);_registerSelection.Remove(id);_reviewSelection.Remove(id);
            if(_registerAnchor==id)_registerAnchor=null;
            SyncCount();
        });
    }

    private async Task MergeNamedAsync(long source)
    {
        if(_groupBusy||_groupWrite is null)return;
        var sources=(_registerSelection.Contains(source)?_registerSelection.ToArray():new[]{source});
        var picker=new FaceGroupNameWindow(_database){Owner=_owner};
        if(picker.ShowDialog()!=true)return;
        var tag=picker.TagName;var given=picker.GivenName;var family=picker.FamilyName;
        await CommitGroupAsync((ops,token)=>{
            var target=ops.FindRegistered(tag)??ops.Register(tag,given,family);
            ops.MergePeople(sources,target,token);
        },null);
        _registerSelection.Clear();SyncCount();SelectionChanged?.Invoke();
    }

    private async Task MergeGroupAsync(long source)
    {
        if(_groupBusy||_groupWrite is null)return;
        var picker=new GalleryPersonFilterWindow(_database,Array.Empty<long>(),ByFamilyName,
            singleSelection:true){Owner=_owner};
        if(picker.ShowDialog()!=true||picker.Selection.Count!=1)return;
        var target=picker.Selection.Single();
        if(source==target)return;
        await CommitGroupAsync((ops,token)=>ops.MergeUnknown(source,target,token),(source,target));
    }

    private async Task CommitGroupAsync(
        Action<FacePersonOperations,CancellationToken> mutation,
        (long Source,long Target)? merge,Action? afterCommit=null)
    {
        if(_groupWrite is null||_groupBusy||_closed)return;
        _groupBusy=true;
        var previous=IsEnabled;
        IsEnabled=false;
        try
        {
            await _groupWrite(mutation);
            GroupsChanged=true;
            afterCommit?.Invoke();
            if(merge is { } pair)
            {
                _mergedGroups.Add(pair);
                if(_selection.Remove(pair.Source))_selection.Add(pair.Target);
                SyncCount();
            }
            await ReloadLettersAsync(preservePage:true);
            RegisterChanged?.Invoke();SelectionChanged?.Invoke();
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.GroupMutation",ex);
            PcasaDialog.Show(_owner,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_groupBusy=false;IsEnabled=previous;}
    }

}


internal sealed class FaceGroupNameWindow : Window
{
    private readonly TextBox _tag=new();
    private readonly TextBox _given=new();
    private readonly TextBox _family=new();
    public string TagName=>_tag.Text.Trim();
    public string GivenName=>_given.Text.Trim();
    public string FamilyName=>_family.Text.Trim();
    private readonly CheckBox _ignoreOthers=new(){Margin=new Thickness(0,0,0,8)};
    public bool IgnoreOthers=>_ignoreOthers.IsChecked==true;

    public FaceGroupNameWindow(LocalDatabase database,string? initialTag=null,bool allowIgnoreOthers=false)
    {
        Title=UiLanguage.T("Person zuordnen");
        SizeToContent=SizeToContent.Height;
        Width=520;MinWidth=440;ResizeMode=ResizeMode.CanResize;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(12)};
        Content=root;
        void Field(string label,TextBox box)
        {
            root.Children.Add(new TextBlock{Text=UiLanguage.T(label),Margin=new Thickness(0,0,0,3)});
            box.Margin=new Thickness(0,0,0,8);root.Children.Add(box);
        }
        Field("Tag eingeben",_tag);
        var suggestions=new ListBox{MaxHeight=220,Margin=new Thickness(0,0,0,8)};
        ScrollViewer.SetVerticalScrollBarVisibility(suggestions,ScrollBarVisibility.Auto);
        ScrollViewer.SetCanContentScroll(suggestions,true);
        VirtualizingPanel.SetIsVirtualizing(suggestions,true);
        VirtualizingPanel.SetVirtualizationMode(suggestions,VirtualizationMode.Recycling);
        root.Children.Add(suggestions);
        CancellationTokenSource? load=null;
        bool applying=false,updatingNames=false,settingSuggestions=false;
        bool selectedByUser=false;
        var ok=new Button{Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65,IsEnabled=false};
        void UpdateOk()=>ok.IsEnabled=TagName.Length>0||selectedByUser&&suggestions.SelectedItem is string;
        void AcceptSuggestion()
        {
            if(suggestions.SelectedItem is not string value)return;
            load?.Cancel();
            applying=true;_tag.Text=value;applying=false;
            selectedByUser=false;UpdateOk();
            suggestions.Visibility=Visibility.Collapsed;_tag.Focus();_tag.CaretIndex=_tag.Text.Length;
        }
        suggestions.SelectionChanged+=(_,_)=>{if(!settingSuggestions)selectedByUser=suggestions.SelectedItem is string;UpdateOk();};
        suggestions.PreviewMouseLeftButtonDown+=(_,e)=>{if(e.OriginalSource is DependencyObject source&&ItemsControl.ContainerFromElement(suggestions,source) is ListBoxItem){selectedByUser=true;UpdateOk();}};
        suggestions.MouseDoubleClick+=(_,e)=>
        {
            if(e.OriginalSource is DependencyObject source&&
                ItemsControl.ContainerFromElement(suggestions,source) is ListBoxItem&&
                suggestions.SelectedItem is string)
            {AcceptSuggestion();DialogResult=true;}
        };
        async Task LoadNamesAsync(string query,CancellationToken token)
        {
            var result=await Task.Run(()=>new TagCatalogOperations(database)
                .SuggestExistingTags(query,int.MaxValue,token,registeredPeopleOnly:true),token);
            if(token.IsCancellationRequested||query!=TagName)return;
            settingSuggestions=true;try{suggestions.ItemsSource=result;suggestions.SelectedIndex=0;}finally{settingSuggestions=false;}selectedByUser=false;UpdateOk();
            suggestions.Visibility=result.Count>0?Visibility.Visible:Visibility.Collapsed;
        }
        void FromParts(){if(updatingNames)return;selectedByUser=false;load?.Cancel();suggestions.Visibility=Visibility.Collapsed;updatingNames=true;try{_tag.Text=PersonName.Compose(GivenName,FamilyName);}finally{updatingNames=false;}UpdateOk();}
        _given.TextChanged+=(_,_)=>FromParts();_family.TextChanged+=(_,_)=>FromParts();
        _tag.TextChanged+=async (_,_)=>
        {
            if(updatingNames)return;
            selectedByUser=false;UpdateOk();
            var parts=PersonName.PartsForTag(TagName);
            updatingNames=true;_given.Text=parts.Given;_family.Text=parts.Family;updatingNames=false;
            load?.Cancel();load?.Dispose();load=null;
            suggestions.Visibility=Visibility.Collapsed;
            if(applying)return;
            var current=load=new CancellationTokenSource();var token=current.Token;var query=TagName;
            try
            {
                await Task.Delay(150,token);
                await LoadNamesAsync(query,token);
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.NameSuggestions",ex);}
        };
        _tag.PreviewKeyDown+=(_,e)=>
        {
            if(suggestions.Visibility!=Visibility.Visible)return;
            if(e.Key==System.Windows.Input.Key.Down||e.Key==System.Windows.Input.Key.Up)
            {
                if(suggestions.Items.Count>0)
                {
                    suggestions.SelectedIndex=Math.Clamp(suggestions.SelectedIndex+
                        (e.Key==System.Windows.Input.Key.Down?1:-1),0,suggestions.Items.Count-1);
                    suggestions.ScrollIntoView(suggestions.SelectedItem);
                }
                e.Handled=true;
            }
            else if(e.Key==System.Windows.Input.Key.Enter){AcceptSuggestion();e.Handled=true;}
            else if(e.Key==System.Windows.Input.Key.Escape){selectedByUser=false;suggestions.Visibility=Visibility.Collapsed;UpdateOk();e.Handled=true;}
        };
        Closed+=(_,_)=>{load?.Cancel();load?.Dispose();};
        Field("Vorname",_given);
        Field("Nachname",_family);
        if(allowIgnoreOthers)
        {
            _ignoreOthers.Content=new TextBlock{Text=UiLanguage.T("Alle weiteren noch nicht bestätigten Gesichter auf den ausgewählten Fotos ignorieren"),TextWrapping=TextWrapping.Wrap,MaxWidth=450};
            root.Children.Add(_ignoreOthers);
        }
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        ok.Click+=(_,_)=>{if(selectedByUser&&suggestions.Visibility==Visibility.Visible&&suggestions.SelectedItem is string)AcceptSuggestion();if(TagName.Length>0&&PersonName.Consistent(TagName,GivenName,FamilyName))DialogResult=true;};
        actions.Children.Add(ok);root.Children.Add(actions);
        if(initialTag is not null)_tag.Text=initialTag;
        Loaded+=async (_,_)=>{
            _tag.Focus();
            if(initialTag is not null){_tag.SelectAll();return;}
            var current=load=new CancellationTokenSource();
            try{await LoadNamesAsync("",current.Token);}catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.NameSuggestions",ex);}
        };
    }
}
