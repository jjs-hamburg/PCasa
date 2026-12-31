using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PCasa.App.Models;
using PCasa.App.Services;
using static PCasa.AvaloniaPrototype.Ui;

namespace PCasa.AvaloniaPrototype;

internal sealed class MainWindow : Window
{
    private readonly SourceUi _ui=new();
    private readonly GallerySurface _gallery=new();
    private readonly ScrollViewer _scroll=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Hidden};
    private readonly TreeView _tree;
    private readonly GalleryScrollControl _galleryScroll;
    private readonly Grid _galleryHost=new(){ColumnDefinitions=new ColumnDefinitions("*,22")};
    private readonly List<FolderPreviewImage> _folderPreviews=[];
    private readonly Grid _workspace=new(){ColumnDefinitions=new ColumnDefinitions("250,5,*,0,0")};
    private readonly Grid _center=new(){RowDefinitions=new RowDefinitions("Auto,*")};
    private readonly Grid _left=new(),_sideContent=new();
    private readonly Control _top,_viewerToolbar,_folderPanel,_editor,_galleryNavigation,_sidebar,_tags,_gps;
    private readonly Border _photoSurface=new(){Background=Brushes.Black,ClipToBounds=true};
    private readonly Image _photo=new(){Stretch=Stretch.Uniform};
    private readonly StackPanel _info=new(){Spacing=7};
    private readonly TextBlock _status,_selection,_title;
    private readonly Slider _size,_spacing;
    private readonly TextBox _search;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly Dictionary<long,TreeViewItem> _folderNodes=[];
    private readonly Dictionary<long,PhotoFolderSummary> _folders=[];
    private readonly List<BrowseThumbnailIndexEntry> _demo=[];
    private readonly Dictionary<long,byte[]?> _demoBytes=[];
    private readonly HashSet<string> _wired=[];
    private LiveCatalog? _catalog;
    private Bitmap? _viewerBitmap;
    private CancellationTokenSource? _viewerLoad;
    private BrowseThumbnailIndexEntry? _selected;
    private bool _busy,_viewer,_closed,_leftVisible=true,_flat;
    private string? _sidebarMode;
    private GallerySortOptions _sort=GallerySortOptions.Default;
    private Func<BrowseThumbnailIndexEntry,bool>? _attribute;
    private long? _focusFolder;
    private double _galleryOffset;
    private IReadOnlyList<BrowseThumbnailIndexEntry> _rows=[];

    public MainWindow(bool demoOnly=false)
    {
        Title="PCasa – Avalonia (nur lesend)";Width=1500;Height=920;MinWidth=1000;MinHeight=650;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;SystemDecorations=SystemDecorations.BorderOnly;
        var root=new Grid{RowDefinitions=new RowDefinitions("34,Auto,Auto,*,34")};
        var caption=(DockPanel)_ui.Build(_ui.Node("WorkspaceNewButton").Parent!.Parent!);
        var captionText=caption.Children.OfType<StackPanel>().Last().Children.OfType<TextBlock>().Last();captionText.Text=Title;
        caption.Children.OfType<StackPanel>().Last().PointerPressed+=(_,e)=>{if(e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)BeginMoveDrag(e);};
        Put(root,caption,0);
        var originalMain=_ui.Node("MainLayout");
        _top=_ui.Build(originalMain.Elements().Single(e=>e.Name.LocalName=="Grid"&&(string?)e.Attribute("Grid.Row")=="0"));Put(root,_top,1);
        var menu=_ui.Get<Menu>("MainMenu");var file=(MenuItem)menu.Items[0]!;
        var open=new MenuItem{Header="PCasa-Datenverzeichnis öffnen (nur lesend) …"};open.Click+=async(_,_)=>await PickCatalog();file.Items.Insert(0,open);
        var demo=new MenuItem{Header="Beispieldaten"};demo.Click+=(_,_)=>{if(!_busy)LoadDemo();};file.Items.Insert(1,demo);
        _viewerToolbar=_ui.Build(originalMain.Elements().Single(e=>e.Name.LocalName=="Border"&&(string?)e.Attribute("Grid.Row")=="1"));Put(root,_viewerToolbar,2);_viewerToolbar.IsVisible=false;
        _ui.Get<Grid>("ViewerToolbar").IsVisible=true;_ui.Get<StackPanel>("PhotoZoomToolbar").IsVisible=true;
        _title=_ui.Get<TextBlock>("ViewerToolbarImageTitle");

        // The same left shell changes between the actual folder and edit panes.
        _folderPanel=_ui.Create("FolderTreePanel");_tree=_ui.Get<TreeView>("FoldersTree");
        _editor=_ui.Create("ViewerEditingPanel");_editor.IsVisible=false;
        _left.Children.Add(_folderPanel);_left.Children.Add(_editor);
        Put(_workspace,new Border{Background=B("Panel"),Child=_left},0,0);
        Put(_workspace,new GridSplitter{Width=5,ResizeDirection=GridResizeDirection.Columns,Background=B("Divider")},0,1);
        _galleryNavigation=_ui.Create("GalleryNavigationBar");Put(_center,_galleryNavigation,0);
        _selection=_ui.Get<TextBlock>("SelectionText");_scroll.Content=_gallery;_scroll.Classes.Add("gallery-scroll");
        _gallery.VerticalAlignment=VerticalAlignment.Top;
        _folderPanel.SizeChanged+=(_,_)=>{LayoutFolderHeader();LayoutToolbar();};
        _galleryScroll=new GalleryScrollControl(_scroll,_gallery);Put(_galleryHost,_scroll,0);Put(_galleryHost,_galleryScroll,0,1);Put(_center,_galleryHost,1);_photoSurface.Child=_photo;Put(_center,_photoSurface,1);_photoSurface.IsVisible=false;
        Put(_workspace,_center,0,2);
        Put(_workspace,new GridSplitter{Width=5,ResizeDirection=GridResizeDirection.Columns,Background=B("Divider")},0,3);
        var side=new Grid{RowDefinitions=new RowDefinitions("34,*"),Margin=new Thickness(10,0,10,12)};
        Put(side,_ui.Create("InfoSidebarHeader"),0);
        _tags=_ui.Create("TagSidebar");_gps=_ui.Create("GpsMapPanel");
        _sideContent.Children.Add(_tags);_sideContent.Children.Add(_gps);
        var tabs=BuildInfoTabs();_sideContent.Children.Add(tabs);tabs.Name="PrototypeInfoTabs";
        Put(side,_sideContent,1);_sidebar=new Border{Background=B("Panel"),Child=side,IsVisible=false};Put(_workspace,_sidebar,0,4);
        Put(root,_workspace,3);
        var footer=_ui.Build(originalMain.Elements().Single(e=>e.Name.LocalName=="Border"&&(string?)e.Attribute("Grid.Row")=="3"));Put(root,footer,4);
        _status=_ui.Get<TextBlock>("StatusText");_size=_ui.Get<Slider>("ThumbnailSizeSlider");_spacing=_ui.Get<Slider>("ThumbnailSpacingSlider");_search=_ui.Get<TextBox>("TagSearchBox");
        Content=root;
        InitializeEditor();
        // Geometry, text and command positions are read from the original XAML;
        // only the following non-mutating interactions receive implementations.
        Wire("WorkspaceMinimize_Click",()=>WindowState=WindowState.Minimized);
        Wire("WorkspaceMaximize_Click",()=>WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized);
        Wire("WorkspaceClose_Click",Close);Wire("FileExit_Click",Close);
        Wire("NewWorkspaceWindow_Click",()=>{var w=new MainWindow(demoOnly:true);w.Show();if(_catalog is {} catalog)w.ApplyCatalog(catalog);});
        Wire("BrowseFolderManager_Click",()=>_=PickCatalog());
        Wire("BrowseScanCurrentFolder_Click",()=>{if(_catalog is {} c)_=OpenCatalog(c.DatabasePath);});
        Wire("PromptLibrary_Click",()=>new PromptWindow().ShowDialog(this));
        Wire("PhotoViewerBack_Click",ShowGallery);Wire("PhotoViewerPrev_Click",()=>MoveImage(-1));Wire("PhotoViewerNext_Click",()=>MoveImage(1));
        Wire("EditCompareSingle_Click",ShowGallery);Wire("PhotoViewerFit_Click",()=>SetZoom(0));Wire("PhotoViewerActualSize_Click",()=>SetZoom(100));
        Wire("FolderExpandAll_Click",()=>Expand(true));Wire("FolderCollapseAll_Click",()=>Expand(false));
        Wire("FolderTreeToggle_Click",ToggleLeft);Wire("FolderSidebarToggle_Click",ToggleLeft);
        Wire("ClearTagSearch_Click",()=>_search.Text="");
        Wire("CloseSidebar_Click",()=>SetSidebar(null));
        _ui.Get<Button>("InfoSidebarButton").Click+=(_,_)=>SetSidebar(_sidebarMode=="Info"?null:"Info");
        _ui.Get<Button>("TagSidebarButton").Click+=(_,_)=>SetSidebar(_sidebarMode=="Tags"?null:"Tags");
        _ui.Get<Button>("GpsSidebarButton").Click+=(_,_)=>SetSidebar(_sidebarMode=="GPS"?null:"GPS");
        _wired.Add("SidebarMode_Click");_wired.Add("CycleSidebar_Click");
        _ui.Get<Button>("PreviousSidebarButton").Click+=(_,_)=>CycleSidebar(-1);
        _ui.Get<Button>("NextSidebarButton").Click+=(_,_)=>CycleSidebar(1);
        _ui.Get<Button>("GalleryNavigateGalleryStartButton").Click+=(_,_)=>ScrollTo(0);
        _ui.Get<Button>("GalleryNavigateGalleryEndButton").Click+=(_,_)=>ScrollTo(_gallery.Height);
        _ui.Get<Button>("GalleryNavigateFolderStartButton").Click+=(_,_)=>{if(_focusFolder is long id)ScrollTo(_gallery.FolderTop(id));};
        _ui.Get<Button>("GalleryNavigateFolderEndButton").Click+=(_,_)=>NavigateFolder(1,true);
        _ui.Get<Button>("GalleryNavigatePreviousFolderButton").Click+=(_,_)=>NavigateFolder(-1);
        _ui.Get<Button>("GalleryNavigateNextFolderButton").Click+=(_,_)=>NavigateFolder(1);
        foreach(var (name,field) in new[]{("GallerySortNameMenu",GallerySortField.Name),("GallerySortCapturedMenu",GallerySortField.Captured),("GallerySortCreatedMenu",GallerySortField.Created),("GallerySortModifiedMenu",GallerySortField.Modified),("GallerySortSizeMenu",GallerySortField.Size),("GallerySortDimensionsMenu",GallerySortField.Dimensions)})
            _ui.Get<MenuItem>(name).Click+=(_,_)=>{_sort=_sort with {Field=field};_ui.Get<TextBlock>("GallerySortSelectedFieldLabel").Text=_ui.Get<MenuItem>(name).Header?.ToString();ApplyFilter();};
        _ui.Get<Button>("GallerySortDirectionButton").Click+=(_,_)=>{_sort=_sort with{Descending=!_sort.Descending};ApplyFilter();};
        Filter("GalleryAttributeAllMediaMenu",null);Filter("GalleryAttributePhotosMenu",e=>!VideoFormats.IsVideo(e.FileName));Filter("GalleryAttributeVideoMenu",e=>VideoFormats.IsVideo(e.FileName));Filter("GalleryAttributeGpsMenu",e=>e.HasGps);Filter("GalleryAttributeTagsMenu",e=>e.HasTags);Filter("GalleryAttributeRawMenu",e=>e.IsRaw);Filter("GalleryAttributeRawDevelopedMenu",e=>e.IsRaw&&e.IsRawDeveloped);Filter("GalleryAttributeRawUndevelopedMenu",e=>e.IsRaw&&!e.IsRawDeveloped);Filter("GalleryAttributePanoramaSourceMenu",e=>e.IsPanoramaSource);Filter("GalleryAttributePanoramaResultMenu",e=>e.IsPanoramaResult);Filter("GalleryAttributeImportErrorMenu",e=>e.HasImportError);
        _ui.Get<Button>("GalleryAttributeFilterClearButton").Click+=(_,_)=>{_attribute=null;_ui.Get<TextBlock>("GalleryAttributeFilterLabel").Text="Filter";ApplyFilter();};
        _ui.Get<Button>("GalleryAttributeFilterInvertButton").Click+=(_,_)=>{if(_attribute is {} predicate){_attribute=e=>!predicate(e);ApplyFilter();}};
        _ui.Get<RadioButton>("FolderTreeViewRadio").IsChecked=true;
        _ui.Get<RadioButton>("FolderTreeViewRadio").IsCheckedChanged+=(_,_)=>{if(_ui.Get<RadioButton>("FolderTreeViewRadio").IsChecked==true){_flat=false;BuildTree();}};
        _ui.Get<RadioButton>("FolderFlatViewRadio").IsCheckedChanged+=(_,_)=>{if(_ui.Get<RadioButton>("FolderFlatViewRadio").IsChecked==true){_flat=true;BuildTree();}};
        _ui.Get<RadioButton>("SearchFileNameMode").IsChecked=true; // only the name filter is functional in this test
        _search.TextChanged+=(_,_)=>{_ui.Get<Button>("ClearTagSearchButton").IsVisible=!string.IsNullOrEmpty(_search.Text);ApplyFilter();};
        _ui.Get<ToggleButton>("InvertFilterToggle").IsCheckedChanged+=(_,_)=>ApplyFilter();
        _tree.SelectionChanged+=(_,_)=>{if(_tree.SelectedItem is TreeViewItem{Tag:long id}){_focusFolder=id;ShowGallery();ScrollTo(_gallery.FolderTop(id));}};
        _size.PropertyChanged+=(_,e)=>{if(e.Property==RangeBase.ValueProperty)_gallery.SetGeometry(_size.Value,_spacing.Value);};
        _spacing.PropertyChanged+=(_,e)=>{if(e.Property==RangeBase.ValueProperty)_gallery.SetGeometry(_size.Value,_spacing.Value);};
        _scroll.ScrollChanged+=(_,_)=>UpdateViewport();_scroll.SizeChanged+=(_,_)=>UpdateViewport();
        _gallery.Picked+=(entry,openImage)=>{Select(entry);if(openImage)ShowSelectedImage();};_gallery.PreviewError+=error=>_status.Text="Vorschau nicht lesbar: "+error;
        _ui.Get<Slider>("PhotoZoomSlider").PropertyChanged+=(_,e)=>{if(e.Property==RangeBase.ValueProperty&&_viewer)SetZoom(_ui.Get<Slider>("PhotoZoomSlider").Value);};
        _status.PointerPressed+=(_,_)=>ShowReadOnlyStatus();
        KeyDown+=(_,e)=>{if(e.Key==Key.Escape&&_viewer)ShowGallery();else if(_viewer&&e.Key==Key.Left)MoveImage(-1);else if(_viewer&&e.Key==Key.Right)MoveImage(1);};
        Closed+=(_,_)=>{_galleryScroll.Dispose();foreach(var preview in _folderPreviews)preview.Dispose();_closed=true;_lifetime.Cancel();_viewerLoad?.Cancel();_gallery.Dispose();_viewerBitmap?.Dispose();};
        // All other original commands retain their visual representation, but
        // no WPF event is forwarded and no write service is ever constructed.
        foreach(var (action,control) in _ui.Actions)
            if(!_wired.Contains(action)&&!action.StartsWith("GallerySort",StringComparison.Ordinal)&&!action.StartsWith("GalleryNavigate",StringComparison.Ordinal)&&!action.StartsWith("GalleryAttribute",StringComparison.Ordinal))
            {
                if(control is Button b)b.Click+=(_,_)=>{_status.Text="Nur lesender Oberflächentest – Funktion nicht aktiv.";};
                else if(control is MenuItem m)m.Click+=(_,_)=>{if(m.Items.Count==0)_status.Text="Nur lesender Oberflächentest – Funktion nicht aktiv.";};
            }
        // Source buttons with context menus open the existing visual menus.
        foreach(var key in new[]{"GalleryAttributeFilterSelectorButton","GallerySortSelectorButton"})
        {var button=_ui.Get<Button>(key);button.Click+=(_,_)=>button.ContextMenu?.Open(button);}
        LoadDemo();
        if(!demoOnly)Opened+=async(_,_)=>{var candidates=LiveCatalog.DefaultDatabases();if(candidates.Length==1)await OpenCatalog(candidates[0]);else _status.Text=candidates.Length>1?"Mehrere PCasa-Kataloge gefunden – bitte über Datei auswählen.":"PCasa-Datenverzeichnis über Datei öffnen · nur lesend";};
    }
    private void Wire(string name,Action action){_wired.Add(name);_ui.On(name,action);}
    private void Filter(string key,Func<BrowseThumbnailIndexEntry,bool>? filter)
    {var menu=_ui.Get<MenuItem>(key);menu.Click+=(_,_)=>{_attribute=filter;_ui.Get<TextBlock>("GalleryAttributeFilterLabel").Text=menu.Header?.ToString();ApplyFilter();};}
    private void UpdateViewport()=>_gallery.SetViewport(_scroll.Viewport.Width,_scroll.Offset.Y,_scroll.Viewport.Height);
    private void ScrollTo(double y){_scroll.Offset=new Vector(0,Math.Max(0,y));UpdateViewport();}
    private void Expand(bool expand)
    {void Visit(TreeViewItem node){node.IsExpanded=expand;foreach(var n in node.Items.OfType<TreeViewItem>())Visit(n);}foreach(var root in _tree.Items.OfType<TreeViewItem>())Visit(root);}
    private void ToggleLeft(){_leftVisible=!_leftVisible;ApplyLayout();}
    private void ApplyLayout()
    {
        _left.IsVisible=_leftVisible;_workspace.ColumnDefinitions[0].Width=new GridLength(_leftVisible?(_viewer?Math.Max(250,Bounds.Width*.22):250):0);
        _workspace.ColumnDefinitions[1].Width=new GridLength(_leftVisible?5:0);
        _sidebar.IsVisible=_sidebarMode is not null;
        _workspace.ColumnDefinitions[3].Width=new GridLength(_sidebar.IsVisible?5:0);_workspace.ColumnDefinitions[4].Width=new GridLength(_sidebar.IsVisible?420:0);
        _folderPanel.IsVisible=!_viewer;_editor.IsVisible=_viewer;_galleryNavigation.IsVisible=!_viewer;_galleryHost.IsVisible=!_viewer;if(_viewer)_galleryScroll.Stop();LayoutToolbar();_photoSurface.IsVisible=_viewer;_viewerToolbar.IsVisible=_viewer;
        _ui.Get<StackPanel>("ThumbnailSizeToolbar").IsVisible=!_viewer;_ui.Get<StackPanel>("ThumbnailSpacingToolbar").IsVisible=!_viewer;
        _ui.Get<Button>("FolderSidebarToggleButton").Classes.Set("active",_leftVisible);
        foreach(var (name,mode) in new[]{("InfoSidebarButton","Info"),("GpsSidebarButton","GPS"),("TagSidebarButton","Tags")})_ui.Get<Button>(name).Classes.Set("active",_sidebarMode==mode);
    }
    private void SetSidebar(string? mode)
    {
        _sidebarMode=mode;_tags.IsVisible=mode=="Tags";_gps.IsVisible=mode=="GPS";
        _sideContent.Children.OfType<TabControl>().Single().IsVisible=mode=="Info";
        _ui.Get<TextBlock>("SidePanelHeading").Text=mode switch{"GPS"=>"GPS","Tags"=>"Tags",_=>"Bildinformationen"};
        if(mode=="GPS")_ui.Get<TextBlock>("GpsMapStatus").Text="Kartenansicht · nur Oberflächentest";
        ApplyLayout();UpdateInfo();
    }
    private void CycleSidebar(int delta){string[] modes=["Tags","GPS","Info"];var index=Array.IndexOf(modes,_sidebarMode);SetSidebar(modes[(index+delta+3)%3]);}
    private async Task PickCatalog()
    {
        if(_busy||_closed)return;
        try
        {
            var selected=await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions{
                Title=OperatingSystem.IsMacOS()?"PCasa-Datenverzeichnis wählen (Windows-PCasa muss beendet sein)":"PCasa-Datenverzeichnis mit pcasa.db auswählen",
                AllowMultiple=false});
            if(selected.Count==0)return;
            if(selected[0].TryGetLocalPath() is not {} path)
            {await ShowCatalogError("Der ausgewählte Ordner ist nicht als lokaler Pfad erreichbar. SMB-Freigabe zuerst im Finder verbinden.");return;}
            await OpenCatalog(Path.Combine(path,"pcasa.db"));
        }
        catch(Exception ex){if(!_closed)await ShowCatalogError(ex.Message);}
    }
    private async Task ShowCatalogError(string message)
    {
        if(_closed)return;
        _status.Text="Katalog nicht geöffnet: "+message;
        var dialog=new Window{Title="PCasa – Datenverzeichnis öffnen",Width=580,Height=245,
            MinWidth=420,MinHeight=200,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var details=new TextBox{Text=message,IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap};
        var close=Button("OK",dialog.Close);close.HorizontalAlignment=HorizontalAlignment.Right;
        var panel=new Grid{RowDefinitions=new RowDefinitions("Auto,*,Auto"),Margin=new Thickness(12)};
        Put(panel,Text("Der PCasa-Katalog konnte nicht geöffnet werden.",14,true),0);
        Put(panel,details,1);Put(panel,close,2);dialog.Content=panel;
        await dialog.ShowDialog(this);
    }
    private async Task OpenCatalog(string path)
    {
        if(_busy||_closed)return;_busy=true;
        var clock=Stopwatch.StartNew();
        var phases=new List<string>();
        int step=0;string label="Datenverzeichnis prüfen";TimeSpan started=TimeSpan.Zero;
        bool loading=true;
        void RecordPrevious(TimeSpan elapsed)
        {if(step>0)phases.Add($"{step}. {label}: {(elapsed-started).TotalSeconds:N1} s");}
        void ShowProgress()
        {
            if(!loading||_closed)return;
            _status.Text=$"PCasa laden · {Math.Max(1,step)}/{LiveCatalog.LoadPhaseCount+1} {label} · {clock.Elapsed.TotalSeconds:N0} s";
            ToolTip.SetTip(_status,string.Join("\n",phases.Append(path)));
        }
        var ticker=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        ticker.Tick+=(_,_)=>ShowProgress();ticker.Start();ShowProgress();
        try
        {
            var data=await Task.Run(()=>new LiveCatalog(path,_lifetime.Token,progress:(number,name,elapsed)=>
                Dispatcher.UIThread.Post(()=>
                {
                    if(!loading||_closed)return;
                    RecordPrevious(elapsed);step=number;label=name;started=elapsed;ShowProgress();
                },DispatcherPriority.Normal)),_lifetime.Token);
            if(_closed)return;
            RecordPrevious(clock.Elapsed);step=LiveCatalog.LoadPhaseCount+1;label="Oberfläche aufbauen";started=clock.Elapsed;ShowProgress();
            // The expensive repository work is complete; preserve the
            // existing dispatcher-owned UI publication boundary.
            await Dispatcher.UIThread.InvokeAsync(()=>{if(!_closed)ApplyCatalog(data);},DispatcherPriority.Background);
            if(_closed)return;
            RecordPrevious(clock.Elapsed);loading=false;
            _status.Text=$"{data.Images.Count:N0} Bilder · Katalog {clock.Elapsed.TotalSeconds:N1} s · nur lesend";
            ToolTip.SetTip(_status,string.Join("\n",phases.Append(data.DatabasePath).Append("Cache: "+Path.Combine(data.DataRoot,"browse-cache"))));
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            loading=false;ticker.Stop();
            if(!_closed)await ShowCatalogError($"{path}\n\n{label} · {clock.Elapsed.TotalSeconds:N1} s\n{ex.Message}");
        }
        finally{loading=false;ticker.Stop();_busy=false;}
    }
    private void ApplyCatalog(LiveCatalog data)
    {
        _catalog=data;var appearance=PrototypeAppearance.Read(data.DataRoot);
        _size.Value=appearance.Size;_spacing.Value=appearance.Spacing;_gallery.SetAppearance(appearance);
        _folders.Clear();foreach(var folder in data.Folders)_folders[folder.Id]=folder;
        _selected=null;BuildTree();ApplyFilter();ShowGallery();_status.Text=$"{data.Images.Count:N0} Bilder · nur lesend";
        ToolTip.SetTip(_status,data.DatabasePath+"\nCache: "+Path.Combine(data.DataRoot,"browse-cache"));
    }
    private void LoadDemo()
    {
        _catalog=null;_folders.Clear();_demo.Clear();_demoBytes.Clear();_selected=null;
        var files=Directory.EnumerateFiles(Path.Combine(Program.ContentRoot,"Demo"),"*.jpg").OrderBy(p=>p).ToArray();
        long id=1;foreach(var path in files)
        {
            var bytes=File.ReadAllBytes(path);using var stream=new MemoryStream(bytes,false);using var bmp=new Bitmap(stream);
            _demo.Add(new BrowseThumbnailIndexEntry(id,1,384,"",0,0,bmp.PixelSize.Width,bmp.PixelSize.Height,Path.GetFileName(path),FileSize:bytes.Length,OriginalWidth:bmp.PixelSize.Width,OriginalHeight:bmp.PixelSize.Height));_demoBytes[id++]=bytes;
        }
        _folders[1]=new PhotoFolderSummary(1,1,"Standardtexturen","Standardtexturen","Standardtexturen",files.Length);
        BuildTree();ApplyFilter();ShowGallery();_status.Text=$"{files.Length} Beispielbilder · Datenverzeichnis über Datei öffnen";
    }
    private void LayoutToolbar()
    {
        var modes=_ui.Get<StackPanel>("FolderViewModeChoices");var tabs=_ui.Get<StackPanel>("WorkspaceModeTabs");
        modes.IsVisible=_leftVisible&&!_viewer;
        var available=new Size(double.PositiveInfinity,double.PositiveInfinity);tabs.Measure(available);modes.Measure(available);
        if(tabs.Parent is Grid grid)grid.ColumnDefinitions[0].Width=new GridLength(Math.Max(modes.IsVisible?270:210,Math.Max(modes.IsVisible?_folderPanel.Bounds.Width:0,tabs.DesiredSize.Width+(modes.IsVisible?modes.DesiredSize.Width:0)+4)));
    }
    private void LayoutFolderHeader()
    {
        var header=_ui.Get<Grid>("FolderSidebarHeader");var caption=_ui.Get<StackPanel>("FolderHeaderCaption");var buttons=_ui.Get<Viewbox>("FolderHeaderButtons");
        if(_folderPanel.Bounds.Width<=0)return;
        var available=new Size(double.PositiveInfinity,double.PositiveInfinity);caption.Measure(available);buttons.Measure(available);
        bool wrap=caption.DesiredSize.Width+buttons.DesiredSize.Width>_folderPanel.Bounds.Width;
        header.Height=wrap?54:34;header.RowDefinitions[1].Height=new GridLength(wrap?30:0);
        Grid.SetColumnSpan(caption,wrap?2:1);Grid.SetRow(buttons,wrap?1:0);Grid.SetColumn(buttons,wrap?0:1);Grid.SetColumnSpan(buttons,wrap?2:1);
    }
    private TreeViewItem FolderNode(string label,bool root=false)
    {
        var item=new TreeViewItem{IsExpanded=root};item.Classes.Add("compact");
        SetFolderHeader(item,label,null);return item;
    }
    private void SetFolderHeader(TreeViewItem item,string label,PhotoFolderSummary? folder)
    {
        var icon=new Avalonia.Controls.Shapes.Path{Width=16,Height=13,Stretch=Stretch.Fill,Data=Geometry.Parse("M 0.5,3.5 L 5,3.5 L 6.3,1.5 L 10.2,1.5 L 11.5,3.5 L 14.5,3.5 L 14.5,12.5 L 0.5,12.5 Z"),Fill=new SolidColorBrush(Color.Parse("#B89A61")),Stroke=new SolidColorBrush(Color.Parse("#7F6942")),StrokeThickness=.65};
        var frame=new Grid{Width=17,Height=14,Margin=new Thickness(0,0,2,0),VerticalAlignment=VerticalAlignment.Center,Children={icon}};
        if(folder is not null&&_catalog is {} catalog&&catalog.FolderRepresentatives.TryGetValue(folder.Id,out var entry))
        {
            var preview=new FolderPreviewImage(catalog,entry);_folderPreviews.Add(preview);
            frame.Children.Add(preview);
        }
        var header=new Grid{Height=20,ColumnDefinitions=new ColumnDefinitions("19,*,Auto"),ClipToBounds=true};
        Put(header,frame,0);Put(header,Text(label,12.5),0,1);
        if(folder is not null){var count=Text($" ({folder.ImageCount:N0})",12);count.Margin=new Thickness(3,0,2,0);Put(header,count,0,2);}
        item.Header=header;
    }
    private void BuildTree()
    {
        foreach(var preview in _folderPreviews)preview.Dispose();_folderPreviews.Clear();
        _tree.Items.Clear();_folderNodes.Clear();if(_folders.Count==0)return;
        if(_flat||_catalog is null)
        {foreach(var folder in _folders.Values){var n=FolderNode(folder.DisplayName,_catalog is null);SetFolderHeader(n,folder.DisplayName,folder);n.Tag=folder.Id;_folderNodes[folder.Id]=n;_tree.Items.Add(n);}}
        else foreach(var root in _catalog.Roots)
        {
            var node=FolderNode(root.LocalPath,true);var nodes=new Dictionary<string,TreeViewItem>(StringComparer.OrdinalIgnoreCase);
            foreach(var f in _catalog.Folders.Where(f=>f.MonitoredFolderId==root.Id))
            {
                var path=f.LocalPath.Replace('\\','/').TrimEnd('/');var rootPath=root.LocalPath.Replace('\\','/').TrimEnd('/');
                var relative=path.StartsWith(rootPath+"/",StringComparison.OrdinalIgnoreCase)?path[(rootPath.Length+1)..]:path.Equals(rootPath,StringComparison.OrdinalIgnoreCase)?"":f.DisplayName;
                var parent=node;var prefix="";
                foreach(var segment in relative.Split('/',StringSplitOptions.RemoveEmptyEntries))
                {prefix+="/"+segment;if(!nodes.TryGetValue(prefix,out var next)){next=FolderNode(segment);nodes[prefix]=next;parent.Items.Add(next);}parent=next;}
                parent.Tag=f.Id;_folderNodes[f.Id]=parent;ToolTip.SetTip(parent,f.LocalPath);
                SetFolderHeader(parent,parent==node?root.LocalPath:relative.Split('/').Last(),f);
            }
            _tree.Items.Add(node);
        }
        _ui.Get<TextBlock>("FolderImageTotalText").Text=$"({_folders.Values.Sum(f=>(long)f.ImageCount):N0})";LayoutFolderHeader();
    }
    private void ApplyFilter()
    {
        if(_catalog is null&&_demo.Count==0)return;
        var source=_catalog?.Images??_demo;var query=_search.Text??"";bool inverse=_ui.Get<ToggleButton>("InvertFilterToggle").IsChecked==true;
        var positions=_folders.Values.Select((f,i)=>(f.Id,i)).ToDictionary(x=>x.Id,x=>x.i);
        IReadOnlyList<BrowseThumbnailIndexEntry> filtered=string.IsNullOrWhiteSpace(query)&&_attribute is null?source:source.Where(e=>(_attribute is null||_attribute(e))&&(string.IsNullOrWhiteSpace(query)||e.FileName.Contains(query,StringComparison.OrdinalIgnoreCase)!=inverse)).ToArray();
        _rows=GalleryFolderOrdering.Order(filtered,positions,_sort);
        if(_catalog is null)_gallery.SetDemo(_rows,_folders.Values.ToArray(),_demoBytes);else _gallery.SetData(_catalog,_rows,_folders.Values.ToArray());
        _selected=null;_selection.Text="";ScrollTo(0);UpdateViewport();_status.Text=$"{_rows.Count:N0} Bilder · nur lesend";
    }
    private void NavigateFolder(int delta,bool end=false)
    {
        var ids=_rows.Select(r=>r.PhotoFolderId).Distinct().ToArray();if(ids.Length==0)return;
        var current=_focusFolder is long id?Array.IndexOf(ids,id):-1;var target=Math.Clamp(current+delta,0,ids.Length-1);
        if(end){ScrollTo(target==current?_gallery.Height:Math.Max(0,_gallery.FolderTop(ids[target])-_scroll.Viewport.Height));return;}
        _focusFolder=ids[target];ScrollTo(_gallery.FolderTop(ids[target]));
        if(_folderNodes.TryGetValue(ids[target],out var n))n.IsSelected=true;
    }
    private void Select(BrowseThumbnailIndexEntry e){_selected=e;_focusFolder=e.PhotoFolderId;_selection.Text=e.FileName;_gallery.Select(e.ImageId);UpdateInfo();}
    public void ShowSelectedImage()
    {
        if(_selected is null&&_rows.Count>0)Select(_rows[0]);if(_selected is null)return;
        if(!_viewer)_galleryOffset=_scroll.Offset.Y;_viewer=true;ApplyLayout();_=LoadViewer(_selected);
    }
    private async Task LoadViewer(BrowseThumbnailIndexEntry e)
    {
        _viewerLoad?.Cancel();_viewerLoad?.Dispose();_viewerLoad=new CancellationTokenSource();var token=_viewerLoad.Token;var catalog=_catalog;
        _title.Text=$"{e.FileName} · {e.OriginalWidth} × {e.OriginalHeight}";_photo.Source=null;_viewerBitmap?.Dispose();_viewerBitmap=null;
        try
        {
            byte[]? bytes=catalog is null?_demoBytes.GetValueOrDefault(e.ImageId): (await Task.Run(()=>catalog.ReadPreviews([e],token),token)).GetValueOrDefault(e.ImageId);
            if(_closed||!_viewer||token.IsCancellationRequested)return;
            if(bytes is not null){using var stream=new MemoryStream(bytes,false);_viewerBitmap=new Bitmap(stream);_photo.Source=_viewerBitmap;}
            SetZoom(0);_status.Text=bytes is null?"Keine Cache-Vorschau verfügbar · keine Reparatur":"Cache-Vorschau · nur lesend";
        }
        catch(OperationCanceledException){}catch(Exception ex){if(!_closed&&!token.IsCancellationRequested)_status.Text="Vorschau: "+ex.Message;}
    }
    private void SetZoom(double value)
    {
        var slider=_ui.Get<Slider>("PhotoZoomSlider");if(slider.Value!=value)slider.Value=value;
        _photo.Stretch=value==0?Stretch.Uniform:Stretch.None;_ui.Get<TextBlock>("PhotoZoomLabel").Text=value==0?"Fit":"100 % (Cache)";
    }
    private void MoveImage(int delta){if(_gallery.SelectRelative(delta) is {} e){Select(e);ShowSelectedImage();}}
    private void ShowGallery(){if(_viewer){_viewer=false;_viewerLoad?.Cancel();_photo.Source=null;_viewerBitmap?.Dispose();_viewerBitmap=null;ApplyLayout();ScrollTo(_galleryOffset);}else ApplyLayout();}
    private void UpdateInfo()
    {
        _info.Children.Clear();if(_selected is not {} e)return;
        void Line(string caption,string value){var t=Text(caption+": "+value,14);t.TextWrapping=TextWrapping.Wrap;_info.Children.Add(t);}
        Line("Name",e.FileName);Line("Ordner",_folders.GetValueOrDefault(e.PhotoFolderId)?.LocalPath??"–");Line("Größe",$"{e.FileSize/1048576d:N2} MB");Line("Abmessungen",$"{e.OriginalWidth} × {e.OriginalHeight}");Line("GPS",e.HasGps?"Vorhanden":"–");Line("Tags",e.HasTags?"Vorhanden":"–");
    }
    private TabControl BuildInfoTabs()
    {
        var tabs=new TabControl{SelectedIndex=0};
        var dates=Column(new ComboBox{ItemsSource=new[]{"Datum/Uhrzeit setzen","Datum/Uhrzeit verschieben","Datum aus Dateinamen","EXIF-Datumsfelder einzeln setzen"},SelectedIndex=0},Text("Vorhandene Werte / zu ändernde Felder",13));
        foreach(var label in new[]{"Aufnahme","Digitalisierung","EXIF-Änderung","Erstellung","Änderung"})dates.Children.Add(new CheckBox{Content=label});
        dates.Children.Add(Text("Neue Werte"));dates.Children.Add(Row(new TextBox{Watermark="Datum (auch nur Jahr)"},new TextBox{Watermark="Uhrzeit (HH:MM:SS)"}));dates.Children.Add(new DatePicker());dates.Children.Add(Button("Datum/Uhrzeit einfügen"));dates.Children.Add(Button("Änderungen speichern"));dates.Children.Add(Button("Aufnahmedatum übertragen"));
        var names=Column(Text("Namensmuster"),new TextBox{Text="{Originalname}"});var tokens=new WrapPanel();foreach(var s in new[]{"Originalname","Datum","Uhrzeit","Nummer","Ordner","Kamera","Personen"})tokens.Children.Add(Button(s));names.Children.Add(tokens);names.Children.Add(Text("Datum"));names.Children.Add(new ComboBox{ItemsSource=new[]{"Aufnahmedatum","Digitalisierungsdatum","EXIF-Änderungsdatum","Erstellungsdatum","Änderungsdatum"},SelectedIndex=0});names.Children.Add(Row(new TextBox{Watermark="Präfix"},new TextBox{Watermark="Suffix"}));names.Children.Add(Row(new TextBox{Watermark="Suchen"},new TextBox{Watermark="Ersetzen"}));names.Children.Add(new CheckBox{Content="Regulärer Ausdruck"});names.Children.Add(new CheckBox{Content="Nummerierung"});names.Children.Add(Button("Änderungen speichern"));
        tabs.Items.Add(new TabItem{Header="Bildinfo",Content=Scroll(_info)});tabs.Items.Add(new TabItem{Header="Datum bearbeiten",Content=Scroll(dates)});tabs.Items.Add(new TabItem{Header="Dateinamen bearbeiten",Content=Scroll(names)});dates.IsEnabled=false;names.IsEnabled=false;return tabs;
    }
    private void InitializeEditor()
    {
        var quick=_ui.Get<WrapPanel>("ViewerToolsList");var automatic=_ui.Get<StackPanel>("ViewerAutoToolsList");
        Control Card(Control icon,string label,Action? action=null)
        {
            var button=Button("",action??(()=>_status.Text="Nur lesender Oberflächentest"));button.Content=icon;button.Width=64;button.Height=43;button.Padding=new Thickness(2);button.HorizontalAlignment=HorizontalAlignment.Center;
            var caption=Text(label,10);caption.Width=76;caption.Height=26;caption.TextAlignment=TextAlignment.Center;caption.TextWrapping=TextWrapping.Wrap;caption.Margin=new Thickness(0,3,0,0);
            return new StackPanel{Width=80,Margin=new Thickness(1,1,1,2),Children={button,caption}};
        }
        var crop=new Avalonia.Controls.Shapes.Path{Width=30,Height=27,Stretch=Stretch.Uniform,Stroke=Brushes.SlateGray,StrokeThickness=1.25,Data=Geometry.Parse("M4,3 L4,24 L25,24 M3,9 L24,9 L24,29 M9,3 L9,24 M3,19 L24,19")};
        quick.Children.Add(Card(crop,"Zuschneiden"));quick.Children.Add(Card(Text("⟲",25),"Begradigen"));
        automatic.Children.Add(Card(Text("✦",24),"Auf gut Glück!"));automatic.Children.Add(Card(Text("◐",24),"Kontrast (automatisch)"));automatic.Children.Add(Card(Text("◉",24),"Farbe (automatisch)"));automatic.Children.Add(Card(Text("✦",26),"KI",()=>new PromptWindow().ShowDialog(this)));
        _ui.Get<StackPanel>("ExternalEditorsEmpty").IsVisible=true;
        var toolTabs=_ui.Get<TabControl>("EditorToolTabs");var panels=new[]{"ViewerPanelQuick","ViewerPanelLight","ViewerPanelColor","ViewerPanelDetail"};
        toolTabs.SelectionChanged+=(_,_)=>{for(int i=0;i<panels.Length;i++)_ui.Get<Control>(panels[i]).IsVisible=toolTabs.SelectedIndex==i;};
        foreach(var key in new[]{"CropSaveButton","CropSaveCopyButton","CropCancelButton","CropUndoButton","CropRedoButton"})_ui.Get<Button>(key).IsEnabled=false;
    }
    private void ShowReadOnlyStatus()=>_status.Text=_catalog is null?"Oberflächentest · kein Scheduler":$"{_catalog.Images.Count:N0} Bilder · keine eigenen Hintergrundaufträge · Datenbank nur lesend";
    internal void LoadCatalogForCapture(string path)
    {ApplyCatalog(new LiveCatalog(path,CancellationToken.None));_gallery.SetViewport(1200,0,700);_gallery.FillForCapture();foreach(var preview in _folderPreviews)preview.FillForCapture();if(_rows.Count<1)throw new InvalidDataException("Empty test catalog.");Select(_rows[0]);}
    internal void LoadViewerForCapture()
    {
        ShowSelectedImage();if(_selected is not {} e||_catalog is not {} catalog)return;
        _viewerLoad?.Cancel();var bytes=catalog.ReadPreviews([e],CancellationToken.None)[e.ImageId]??throw new InvalidDataException("Missing preview.");
        using var stream=new MemoryStream(bytes,false);_viewerBitmap?.Dispose();_viewerBitmap=new Bitmap(stream);_photo.Source=_viewerBitmap;
    }
    internal void ShowInfoForCapture()=>SetSidebar("Info");
    internal void VerifyChromeForCapture()
    {
        foreach(var name in new[]{"SlideshowStartButton","GallerySortDirectionButton","FolderExpandAllButton","GalleryNavigateFolderStartButton","GalleryNavigateGalleryEndButton","InfoSidebarButton"})
        {
            var button=_ui.Get<Button>(name);
            if(button.Content is not Viewbox {Child:Canvas canvas} view||view.Bounds.Width<=0||view.Bounds.Height<=0||!canvas.Children.OfType<Avalonia.Controls.Shapes.Shape>().Any(p=>p.Bounds.Width>0&&p.Bounds.Height>0&&(p is not Avalonia.Controls.Shapes.Path path||path.Data is not null)))
                throw new InvalidDataException("Source vector icon not arranged: "+name);
        }
        foreach(var slider in new[]{_size,_spacing})
        {
            if(slider.Bounds.Height!=26||!slider.GetVisualDescendants().OfType<Thumb>().Any(t=>t.Bounds.Width==20&&t.Bounds.Height==24))
                throw new InvalidDataException("Compact slider track/grip not arranged.");
        }
        var folder=_folderNodes.Values.First();
        if(folder.Header is not Grid header||Math.Abs(header.Bounds.Height-20)>.5||_folderPreviews.Count==0||!_folderPreviews.Any(p=>p.Source is not null))
            throw new InvalidDataException("Compact catalog header / representative preview not rendered.");
        var tabs=_ui.Get<StackPanel>("WorkspaceModeTabs");var modes=_ui.Get<StackPanel>("FolderViewModeChoices");
        if(tabs.Bounds.Right>modes.Bounds.Left+.5)throw new InvalidDataException("Workspace tabs overlap folder view modes.");
    }
}
