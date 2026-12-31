using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;
using static PCasa.AvaloniaPrototype.Ui;

namespace PCasa.AvaloniaPrototype;

internal sealed class MainWindow : Window
{
    private sealed record Item(string Name, string Folder, byte[]? Preview, int Width, int Height,
        long Size = 0, bool Tagged = false, bool Gps = false, bool Favorite = false);
    private sealed record Folder(long Id, string Name, string Path, int Count);
    private sealed record BackupData(DatabaseMaintenance.BackupPreview Session,
        IReadOnlyList<MonitoredFolder> Roots, IReadOnlyList<PhotoFolderSummary> Folders,
        HashSet<long> Favorites, int Tier);
    private readonly TreeView _tree = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly WrapPanel _tiles = new();
    private readonly Grid _center = new();
    private readonly Grid _gallery = new() { RowDefinitions=new RowDefinitions("38,*") };
    private readonly StackPanel _info = new() { Spacing = 7 };
    private readonly TextBlock _heading = Text("Standardtexturen", 16, true);
    private readonly TextBlock _status = Text("UI-Prototyp · nur lesend", 11, color:B("MutedText"));
    private readonly TextBlock _count = Text("", 11);
    private readonly TextBox _search = new() { Watermark = "Dateiname auf dieser Seite", Width = 190 };
    private readonly Slider _size = new() { Minimum = 100, Maximum = 255, Value = 152, Width = 125 };
    private readonly List<Bitmap> _bitmaps = [];
    private readonly List<(Item Item,Bitmap? Bitmap)> _items = [];
    private readonly Dictionary<Item,Border> _frames = [];
    private readonly CancellationTokenSource _lifetime = new();
    private BackupData? _backup;
    private Folder? _folder;
    private int _page, _selected;
    private const int PageSize = 80;
    private bool _busy, _viewer, _closed;
    private Button? _prevPage, _nextPage;
    private Border? _sidebar;

