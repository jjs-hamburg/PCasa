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
        if (_shutdownStarted) return;
        var dialog = new GalleryPersonFilterWindow(_database, _personFilterIds,
            _appearance.PersonIndexByFamilyName) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _appearance.PersonIndexByFamilyName = dialog.ByFamilyName;
        _personFilterIds.Clear();
        _personFilterIds.UnionWith(dialog.Selection);
        await ChangeGalleryAttributeFilterAsync(_personFilterIds.Count == 0 ? "None" : "People",
            false, force: true);
    }
}

// One bounded page of people/crops at a time. Letter and page switches
// never change the draft selection. Only OK applies it to the gallery.
internal sealed class GalleryPersonFilterWindow : Window
{
    private readonly LocalDatabase _database;
    private readonly HashSet<long> _selection;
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
    public bool ByFamilyName { get; private set; }
    public IReadOnlyCollection<long> Selection => _selection;

    public GalleryPersonFilterWindow(LocalDatabase database,IEnumerable<long> selected,bool byFamily)
    {
        _database=database;
        _selection=selected.ToHashSet();
        ByFamilyName=byFamily;
        Title=UiLanguage.T("Personen");
        Width=690;Height=740;MinWidth=520;MinHeight=450;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel { Margin=new Thickness(10) };
        Content=root;
        var header=new StackPanel();
        DockPanel.SetDock(header,Dock.Top);
        root.Children.Add(header);
        var order=new StackPanel { Orientation=Orientation.Horizontal, Margin=new Thickness(0,0,0,6) };
        var first=new RadioButton { Content=UiLanguage.T("Vorname"),GroupName="FaceNameOrder",IsChecked=!byFamily,Margin=new Thickness(0,0,12,0) };
        var last=new RadioButton { Content=UiLanguage.T("Nachname"),GroupName="FaceNameOrder",IsChecked=byFamily };
        order.Children.Add(first);order.Children.Add(last);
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
            SyncCount();
        };
        var cancel=new Button { Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0) };
        var ok=new Button { Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65 };
        ok.Click+=(_,_)=>DialogResult=true;
        actions.Children.Add(clear);actions.Children.Add(cancel);actions.Children.Add(ok);
        var nav=new StackPanel { Orientation=Orientation.Horizontal };
        nav.Children.Add(_previous);nav.Children.Add(_page);nav.Children.Add(_next);nav.Children.Add(_count);
        footer.Children.Add(nav);
        _page.Margin=new Thickness(7,0,7,0);_count.Margin=new Thickness(8,0,0,0);
        _previous.Click+=async (_,_)=>{_offset=Math.Max(0,_offset-FacePersonFilter.PageSize);await LoadPageAsync();};
        _next.Click+=async (_,_)=>{_offset+=FacePersonFilter.PageSize;await LoadPageAsync();};
        root.Children.Add(_tiles);
        DrawAlphabet();
        SyncCount();SyncNav();
        Loaded+=async (_,_)=>await ReloadLettersAsync();
        Closed+=(_,_)=>{_closed=true;_load?.Cancel();_load?.Dispose();_load=null;};
    }

    private CancellationToken NewLoad()
    {
        _load?.Cancel();_load?.Dispose();
        _load=new CancellationTokenSource();
        return _load.Token;
    }

    private async Task ReloadLettersAsync()
    {
        if(_closed)return;
        var token=NewLoad();var sort=ByFamilyName;
        try
        {
            var letters=await Task.Run(()=>new FacePersonFilter(_database).Letters(sort,token),token);
            if(token.IsCancellationRequested||_closed)return;
            _letters.Clear();
            foreach(var pair in letters)_letters.Add(pair.Key,pair.Value);
            if(_letter is null||!_letters.ContainsKey(_letter))
                _letter="ABCDEFGHIJKLMNOPQRSTUVWXYZ?#".Select(c=>c.ToString()).FirstOrDefault(_letters.ContainsKey);
            _offset=0;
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
                var people=new FacePersonFilter(_database).Page(letter,sort,offset,token);
                var cache=new BrowseCacheRepository(_database);
                var tiers=new BrowseThumbnailProfileRepository(_database).Get().Tiers.OrderByDescending(x=>x).ToArray();
                using var reader=new PackedThumbnailReader(cache);
                var result=new List<(FacePersonFilter.Tile Person,BitmapSource? Crop)>();
                foreach(var person in people)
                {
                    token.ThrowIfCancellationRequested();
                    BitmapSource? crop=null;
                    try
                    {
                        foreach(var tier in tiers)
                        {
                            var entry=cache.GetIndexEntry(tier,person.ImageId);
                            if(entry is null)continue;
                            var bitmap=reader.Load(entry,token);
                            if(bitmap is null)continue;
                            int x=Math.Clamp((int)(person.X*bitmap.PixelWidth),0,bitmap.PixelWidth-1);
                            int y=Math.Clamp((int)(person.Y*bitmap.PixelHeight),0,bitmap.PixelHeight-1);
                            int w=Math.Clamp((int)Math.Ceiling(person.Width*bitmap.PixelWidth),1,bitmap.PixelWidth-x);
                            int h=Math.Clamp((int)Math.Ceiling(person.Height*bitmap.PixelHeight),1,bitmap.PixelHeight-y);
                            var cropped=new CroppedBitmap(bitmap,new Int32Rect(x,y,w,h));
                            cropped.Freeze();crop=cropped;break;
                        }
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
                tile.Checked+=(_,_)=>{_selection.Add(person.PersonId);SyncCount();};
                tile.Unchecked+=(_,_)=>{_selection.Remove(person.PersonId);SyncCount();};
                _tiles.Children.Add(tile);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.FilterPage",ex);}
    }
}
