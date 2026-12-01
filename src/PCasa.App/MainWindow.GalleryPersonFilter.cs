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
    private readonly HashSet<long> _personFilterIds = new();

    private async Task OpenGalleryPersonFilterAsync()
    {
        if(_shutdownStarted)return;
        var dialog=new GalleryPersonFilterWindow(_database,_personFilterIds,
            _appearance.PersonIndexByFamilyName,groupWrite:RunPersonGroupMutationAsync){Owner=this};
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

    private async Task RunPersonGroupMutationAsync(Action<FacePersonOperations,CancellationToken> mutation)
    {
        await _scheduler.EnqueueAsync("face:group:"+Guid.NewGuid().ToString("N"),
            SchedulerPriority.ManualAction,token=>
            {
                token.ThrowIfCancellationRequested();
                mutation(new FacePersonOperations(_database,tagConfirmed:true),token);
                return Task.CompletedTask;
            });
        if(!_shutdownStarted)StartPendingTagDrain();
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
        bool registryOnly=false,int initialRegistryTab=0,string? initialLetter=null)
    {
        Title=UiLanguage.T("Personen");Width=690;Height=740;MinWidth=520;MinHeight=450;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        _panel=new PersonRegisterPanel(database,selected,byFamily,this,singleSelection,groupWrite,registryOnly);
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
    public event Action<long>? PersonDetailsRequested,ReviewRequested;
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
    private readonly UniformGrid _tiles = new() { Columns = 6, Rows = 8 };
    private readonly Button _previous = new() { Content = "‹", Width = 35 };
    private readonly Button _next = new() { Content = "›", Width = 35 };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _page = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string,int> _letters = new(StringComparer.Ordinal);
    private CancellationTokenSource? _load;
    private string? _letter;
    private int _offset;
    private bool _closed;
    private int _registerRefreshQueued;
    public bool ByFamilyName { get; private set; }
    public IReadOnlyCollection<long> Selection => _selection;

    public PersonRegisterPanel(LocalDatabase database,IEnumerable<long> selected,bool byFamily,Window owner,
        bool singleSelection=false,Func<Action<FacePersonOperations,CancellationToken>,Task>? groupWrite=null,
        bool registryOnly=false,int initialRegistryTab=0,string? initialLetter=null,bool embedded=false)
    {
        _owner=owner;_embedded=embedded;
        if(embedded){_tiles.Columns=2;_tiles.Rows=0;_alphabet.Columns=7;}
        _database=database;
        _registryOnly=registryOnly;
        _letter=initialLetter;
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
        var first=new RadioButton { Content=UiLanguage.T("Vorname"),GroupName="FaceNameOrder",IsChecked=!byFamily,Margin=new Thickness(0,0,12,0) };
        var last=new RadioButton { Content=UiLanguage.T("Nachname"),GroupName="FaceNameOrder",IsChecked=byFamily };
        order.Children.Add(first);order.Children.Add(last);
        if(registryOnly)
        {
            var tabs=new TabControl{Height=30,Margin=new Thickness(0,0,0,6)};
            tabs.Items.Add(new TabItem{Header=UiLanguage.T("Personen")});
            tabs.Items.Add(new TabItem{Header=UiLanguage.T("Zu bestätigen")});
            tabs.Items.Add(new TabItem{Header=UiLanguage.T("Ignoriert")});
            tabs.SelectedIndex=RegistryTab;
            var ignoredFaces=new Button{Content=UiLanguage.T("Ignorierte Gesichter wiederherstellen"),Visibility=_ignoredPeopleOnly?Visibility.Visible:Visibility.Collapsed,HorizontalAlignment=HorizontalAlignment.Right};
            ignoredFaces.Click+=(_,_)=>IgnoredFacesRequested?.Invoke();
            tabs.SelectionChanged+=async (_,_)=>
            {
                _ignoredPeopleOnly=tabs.SelectedIndex==2;
                ignoredFaces.Visibility=_ignoredPeopleOnly?Visibility.Visible:Visibility.Collapsed;
                PendingOnly=tabs.SelectedIndex==1;
                _selection.Clear();SyncCount();_letter=null;SelectionChanged?.Invoke();
                await ReloadLettersAsync();
            };
            header.Children.Add(tabs);header.Children.Add(ignoredFaces);
        }
        header.Children.Add(order);
        header.Children.Add(_alphabet);
        first.Checked+=async (_,_)=>{ByFamilyName=false;await ReloadLettersAsync();};
        last.Checked+=async (_,_)=>{ByFamilyName=true;await ReloadLettersAsync();};

        var footer=new DockPanel { Margin=new Thickness(0,8,0,0) };
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var actions=new StackPanel { Orientation=Orientation.Horizontal };
        DockPanel.SetDock(actions,Dock.Right);
        footer.Children.Add(actions);
        var clear=new Button { Content=UiLanguage.T("Auswahl löschen"),Margin=new Thickness(0,0,6,0) };
        clear.Click+=(_,_)=>{
            _selection.Clear();
            foreach(var tile in _tiles.Children.OfType<ToggleButton>())tile.IsChecked=false;
            SyncCount();SelectionChanged?.Invoke();
        };
        var cancel=new Button { Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0) };
        var ok=new Button { Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65 };
        ok.Click+=(_,_)=>{if(!_ignoredPeopleOnly)AcceptRequested?.Invoke();};
        cancel.Click+=(_,_)=>CancelRequested?.Invoke();
        actions.Children.Add(clear);
        if(!embedded){actions.Children.Add(cancel);actions.Children.Add(ok);}
        else DockPanel.SetDock(actions,Dock.Bottom);
        var nav=new StackPanel { Orientation=Orientation.Horizontal };
        nav.Children.Add(_previous);nav.Children.Add(_page);nav.Children.Add(_next);nav.Children.Add(_count);
        footer.Children.Add(nav);
        _page.Margin=new Thickness(7,0,7,0);_count.Margin=new Thickness(8,0,0,0);
        _previous.Click+=async (_,_)=>{_offset=Math.Max(0,_offset-FacePersonFilter.PageSize);await LoadPageAsync();};
        _next.Click+=async (_,_)=>{_offset+=FacePersonFilter.PageSize;await LoadPageAsync();};
        if(embedded)root.Children.Add(new ScrollViewer{Content=_tiles,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        else root.Children.Add(_tiles);
        DrawAlphabet();
        SyncCount();SyncNav();
        // A modal filter and the embedded register share the same initial read.
        // Loaded may occur before the parent is visible. The host also calls
        // RefreshAsync explicitly when it reveals the register.
        Loaded+=async (_,_)=>{if(!_embedded)await ReloadLettersAsync(preservePage:true);};
        if(registryOnly)_database.FaceMembershipCommitted+=OnRegisterMembershipChanged;
    }
    public void ClosePanel()
    {
        _closed=true;_database.FaceMembershipCommitted-=OnRegisterMembershipChanged;
        _load?.Cancel();_load?.Dispose();_load=null;
    }
    public Task RefreshAsync()=>ReloadLettersAsync(preservePage:true);
    public async Task ReplaceSelectionAsync(IEnumerable<long> ids)
    {
        var selection=ids.ToArray();
        _selection.Clear();_selection.UnionWith(selection);SyncCount();
        await ReloadLettersAsync(preservePage:true);
    }

    private void OnRegisterMembershipChanged(IReadOnlyCollection<long> people)
    {
        if(Dispatcher.HasShutdownStarted||Interlocked.Exchange(ref _registerRefreshQueued,1)!=0)return;
        _=Dispatcher.BeginInvoke(new Action(async ()=>
        {
            try
            {
                await Task.Delay(750);
                if(!_closed&&!_groupBusy&&IsVisible)await ReloadLettersAsync(preservePage:true);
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
        var token=NewLoad();var sort=ByFamilyName;
        try
        {
            var letters=await Task.Run(()=>new FacePersonFilter(_database).Letters(sort,token,includeRegisteredWithoutFaces:_singleSelection||_registryOnly,registryOnly:false,pendingOnly:PendingOnly,ignoredPeopleOnly:_ignoredPeopleOnly),token);
            if(token.IsCancellationRequested||_closed)return;
            _letters.Clear();
            foreach(var pair in letters)_letters.Add(pair.Key,pair.Value);
            if(_letter is null||!_letters.ContainsKey(_letter))
            {
                _letter="ABCDEFGHIJKLMNOPQRSTUVWXYZ?#".Select(c=>c.ToString()).FirstOrDefault(_letters.ContainsKey);
                _offset=0;
            }
            else if(preservePage)
                _offset=Math.Min(_offset,Math.Max(0,(_letters[_letter]-1)/FacePersonFilter.PageSize*FacePersonFilter.PageSize));
            else _offset=0;
            DrawAlphabet();
            await LoadPageAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterLetters",ex);}
    }

    private void DrawAlphabet()
    {
        _alphabet.Children.Clear();
        var alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ?"+(_letters.ContainsKey("#")?"#":"");
        foreach(var c in alphabet)
        {
            var letter=c.ToString();
            var button=new Button
            {
                Content=letter,Margin=new Thickness(1),Height=25,
                IsEnabled=_letters.ContainsKey(letter),
                FontWeight=letter==_letter?FontWeights.Bold:FontWeights.Normal
            };
            button.Click+=async (_,_)=>{_letter=letter;_offset=0;DrawAlphabet();await LoadPageAsync();};
            _alphabet.Children.Add(button);
        }
    }

    private void SyncCount()=>_count.Text=_selection.Count.ToString("N0");

    private void SyncNav()
    {
        int total=_letter is not null?_letters.GetValueOrDefault(_letter):0;
        _previous.IsEnabled=_offset>0;
        _next.IsEnabled=_offset+FacePersonFilter.PageSize<total;
        _page.Text=total==0?"0":$"{_offset/FacePersonFilter.PageSize+1}/{(total+FacePersonFilter.PageSize-1)/FacePersonFilter.PageSize}";
    }

    private async Task LoadPageAsync()
    {
        if(_closed)return;
        var token=NewLoad();var letter=_letter;var offset=_offset;var sort=ByFamilyName;
        _tiles.Children.Clear();SyncNav();
        if(letter is null)return;
        try
        {
            var page=await Task.Run(()=>
            {
                var people=new FacePersonFilter(_database).Page(letter,sort,offset,token,includeRegisteredWithoutFaces:_singleSelection||_registryOnly,registryOnly:false,pendingOnly:PendingOnly,ignoredPeopleOnly:_ignoredPeopleOnly);
                using var crops=new FacePreviewReader(_database);
                var result=new List<(FacePersonFilter.Tile Person,BitmapSource? Crop)>();
                foreach(var person in people)
                {
                    token.ThrowIfCancellationRequested();
                    BitmapSource? crop=null;
                    try
                    {
                        if(person.ImageId!=0)
                            crop=crops.Load(person.ImageId,person.X,person.Y,person.Width,person.Height,token);
                    }
                    catch(OperationCanceledException){throw;}
                    catch(Exception ex){PCasaDiagnostics.Write("Face.FilterCrop",ex);}
                    result.Add((person,crop));
                }
                return result;
            },token);
            if(token.IsCancellationRequested||_closed)return;
            foreach(var (person,crop) in page)
            {
                var panel=new StackPanel();
                if(crop is not null)
                    panel.Children.Add(new Image { Source=crop,Height=40,Stretch=Stretch.Uniform });
                else
                    panel.Children.Add(new TextBlock { Text="👤",FontSize=22,Height=40,TextAlignment=TextAlignment.Center });
                panel.Children.Add(new TextBlock { Text=person.Tag is null?"?":person.DisplayName,TextTrimming=TextTrimming.CharacterEllipsis,TextAlignment=TextAlignment.Center });
                panel.Children.Add(new TextBlock { Text=person.ImageCount.ToString("N0"),TextAlignment=TextAlignment.Center,FontSize=10 });
                var tile=new ToggleButton { Content=panel,IsChecked=_selection.Contains(person.PersonId),Margin=new Thickness(2),Padding=new Thickness(2) };
                tile.Checked+=(_,_)=>{
                    if(_singleSelection)
                    {
                        _selection.Clear();
                        foreach(var other in _tiles.Children.OfType<ToggleButton>())
                            if(!ReferenceEquals(other,tile))other.IsChecked=false;
                    }
                    _selection.Add(person.PersonId);SyncCount();SelectionChanged?.Invoke();
                };
                tile.Unchecked+=(_,_)=>{_selection.Remove(person.PersonId);SyncCount();SelectionChanged?.Invoke();};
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
                        if(_embedded)
                        {
                            if(person.Tag is not null)
                            {
                                var details=new MenuItem{Header=UiLanguage.T("Name bearbeiten")};
                                details.Click+=(_,_)=>PersonDetailsRequested?.Invoke(person.PersonId);menu.Items.Add(details);
                            }
                            var review=new MenuItem{Header=UiLanguage.T(PendingOnly?"Zuordnung bestätigen":"Gesichter korrigieren")};
                            review.Click+=(_,_)=>ReviewRequested?.Invoke(person.PersonId);menu.Items.Add(review);
                        }
                        if(person.Tag is null && crop is not null)
                        {
                            var name=new MenuItem{Header=UiLanguage.T("Person benennen")};
                            name.Click+=async (_,_)=>await NameGroupAsync(person.PersonId);
                            var merge=new MenuItem{Header=UiLanguage.T("Personen zusammenführen")};
                            merge.Click+=async (_,_)=>await MergeGroupAsync(person.PersonId);
                            menu.Items.Add(name);menu.Items.Add(merge);
                        }
                        if(person.FaceId!=0&&crop is not null)
                        {
                            var notFace=new MenuItem{Header=UiLanguage.T("Kein Gesicht")};
                            notFace.Click+=async (_,_)=>await CommitGroupAsync((o,t)=>o.Ignore(new[]{new FacePersonOperations.Selection(person.FaceId,person.PersonId,person.State)},t),null);
                            menu.Items.Add(notFace);
                        }
                        var ignore=new MenuItem{Header=UiLanguage.T("Person ignorieren")};
                        ignore.Click+=async (_,_)=>await IgnorePersonAsync(person.PersonId,true);
                        menu.Items.Add(ignore);
                    }
                    tile.ContextMenu=menu;
                }
                _tiles.Children.Add(tile);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterPage",ex);}
    }

    private async Task IgnorePersonAsync(long personId,bool ignore)
    {
        if(_groupBusy||_groupWrite is null)return;
        await CommitGroupAsync((o,t)=>o.SetPersonIgnored(personId,ignore,t),null);
        _selection.Remove(personId);SyncCount();SelectionChanged?.Invoke();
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
        (long Source,long Target)? merge)
    {
        if(_groupWrite is null||_groupBusy||_closed)return;
        _groupBusy=true;
        var previous=IsEnabled;
        IsEnabled=false;
        try
        {
            await _groupWrite(mutation);
            GroupsChanged=true;
            if(merge is { } pair)
            {
                _mergedGroups.Add(pair);
                if(_selection.Remove(pair.Source))_selection.Add(pair.Target);
                SyncCount();
            }
            await ReloadLettersAsync();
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

    public FaceGroupNameWindow(LocalDatabase database)
    {
        Title=UiLanguage.T("Person benennen");
        SizeToContent=SizeToContent.Height;
        Width=380;ResizeMode=ResizeMode.NoResize;ShowInTaskbar=false;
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
        var suggestions=new ListBox{MaxHeight=128,Visibility=Visibility.Collapsed,Margin=new Thickness(0,0,0,8)};
        root.Children.Add(suggestions);
        CancellationTokenSource? load=null;
        bool applying=false,manualGiven=false,manualFamily=false,updatingNames=false;
        void AcceptSuggestion()
        {
            if(suggestions.SelectedItem is not string value)return;
            applying=true;_tag.Text=value;applying=false;
            suggestions.Visibility=Visibility.Collapsed;_tag.Focus();_tag.CaretIndex=_tag.Text.Length;
        }
        suggestions.PreviewMouseLeftButtonUp+=(_,_)=>AcceptSuggestion();
        _given.TextChanged+=(_,_)=>{if(!updatingNames)manualGiven=true;};
        _family.TextChanged+=(_,_)=>{if(!updatingNames)manualFamily=true;};
        _tag.TextChanged+=async (_,_)=>
        {
            var words=TagName.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            updatingNames=true;
            if(!manualGiven)_given.Text=words.Length>1?string.Join(" ",words.Take(words.Length-1)):words.FirstOrDefault()??"";
            if(!manualFamily)_family.Text=words.Length>1?words[^1]:"";
            updatingNames=false;
            load?.Cancel();load?.Dispose();load=null;
            suggestions.Visibility=Visibility.Collapsed;
            if(applying||TagName.Length==0)return;
            var current=load=new CancellationTokenSource();var token=current.Token;var query=TagName;
            try
            {
                await Task.Delay(150,token);
                var result=await Task.Run(()=>new ImageTagRepository(database).SuggestExistingTags(query,8,token),token);
                if(token.IsCancellationRequested||query!=TagName)return;
                suggestions.ItemsSource=result;suggestions.SelectedIndex=0;
                suggestions.Visibility=result.Count>0?Visibility.Visible:Visibility.Collapsed;
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.NameSuggestions",ex);}
        };
        _tag.PreviewKeyDown+=(_,e)=>
        {
            if(suggestions.Visibility!=Visibility.Visible)return;
            if(e.Key==System.Windows.Input.Key.Down){suggestions.SelectedIndex=Math.Min(suggestions.Items.Count-1,suggestions.SelectedIndex+1);e.Handled=true;}
            else if(e.Key==System.Windows.Input.Key.Up){suggestions.SelectedIndex=Math.Max(0,suggestions.SelectedIndex-1);e.Handled=true;}
            else if(e.Key==System.Windows.Input.Key.Enter){AcceptSuggestion();e.Handled=true;}
            else if(e.Key==System.Windows.Input.Key.Escape){suggestions.Visibility=Visibility.Collapsed;e.Handled=true;}
        };
        Closed+=(_,_)=>{load?.Cancel();load?.Dispose();};
        Field("Vorname",_given);
        Field("Nachname",_family);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        var ok=new Button{Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65,IsEnabled=false};
        ok.Click+=(_,_)=>{if(TagName.Length>0)DialogResult=true;};
        _tag.TextChanged+=(_,_)=>ok.IsEnabled=TagName.Length>0;
        actions.Children.Add(ok);root.Children.Add(actions);
        Loaded+=(_,_)=>_tag.Focus();
    }
}