    public MainWindow()
    {
        Title = "PCasa – Avalonia-Prototyp";
        Width = 1450; Height = 880; MinWidth = 1000; MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var layout = new Grid { RowDefinitions = new RowDefinitions("32,41,*,34") };
        var menu = new Menu { Background = B("Top") };
        var file = new MenuItem { Header = "Datei" };
        var backup = new MenuItem { Header = "PCasa-Sicherung öffnen …" };
        backup.Click += async (_,_) => await OpenBackup();
        var textures = new MenuItem { Header = "Beispieldaten" };
        textures.Click += (_,_) => { if (!_busy) LoadDemo(); };
        file.Items.Add(backup); file.Items.Add(textures);
        var options = new MenuItem { Header = "Optionen" };
        var prompts = new MenuItem { Header = "Prompt-Editor" };
        prompts.Click += (_,_) => new PromptWindow().ShowDialog(this);
        options.Items.Add(prompts);
        menu.Items.Add(file); menu.Items.Add(options);
        Put(layout, menu, 0);

        var tool = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(7,3) };
        Put(tool, Row(Button("◀ Galerie", ShowGallery), Button("▷", null, "Diashow – noch nicht portiert"),
            Button("Sicherung öffnen", async () => await OpenBackup())), 0);
        var search = Row(Text("WAS?",11), Button("Tags"), Text("Name",12,true), Text("WO?",11),
            Text("Ordner",12,true), _search, Button("×", () => _search.Text = ""));
        search.HorizontalAlignment = HorizontalAlignment.Right;
        Put(tool, search, 0, 1);
        Put(tool, Row(Button("−", () => _size.Value = Math.Max(_size.Minimum,_size.Value-15)),
            _size, Button("+", () => _size.Value = Math.Min(_size.Maximum,_size.Value+15))), 0,2);
        _search.TextChanged += (_,_) => { if (!_viewer) RenderTiles(); };
        _size.PropertyChanged += (_,e) => { if (e.Property == Slider.ValueProperty && !_viewer) RenderTiles(); };
        Put(layout, new Border { Background=B("Top"), Child=tool, BorderBrush=B("Divider"),
            BorderThickness=new Thickness(0,1,0,1) }, 1);

        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("250,5,*,5,270") };
        var treeLayout = new Grid { RowDefinitions = new RowDefinitions("32,*") };
        var treeHeader = Row(Text("Ordner",16,true), Button("▤", () => ExpandRoots(true), "Ordner aufklappen"),
            Button("▥", () => ExpandRoots(false), "Ordner zuklappen"), Button("▰", async () => await OpenBackup(),"Sicherung öffnen"));
        Put(treeLayout, treeHeader, 0); Put(treeLayout, _tree,1);
        Put(content, Panel(treeLayout,padding:5),0);
        Put(content, new GridSplitter { ResizeDirection=GridResizeDirection.Columns, Background=B("Divider") },0,1);
        Put(_gallery,Panel(_heading,"PanelAlt",6),0);
        Put(_gallery,Scroll(_tiles),1);
        var gallerySurface = new Border { Background=B("Window"), Child=_center };
        Put(content, gallerySurface,0,2);
        Put(content, new GridSplitter { ResizeDirection=GridResizeDirection.Columns, Background=B("Divider") },0,3);
        var tabs = new TabControl { SelectedIndex=0 };
        tabs.Items.Add(new TabItem { Header="Bildinfo", Content=Scroll(_info) });
        tabs.Items.Add(new TabItem { Header="Datum bearbeiten", Content=Column(Text("Nur lesender Prototyp.",11),new TextBox { IsEnabled=false, Watermark="Aufnahmedatum" }) });
        tabs.Items.Add(new TabItem { Header="Dateinamen bearbeiten", Content=Column(Text("Nur lesender Prototyp.",11),new TextBox { IsEnabled=false, Watermark="Dateiname" }) });
        var side = new Grid { RowDefinitions = new RowDefinitions("32,*") };
        Put(side, Text("Bildinformationen",16,true),0); Put(side,tabs,1);
        _sidebar = Panel(side);
        Put(content, _sidebar,0,4); Put(layout,content,2);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin=new Thickness(8,3) };
        _prevPage = Button("‹", async () => await Page(-1), "Vorherige Seite");
        _nextPage = Button("›", async () => await Page(1), "Nächste Seite");
        Put(footer,_status,0); Put(footer,Row(_prevPage,_count,_nextPage),0,1);
        Put(footer,Row(Button("KI", () => new PromptWindow().ShowDialog(this)),
            Button("Bildinfo", () => _sidebar.IsVisible = !_sidebar.IsVisible)),0,2);
        Put(layout, new Border { Background=B("Top"), Child=footer },3);
        Content = layout;
        _tree.SelectionChanged += async (_,_) =>
        {
            if (_busy || _tree.SelectedItem is not TreeViewItem { Tag: Folder folder } || _backup is null) return;
            _folder = folder; _page=0; await LoadPage();
        };
        Closed += (_,_) => { _closed=true; _lifetime.Cancel(); if (!_busy) CleanUp(); };
        LoadDemo();
    }

    private void ExpandRoots(bool expanded)
    {
        foreach (var root in _tree.Items.OfType<TreeViewItem>()) root.IsExpanded = expanded;
    }
    private void CleanUp()
    {
        ClearItems(); _backup?.Session.Dispose(); _backup=null;
    }
    private void ClearItems()
    {
        _tiles.Children.Clear(); _center.Children.Clear();
        foreach (var b in _bitmaps) b.Dispose();
        _bitmaps.Clear(); _items.Clear(); _frames.Clear();
    }
    private void LoadDemo()
    {
        _backup?.Session.Dispose(); _backup=null; _folder=null; _page=0;
        _tree.Items.Clear();
        var root = new TreeViewItem { Header="PCasa – Beispielmaterial", IsExpanded=true };
        root.Items.Add(new TreeViewItem { Header="Standardtexturen" });
        _tree.Items.Add(root);
        var items = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory,"Demo"),"*.jpg")
            .OrderBy(path=>Path.GetFileName(path)).Select(path => new Item(Path.GetFileName(path),"Standardtexturen",
                File.ReadAllBytes(path),0,0,new FileInfo(path).Length)).ToArray();
        _heading.Text="Standardtexturen";
        _status.Text="Beispieltexturen aus PCasa · Sicherung über Datei öffnen";
        SetItems(items);
    }
    private async Task OpenBackup()
    {
        if (_busy) return;
        try
        {
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title="PCasa-Sicherung öffnen (nur lesend)", AllowMultiple=false,
                FileTypeFilter=[new FilePickerFileType("PCasa-Sicherung (*.zip)") { Patterns=["*.zip"] }]
            });
            if (selected.Count == 0) return;
            var path = selected[0].TryGetLocalPath();
            if (path is null) throw new IOException("Die Sicherung muss als lokale Datei erreichbar sein.");
            _busy=true; _status.Text="Sicherung wird geprüft und Katalog isoliert geöffnet …";
            var data = await Task.Run(() => ReadBackup(path,_lifetime.Token));
            if (_closed) { data.Session.Dispose(); return; }
            ApplyBackup(data);
            _status.Text=$"Sicherung: {data.Folders.Sum(f=>(long)f.ImageCount):N0} Bilder · schreibgeschützt";
            _busy=false;
            await LoadPage();
        }
        catch (Exception ex) { if (!_closed) _status.Text="Sicherung konnte nicht geöffnet werden: "+ex.Message; }
        finally { _busy=false; if (_closed) CleanUp(); }
    }
    private static BackupData ReadBackup(string path,CancellationToken token)
    {
        var session = new DatabaseMaintenance.BackupPreview(path,token);
        try
        {
            return new BackupData(session,new FolderRepository(session.Catalog).GetAll(),
                new ImageCatalogRepository(session.Catalog).GetPhotoFolders(),
                new FavoriteRepository(session.Catalog).ReadIds(),
                new BrowseThumbnailProfileRepository(session.Catalog).Get().LargestTier);
        }
        catch { session.Dispose(); throw; }
    }

    private void ApplyBackup(BackupData data)
    {
        _backup?.Session.Dispose(); _backup=data;
        BuildTree(data);
        _folder=data.Folders.Select(ToFolder).FirstOrDefault(); _page=0;
    }

    // Same production preview pipeline, called by the headless test without
    // opening an OS picker or relying on a private user archive.
    internal void LoadBackupForCapture(string path)
    {
        _busy=true;
        try
        {
            var data=ReadBackup(path,CancellationToken.None);
            ApplyBackup(data);
            if(_folder is null)throw new InvalidDataException("Test catalog has no folder.");
            var items=ReadPage(data,_folder,0,CancellationToken.None);
            if(items.Length<1 || items.Any(item=>item.Preview is null))
                throw new InvalidDataException("Backup preview lost catalog images or preview bytes.");
            _heading.Text=_folder.Name;
            _status.Text="Test-Sicherung · nur lesend";
            SetItems(items);
        }
        finally { _busy=false; }
    }

    private static Folder ToFolder(PhotoFolderSummary f) => new(f.Id,f.DisplayName,f.LocalPath,f.ImageCount);

    private void BuildTree(BackupData data)
    {
        _tree.Items.Clear();
        foreach (var root in data.Roots)
        {
            var rootNode = new TreeViewItem { Header=Text(root.LocalPath,12,true), IsExpanded=true };
            var nodes = new Dictionary<string,TreeViewItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in data.Folders.Where(f=>f.MonitoredFolderId==root.Id))
            {
                // Stored Windows paths are labels on macOS, not local file paths.
                var path=f.LocalPath.Replace('\\','/').TrimEnd('/');
                var rootPath=root.LocalPath.Replace('\\','/').TrimEnd('/');
                var relative=path.StartsWith(rootPath+"/",StringComparison.OrdinalIgnoreCase)
                    ? path[(rootPath.Length+1)..] : path.Equals(rootPath,StringComparison.OrdinalIgnoreCase) ? "" : f.DisplayName;
                var parent=rootNode; var prefix="";
                foreach (var segment in relative.Split('/',StringSplitOptions.RemoveEmptyEntries))
                {
                    prefix+="/"+segment;
                    if (!nodes.TryGetValue(prefix,out var next))
                    {
                        next=new TreeViewItem { Header=Text(segment), IsExpanded=false };
                        nodes.Add(prefix,next); parent.Items.Add(next);
                    }
                    parent=next;
                }
                parent.Tag=ToFolder(f); parent.Header=Text((relative.Length==0?root.LocalPath:f.DisplayName)+$" ({f.ImageCount:N0})");
                ToolTip.SetTip(parent,f.LocalPath);
            }
            _tree.Items.Add(rootNode);
        }
    }

    private async Task Page(int delta)
    {
        if (_backup is null || _folder is null || _busy) return;
        var next = _page + delta;
        if(next<0 || next*PageSize>=_folder.Count)return;
        _page=next; await LoadPage();
    }

    private async Task LoadPage()
    {
        if (_busy || _backup is null) return;
        if (_folder is null) { _heading.Text="Keine Bilder in der Sicherung"; SetItems([]); return; }
        var data=_backup; var folder=_folder; var page=_page;
        _busy=true;
        try
        {
            _heading.Text=folder.Name;
            _status.Text="Gesicherte Vorschaubilder werden gelesen …";
            var items=await Task.Run(() => ReadPage(data,folder,page,_lifetime.Token));
            if (_closed) return;
            SetItems(items);
            _status.Text=$"Sicherung · {folder.Path} · nur lesend";
        }
        catch(Exception ex) { if(!_closed) _status.Text="Vorschau konnte nicht gelesen werden: "+ex.Message; }
        finally { _busy=false; if(_closed)CleanUp(); }
    }
    private static Item[] ReadPage(BackupData data, Folder folder, int page, CancellationToken token)
    {
        var catalog=new ImageCatalogRepository(data.Session.Catalog);
        var rows=catalog.GetImagesPage(folder.Id,page*PageSize,PageSize);
        var cache=new BrowseCacheRepository(data.Session.Catalog);
        var index=cache.GetPresentationEntries(data.Tier,rows.Select(r=>r.Id).ToArray(),token)
            .ToDictionary(r=>r.ImageId);
        using var pack=new PackedThumbnailBytes(data.Session.CacheRoot);
        return rows.Select(row =>
        {
            token.ThrowIfCancellationRequested();
            index.TryGetValue(row.Id,out var entry);
            byte[]? bytes=null;
            bool Valid(BrowseThumbnailIndexEntry candidate) => candidate.ByteOffset>=0 &&
                candidate.ByteLength is >0 and <=32*1024*1024 &&
                data.Session.PreparePack(candidate.PackFile,token);
            if(entry is not null)
            {
                if(Valid(entry)) bytes=pack.Load(entry,token);
                if(bytes is null) bytes=data.Session.ReadLegacyPreview(entry.LegacyThumbnailPath,token);
                if(bytes is null)
                    foreach(var fallback in cache.GetInactiveFallbacks(entry,token))
                        if(Valid(fallback) && (bytes=pack.Load(fallback,token)) is not null)break;
            }
            bytes ??= data.Session.ReadLegacyPreview(row.ThumbnailPath,token);
            return new Item(row.FileName,folder.Path,bytes,row.Width,row.Height,entry?.FileSize??0,
                entry?.HasTags??false,entry?.HasGps??false,data.Favorites.Contains(row.Id));
        }).ToArray();
    }
    private void SetItems(IEnumerable<Item> items)
    {
        ClearItems();
        foreach(var item in items)
        {
            Bitmap? bitmap=null;
            if(item.Preview is { } bytes)
            {
                try { using var stream=new MemoryStream(bytes,false); bitmap=new Bitmap(stream); _bitmaps.Add(bitmap); }
                catch { /* Missing/unsupported image remains visibly unavailable. */ }
            }
            _items.Add((item,bitmap));
        }
        _selected=0; ShowGallery(); UpdateInfo();
        _prevPage!.IsEnabled=_page>0;
        _nextPage!.IsEnabled=_folder is {} f && (_page+1)*PageSize<f.Count;
        _count.Text=_folder is {} folder ? $"{_page*PageSize+(_items.Count>0?1:0)}–{_page*PageSize+_items.Count} / {folder.Count:N0}" : $"{_items.Count} Bilder";
    }

    private void RenderTiles()
    {
        if(_viewer)return;
        _tiles.Children.Clear(); _frames.Clear();
        foreach(var (item,bitmap) in _items)
        {
            if (!item.Name.Contains(_search.Text??"",StringComparison.OrdinalIgnoreCase))continue;
            var width=_size.Value;
            var picture=new Border { Background=B("Top"), Height=width*.69, CornerRadius=new CornerRadius(3),
                BoxShadow=BoxShadows.Parse("0 2 5 0 #70000000"), ClipToBounds=true,
                Child=bitmap is null ? Text("Keine Vorschau",11,color:B("MutedText"))
                    : new Image { Source=bitmap,Stretch=Stretch.Uniform } };
            var name=Text((item.Favorite?"★ ":"")+item.Name,11);
            var card=new Border { Width=width, Margin=new Thickness(5), Padding=new Thickness(3),
                CornerRadius=new CornerRadius(4), BorderThickness=new Thickness(2),
                BorderBrush=Brushes.Transparent, Child=Column(picture,name) };
            _frames[item]=card;
            card.PointerPressed += (_,e) =>
            {
                if(!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)return;
                _selected=_items.FindIndex(pair=>ReferenceEquals(pair.Item,item));
                SelectFrame(); UpdateInfo();
                if(e.ClickCount==2)ShowSelectedImage();
            };
            _tiles.Children.Add(card);
        }
        SelectFrame();
    }
    private void SelectFrame()
    {
        var selected=_items.ElementAtOrDefault(_selected).Item;
        foreach(var (item,frame) in _frames)
        {
            bool active=ReferenceEquals(item,selected);
            frame.BorderBrush=active?B("Accent"):Brushes.Transparent;
            frame.Background=active?B("Selection"):Brushes.Transparent;
        }
    }
    private void UpdateInfo()
    {
        _info.Children.Clear();
        if(_items.Count==0)return;
        var (item,bitmap)=_items[_selected];
        void Line(string caption,string value)
        {
            var text=Text(caption+": "+value);
            text.TextWrapping=TextWrapping.Wrap; _info.Children.Add(text);
        }
        Line("Name",item.Name); Line("Ordner",item.Folder);
        Line("Größe",item.Size>0?$"{item.Size/1048576d:N2} MB":"–");
        Line("Abmessungen",item.Width>0?$"{item.Width} × {item.Height}":
            bitmap is not null?$"{bitmap.PixelSize.Width} × {bitmap.PixelSize.Height}":"–");
        Line("GPS",item.Gps?"Vorhanden":"–"); Line("Tags",item.Tagged?"Vorhanden":"–");
    }

    private void ShowGallery()
    {
        _viewer=false; _center.Children.Clear();
        _center.Children.Add(_gallery); RenderTiles();
    }

    public void ShowSelectedImage()
    {
        if(_items.Count==0)return;
        _viewer=true; _center.Children.Clear();
        var (item,bitmap)=_items[_selected];
        var grid=new Grid { ColumnDefinitions=new ColumnDefinitions("242,*"), RowDefinitions=new RowDefinitions("*,34") };
        var quick=new TabControl { SelectedIndex=0 };
        var tools=new WrapPanel();
        foreach(var label in new[]{"Zuschneiden","Begradigen","Auf gut Glück!","Kontrast (automatisch)","Farbe (automatisch)"})
        {
            var button=Button(label); button.Margin=new Thickness(2); tools.Children.Add(button);
        }
        tools.Children.Add(Button("✦ KI",()=>new PromptWindow().ShowDialog(this)));
        var external=Column(Text("Externe Programme",10,color:B("MutedText")),new Border { Height=1,Background=B("Divider") },
            Text("Nur visuelle Vorschau",11,color:B("MutedText")));
        quick.Items.Add(new TabItem { Header="Schnell",Content=Column(tools,external) });
        foreach(var caption in new[]{"Licht","Farbe","Details"})
            quick.Items.Add(new TabItem { Header=caption,Content=Text("Noch nicht portiert",11) });
        Put(grid,Panel(quick),0);
        Control photo=bitmap is null?Text("Keine gesicherte Vorschau",14):new Image { Source=bitmap,Stretch=Stretch.Uniform,
            Margin=new Thickness(15) };
        var background=new Border { Background=Brushes.Black,Child=photo };
        Put(grid,background,0,1);
        Put(grid,Row(Button("‹",()=>MoveImage(-1)),Button("Galerie",ShowGallery),Button("›",()=>MoveImage(1)),
            Text(item.Name,12,true),Text(_backup is null?"Beispiel":"Gesicherte Vorschau",11,color:B("MutedText"))),1,1);
        _center.Children.Add(grid); UpdateInfo();
    }
    private void MoveImage(int delta)
    {
        _selected=Math.Clamp(_selected+delta,0,Math.Max(0,_items.Count-1)); ShowSelectedImage();
    }
}
