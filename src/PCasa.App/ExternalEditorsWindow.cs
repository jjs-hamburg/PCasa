using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

// Approved Alpha.33 layout: wider application list; no headings, templates
// or explanatory prose. Add/remove are +/-, arrows reorder the actual list.
public sealed class ExternalEditorsWindow : Window
{
    private readonly List<ExternalEditorProgram> _programs;
    private readonly HashSet<string> _originalExecutablePaths;
    private readonly ListBox _list = new() { DisplayMemberPath = nameof(ExternalEditorProgram.Name) };
    private readonly TextBox _name = new();
    private readonly TextBox _exe = new();
    private readonly Border _programDropZone = new() { AllowDrop = true };
    private int _fieldsRevision;
    private bool _resolvingProgramDrop;
    private bool _windowClosed;
    private Button? _saveButton, _applyButton;
    private bool _saving;
    private readonly WrapPanel _formats = new();
    private readonly StackPanel _formatPanel = new();
    private readonly CheckBox _photoFormats = new() { Margin = new Thickness(0,3,14,3) };
    private readonly CheckBox _videoFormats = new() { Margin = new Thickness(0,3,0,3) };
    private readonly Dictionary<string, CheckBox> _formatChoices = new(StringComparer.OrdinalIgnoreCase);
    private string _originalFormats = "";
    private HashSet<string> _originalFormatSelection = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBox _exchange = new();
    private readonly CheckBox _standardExchange = new()
    { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _panorama = new() { Margin = new Thickness(0, 7, 0, 3) };
    private readonly CheckBox _psd = new() { Margin = new Thickness(0, 4, 0, 3) };
    private readonly CheckBox _raw = new() { Content = "RAW", Margin = new Thickness(0, 4, 0, 3) };
    private readonly CheckBox _multi = new() { Margin = new Thickness(0, 4, 0, 3) };
    private int _editingIndex = -1;
    private bool _changing;
    public ExternalEditorSettings? SavedSettings { get; private set; }

    public ExternalEditorsWindow(ExternalEditorSettings existing)
    {
        Title = UiLanguage.T("Externe Programme verwalten");
        Width = 840;
        Height = 570;
        MinWidth = 680;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");
        _programs = existing.Programs.ToList();
        _originalExecutablePaths = _programs.Select(p=>p.ExecutablePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition {
            Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        root.ColumnDefinitions.Add(new ColumnDefinition {
            Width = new GridLength(1, GridUnitType.Star) });
        Content = root;

        var left = new DockPanel();
        Grid.SetColumn(left, 0);
        root.Children.Add(left);
        var controls = new StackPanel {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 7, 0, 0) };
        DockPanel.SetDock(controls, Dock.Bottom);
        left.Children.Add(controls);
        AddButton(controls, "+", () => AddProgram(), 38);
        AddButton(controls, "−", Remove, 38);
        AddButton(controls, "↑", () => Move(-1), 38);
        AddButton(controls, "↓", () => Move(1), 38);
        _list.SetResourceReference(Control.BackgroundProperty, "PcasaPanelAltBrush");
        _list.SetResourceReference(Control.ForegroundProperty, "PcasaTextBrush");
        _list.SetResourceReference(Control.BorderBrushProperty, "PcasaDividerBrush");
        _list.SelectionChanged += (_, _) => SelectProgram();
        // The list is LAST and therefore fills the remaining DockPanel width.
        left.Children.Add(_list);

        var right = new StackPanel { Margin = new Thickness(0, 0, 0, 0) };
        var rightScroll = new ScrollViewer
        {
            Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(rightScroll, 2);
        root.Children.Add(rightScroll);
        AddField(right, "Name im Menü", _name);
        AddField(right, "Programmdatei (*.exe)", MakeBrowseRow());
        right.Children.Add(MakeProgramDropZone());
        AddField(right, "Dateiformate", MakeFormatSelector());
        var exchangeHeader = new StackPanel { Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 4) };
        exchangeHeader.Children.Add(new TextBlock {
            Text = UiLanguage.T("Austauschverzeichnis"),
            VerticalAlignment = VerticalAlignment.Center
        });
        _standardExchange.Content = UiLanguage.T("Standard");
        _standardExchange.Checked += (_, _) => UpdateExchangeControls();
        _standardExchange.Unchecked += (_, _) => UpdateExchangeControls();
        exchangeHeader.Children.Add(_standardExchange);
        right.Children.Add(exchangeHeader);
        right.Children.Add(MakeExchangeRow());
        _panorama.Content = UiLanguage.T("Panorama");
        _psd.Content = "PSD";
        right.Children.Add(_panorama);
        right.Children.Add(_psd);
        right.Children.Add(_raw);
        _multi.Content = UiLanguage.T("Mehrfachbearbeitung");
        right.Children.Add(_multi);

        var footer = new StackPanel {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        Grid.SetRow(footer, 1);
        Grid.SetColumnSpan(footer, 3);
        root.Children.Add(footer);
        AddButton(footer, "Abbrechen", () => { DialogResult = false; Close(); }, 90).IsCancel=true;
        _applyButton = AddButton(footer, "Übernehmen", () => Save(false), 90);
        _saveButton = AddButton(footer, "Speichern", () => Save(true), 90);
        _saveButton.IsDefault = true;
        Closing += (_, e) => { if (_saving) e.Cancel = true; };
        Closed += (_, _) => _windowClosed = true;
        RefreshList(0);
    }

    private UIElement MakeProgramDropZone()
    {
        _programDropZone.MinHeight = 58;
        _programDropZone.Margin = new Thickness(0, 4, 6, 0);
        _programDropZone.BorderThickness = new Thickness(1);
        _programDropZone.CornerRadius = new CornerRadius(3);
        _programDropZone.SetResourceReference(Border.BorderBrushProperty, "PcasaDividerBrush");
        _programDropZone.SetResourceReference(Border.BackgroundProperty, "PcasaPanelAltBrush");
        var stroke = TryFindResource("PcasaDividerBrush") as Brush ?? Brushes.Gray;
        var hatch = new DrawingBrush(new GeometryDrawing(null, new Pen(stroke, 0.8),
            Geometry.Parse("M0,10 L10,0")))
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 10, 10), Viewbox = new Rect(0, 0, 10, 10),
            Stretch = Stretch.Fill, Opacity = 0.48
        };
        var surface = new Grid { IsHitTestVisible = false };
        surface.Children.Add(new System.Windows.Shapes.Rectangle { Fill = hatch });
        var caption = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 4, 8, 4)
        };
        caption.SetBinding(TextBlock.TextProperty,
            UiLanguage.BindingFor("Programm oder Verknüpfung hierher ziehen"));
        caption.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        caption.SetResourceReference(TextBlock.BackgroundProperty, "PcasaPanelAltBrush");
        surface.Children.Add(caption);
        _programDropZone.Child = surface;
        _programDropZone.PreviewDragEnter += (_,e) =>
        {
            try { PCasaDiagnostics.WriteMessage("ExternalEditor.DragFormats",
                $"Formats={string.Join(",",e.Data.GetFormats(false))}; Effects={e.AllowedEffects}"); }
            catch(COMException) { }
            ProgramDragOver(this,e);
        };
        _programDropZone.PreviewDragOver += ProgramDragOver;
        _programDropZone.PreviewDrop += ProgramDrop;
        return _programDropZone;
    }

    private static string? DroppedProgramFile(IDataObject data)
    {
        try
        {
            if (!data.GetDataPresent(DataFormats.FileDrop, false) ||
                data.GetData(DataFormats.FileDrop, false) is not string[] { Length: 1 } files)
                return null;
            var extension = Path.GetExtension(files[0]);
            return string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) ? files[0] : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        { return null; }
    }

    private DragDropEffects ProgramDropEffect(DragEventArgs e)
    {
        if (_resolvingProgramDrop || _saving) return DragDropEffects.None;
        try
        {
            if (DroppedProgramFile(e.Data) is null && !ExternalProgramShellDrop.HasShellData(e.Data))
                return DragDropEffects.None;
        }
        catch (COMException) { return DragDropEffects.None; }
        // A drop configures a path; it never moves/executes the source file.
        return (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy :
            (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link :
            DragDropEffects.None;
    }

    private void ProgramDragOver(object sender, DragEventArgs e)
    {
        e.Effects = ProgramDropEffect(e);
        e.Handled = true;
    }

    private async void ProgramDrop(object sender, DragEventArgs e)
    {
        e.Effects = ProgramDropEffect(e);
        e.Handled = true;
        if (e.Effects == DragDropEffects.None) return;
        int revision = _fieldsRevision;
        string originalText = _exe.Text;
        _resolvingProgramDrop = true;
        if (_saveButton is not null) _saveButton.IsEnabled = false;
        if (_applyButton is not null) _applyButton.IsEnabled = false;
        try
        {
            var path = DroppedProgramFile(e.Data);
            // Capture the data object before returning to the drag source.
            var payload = ExternalProgramShellDrop.HasShellData(e.Data)
                ? ExternalProgramShellDrop.Capture(e.Data) : null;
            var resolved = await Task.Run(() =>
                (path is not null ? ResolveDroppedProgram(path) : null) ??
                (payload is not null ? ExternalProgramShellDrop.Resolve(payload, ResolveDroppedProgram) : null));
            if (_windowClosed || revision != _fieldsRevision || originalText != _exe.Text)
                return;
            if (resolved is null)
            {
                MessageBox.Show(this, UiLanguage.T("Keine gültige Programmdatei (*.exe) oder Windows-Verknüpfung."),
                    UiLanguage.T("Externe Programme verwalten"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ApplyDroppedProgram(resolved);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ExternalEditor.ProgramDrop", ex);
            if (!_windowClosed && revision == _fieldsRevision)
                MessageBox.Show(this, UiLanguage.T("Keine gültige Programmdatei (*.exe) oder Windows-Verknüpfung."),
                    UiLanguage.T("Externe Programme verwalten"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _resolvingProgramDrop = false;
            if (!_windowClosed && _saveButton is not null) _saveButton.IsEnabled = true;
            if (!_windowClosed && _applyButton is not null) _applyButton.IsEnabled = true;
        }
    }

    private void ApplyDroppedProgram(string executable)
    {
        // Empty installations can drop their first executable directly; a
        // selected definition retains every field except the executable path.
        if (_editingIndex < 0) AddProgram();
        _exe.Text = executable;
    }

    // Shell link metadata only: no ShellExecute, Resolve search, link
    // arguments, working directory or shortcut modification.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
        InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkPath
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,
            int capacity, IntPtr findData, uint flags);
    }

    internal static string? ResolveDroppedProgram(string file)
    {
        try
        {
            if(PackagedExternalProgram.Normalize(file) is { } app && file.StartsWith(PackagedExternalProgram.Prefix,StringComparison.OrdinalIgnoreCase))return app;
            if (!Path.IsPathFullyQualified(file) || !File.Exists(file)) return null;
            var target = Path.GetFullPath(file);
            if (Path.GetExtension(target).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if(PackagedExternalProgram.ReadShortcut(target) is { } packaged)return packaged;
                var shellLinkType = Type.GetTypeFromCLSID(
                    new Guid("00021401-0000-0000-C000-000000000046"), throwOnError: true)!;
                var shellLink = Activator.CreateInstance(shellLinkType)!;
                try
                {
                    ((System.Runtime.InteropServices.ComTypes.IPersistFile)shellLink).Load(target, 0); // STGM_READ
                    if(ExternalProgramShellDrop.ReadShortcutAppIdentity(shellLink) is { } identity)return identity;
                    var buffer = new StringBuilder(32768);
                    var link = (IShellLinkPath)shellLink;
                    Marshal.ThrowExceptionForHR(link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0));
                    target = buffer.ToString();
                    if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
                    {
                        buffer.Clear();
                        const uint rawPath = 4;
                        Marshal.ThrowExceptionForHR(link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, rawPath));
                        target = Environment.ExpandEnvironmentVariables(buffer.ToString());
                    }
                }
                finally { Marshal.FinalReleaseComObject(shellLink); }
            }
            if(PackagedExternalProgram.Normalize(target) is { } appTarget)return appTarget;
            if (!Path.IsPathFullyQualified(target) ||
                !Path.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(target)) return null;
            return Path.GetFullPath(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or COMException or InvalidCastException)
        {
            PCasaDiagnostics.Write("ExternalEditor.ResolveDrop", ex);
            return null;
        }
    }

    private UIElement MakeBrowseRow()
    {
        var row = new DockPanel();
        var browse = MakeButton(UiLanguage.T("Durchsuchen …"), Browse);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _exe.Margin = new Thickness(0, 0, 7, 0);
        row.Children.Add(_exe);
        return row;
    }

    private UIElement MakeExchangeRow()
    {
        var row = new DockPanel();
        var browse = MakeButton(UiLanguage.T("Durchsuchen …"), BrowseExchange);
        _browseExchangeButton = browse;
        var copy=MakeButton(UiLanguage.T("Pfad kopieren"),()=>
        {
            try{if(!string.IsNullOrWhiteSpace(_exchange.Text))Clipboard.SetText(_exchange.Text.Trim().Trim('"'));}
            catch(Exception ex){PcasaDialog.Show(this,ex.Message,Title,MessageBoxButton.OK,MessageBoxImage.Error);}
        });
        DockPanel.SetDock(copy,Dock.Right);
        row.Children.Add(copy);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _exchange.Margin = new Thickness(0, 0, 7, 0);
        _exchange.ToolTip = UiLanguage.T(
            "Bei Standard wird der PCasa-Sitzungsordner verwendet. Andernfalls ein eigener Ordner unter dem angegebenen Pfad.");
        row.Children.Add(_exchange);
        return row;
    }

    private void UpdateExchangeControls()
    {
        if (_changing) return;
        var isStandard = _standardExchange.IsChecked == true;
        if (isStandard)
            _exchange.Text = ExternalEditTransaction.DirectoryPath;
        _exchange.IsReadOnly = isStandard;
        _exchange.IsEnabled = _editingIndex >= 0;
        _exchange.Opacity = isStandard ? 0.7 : 1;
        _browseExchangeButton?.SetCurrentValue(IsEnabledProperty,
            _editingIndex >= 0 && !isStandard);
    }

    private Button? _browseExchangeButton;

    private static void AddField(Panel parent, string label, UIElement editor)
    {
        var caption = new TextBlock {
            Text = UiLanguage.T(label), Margin = new Thickness(0, 8, 0, 4) };
        parent.Children.Add(caption);
        if (editor is Control control) control.MinHeight = 28;
        parent.Children.Add(editor);
    }

    private static Button MakeButton(string label, Action action)
    {
        var button = new Button {
            Content = label, Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 6, 4), MinHeight = 30 };
        button.Click += (_, _) => action();
        return button;
    }

    private static Button AddButton(Panel parent, string label, Action action, double width)
    {
        var button = MakeButton(UiLanguage.T(label), action);
        button.MinWidth = width;
        parent.Children.Add(button);
        return button;
    }

    private UIElement MakeFormatSelector()
    {
        var groups = new StackPanel { Orientation = Orientation.Horizontal };
        _photoFormats.Content = UiLanguage.T("Foto");
        _videoFormats.Content = UiLanguage.T("Video");
        _photoFormats.Click += (_,_) => SelectFormatGroup(false,_photoFormats.IsChecked==true);
        _videoFormats.Click += (_,_) => SelectFormatGroup(true,_videoFormats.IsChecked==true);
        groups.Children.Add(_photoFormats);
        groups.Children.Add(_videoFormats);
        _formatPanel.Children.Add(groups);
        _formatPanel.Children.Add(new Expander
        {
            Header = UiLanguage.T("Details"), Content = _formats, IsExpanded = false,
            Margin = new Thickness(0,3,0,0)
        });
        return _formatPanel;
    }

    private void SelectFormatGroup(bool video,bool selected)
    {
        foreach (var (ext,box) in _formatChoices)
            if (VideoFormats.IsVideo("file"+ext)==video) box.IsChecked=selected;
        UpdateFormatGroups();
    }

    private void UpdateFormatGroups()
    {
        bool? State(bool video)
        {
            var choices = _formatChoices.Where(pair=>VideoFormats.IsVideo("file"+pair.Key)==video)
                .Select(pair=>pair.Value.IsChecked==true).ToArray();
            if (choices.Length==0 || !choices.Any(value=>value)) return false;
            return choices.All(value=>value) ? true : null;
        }
        // Indeterminate means a category has individual exclusions.
        _photoFormats.IsChecked=State(false);
        _videoFormats.IsChecked=State(true);
    }

    // RAW and PSD keep their existing separate capability switches. All
    // other catalog-supported extensions are selectable individually.
    private void LoadFormatChoices(string formats)
    {
        _originalFormats = formats;
        _formats.Children.Clear();
        _formatChoices.Clear();
        var known = CatalogMediaFormats.KnownExtensions
            .Where(ext => !CatalogMediaFormats.IsRawPath("file" + ext) && ext != ".psd")
            .ToArray();
        var pretend = new ExternalEditorProgram("format", "format.exe", formats);
        var selected = known.Where(ext => pretend.Matches("file" + ext))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = known.ToList();
        // Preserve previously configured explicit legacy formats, even
        // if no longer cataloged. Never silently discard a user's filter.
        foreach (var filter in formats.Split([',', ';', ' ', '\t', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (filter == "*" || filter.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                filter.Equals("photo", StringComparison.OrdinalIgnoreCase) ||
                filter.Equals("video", StringComparison.OrdinalIgnoreCase)) continue;
            var ext = filter.StartsWith("*.") ? filter[1..] :
                filter.StartsWith('.') ? filter : "." + filter;
            if (CatalogMediaFormats.IsRawPath("file" + ext) || ext.Equals(".psd", StringComparison.OrdinalIgnoreCase)) continue;
            if (!choices.Contains(ext, StringComparer.OrdinalIgnoreCase)) choices.Add(ext);
            selected.Add(ext);
        }
        foreach (var ext in choices)
        {
            var box = new CheckBox { Content = ext, IsChecked = selected.Contains(ext),
                MinWidth = 72, Margin = new Thickness(0, 3, 5, 3) };
            box.Click += (_,_) => UpdateFormatGroups();
            _formatChoices.Add(ext, box);
            _formats.Children.Add(box);
        }
        _originalFormatSelection = selected;
        UpdateFormatGroups();
    }

    private string SelectedFormats()
    {
        var selected = _formatChoices.Where(pair => pair.Value.IsChecked == true)
            .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Keep legacy group aliases and original serialized string if no
        // checkbox was changed. A user edit stores explicit extensions.
        return selected.SetEquals(_originalFormatSelection) ? _originalFormats :
            string.Join(";", _formatChoices.Keys.Where(selected.Contains));
    }

    private void CommitFields()
    {
        if (_changing || _editingIndex < 0 || _editingIndex >= _programs.Count) return;
        _programs[_editingIndex] = new ExternalEditorProgram(
            _name.Text.Trim(), _exe.Text.Trim().Trim('"'), SelectedFormats(),
            _panorama.IsChecked == true, _psd.IsChecked == true,
            _raw.IsChecked == true, _multi.IsChecked == true,
            _standardExchange.IsChecked == true ? null
                : _exchange.Text.Trim().Trim('"'));
    }

    private void RefreshList(int selected)
    {
        _changing = true;
        _list.ItemsSource = null;
        _list.ItemsSource = _programs;
        _list.SelectedIndex = _programs.Count == 0
            ? -1 : Math.Clamp(selected, 0, _programs.Count - 1);
        _changing = false;
        LoadFields(_list.SelectedIndex);
    }

    private void LoadFields(int index)
    {
        _fieldsRevision++;
        _editingIndex = index;
        var entry = index is >= 0 && index < _programs.Count
            ? _programs[index] : new ExternalEditorProgram("", "", "photo");
        _changing = true;
        _name.Text = entry.Name;
        _exe.Text = entry.ExecutablePath;
        LoadFormatChoices(entry.Formats);
        _exchange.Text = entry.ExchangeDirectory ??
            ExternalEditTransaction.DirectoryPath;
        _standardExchange.IsChecked = entry.ExchangeDirectory is null;
        _panorama.IsChecked = entry.Panorama;
        _psd.IsChecked = entry.Psd;
        _raw.IsChecked = entry.Raw;
        _multi.IsChecked = entry.MultiEdit;
        _name.IsEnabled = _exe.IsEnabled = _formatPanel.IsEnabled =
            _exchange.IsEnabled =
            _panorama.IsEnabled = _psd.IsEnabled = _raw.IsEnabled =
            _multi.IsEnabled = _standardExchange.IsEnabled = index >= 0;
        _changing = false;
        UpdateExchangeControls();
    }

    private void SelectProgram()
    {
        if (_changing) return;
        var selected = _list.SelectedIndex;
        CommitFields();
        LoadFields(selected);
    }

    private void AddProgram()
    {
        CommitFields();
        _programs.Add(new ExternalEditorProgram("", "", "photo"));
        RefreshList(_programs.Count - 1);
        _name.Focus();
    }

    private void Remove()
    {
        var index = _list.SelectedIndex;
        if (index < 0) return;
        _editingIndex = -1;
        _programs.RemoveAt(index);
        RefreshList(index);
    }

    private void Move(int direction)
    {
        CommitFields();
        var i = _list.SelectedIndex;
        var next = i + direction;
        if (i < 0 || next < 0 || next >= _programs.Count) return;
        (_programs[i], _programs[next]) = (_programs[next], _programs[i]);
        RefreshList(next);
    }

    private void Browse()
    {
        if (_editingIndex < 0) return;
        var start=ProgramPickerStart(_exe.Text);
        var dialog = new OpenFileDialog {
            Title = UiLanguage.T("Programmdatei auswählen"),
            Filter = "Windows-Programme (*.exe)|*.exe|Alle Dateien (*.*)|*.*",
            InitialDirectory=start.Directory, FileName=start.FileName,
            CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) _exe.Text = dialog.FileName;
    }

    internal static (string Directory,string FileName) ProgramPickerStart(string configured)
    {
        var path=configured.Trim().Trim('"');
        if(Path.IsPathFullyQualified(path))
        {
            var directory=Path.GetDirectoryName(path);
            if(directory is not null && File.Exists(path))
                return (directory,Path.GetFileName(path));
            while(!string.IsNullOrEmpty(directory))
            {
                if(Directory.Exists(directory))return (directory,string.Empty);
                directory=Path.GetDirectoryName(directory);
            }
        }
        return (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),string.Empty);
    }

    private void BrowseExchange()
    {
        if (_editingIndex < 0 || _standardExchange.IsChecked == true) return;
        var picker = new OpenFolderDialog
        {
            Title = UiLanguage.T("Austauschverzeichnis auswählen"),
            Multiselect = false
        };
        if (Directory.Exists(_exchange.Text))
            picker.InitialDirectory = _exchange.Text;
        if (picker.ShowDialog(this) == true)
            _exchange.Text = picker.FolderName;
    }

    // Saving a definition is independent of executable availability.
    private ExternalEditorSettings SaveConfiguration()
    {
        CommitFields();
        if (_programs.Any(entry=>string.IsNullOrWhiteSpace(entry.Name)))
            throw new InvalidDataException(UiLanguage.T("Bitte einen Programmnamen eingeben."));
        var settings = new ExternalEditorSettings { Programs = _programs.ToList() };
        settings.Save();
        // Replacing an immutable List<T> entry does not notify WPF.
        // Republish the list immediately, retaining the current selection.
        RefreshList(_editingIndex);
        return settings;
    }

    private async void Save(bool close)
    {
        if (_resolvingProgramDrop || _saving) return;
        var root = (UIElement)Content;
        _saving = true;
        root.IsEnabled = false;
        try
        {
            var settings=SaveConfiguration();
            SavedSettings = settings;
            // Icon extraction occurs only at configuration or startup.
            // Existing packaged definitions may predate Shell icon support;
            // EnsureCaptured retries missing icons without re-extracting hits.
            var executables = settings.Programs.Select(p => p.ExecutablePath)
                .Where(path=>!string.IsNullOrWhiteSpace(path)&&
                    (!_originalExecutablePaths.Contains(path)||PackagedExternalProgram.Normalize(path) is not null))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await Task.Run(() =>
            {
                foreach (var exe in executables)
                {
                    try { ExternalEditorIconStore.EnsureCaptured(exe); }
                    catch (Exception ex)
                    { PCasaDiagnostics.Write("ExternalEditor.ConfigureIcon", ex); }
                }
                try { ExternalEditorIconStore.RemoveUnused(settings.Programs); }
                catch (Exception ex)
                { PCasaDiagnostics.Write("ExternalEditor.PruneIconCache", ex); }
            });
            _originalExecutablePaths.Clear();
            _originalExecutablePaths.UnionWith(settings.Programs.Select(p => p.ExecutablePath));
            if (close)
            {
                _saving = false;
                DialogResult = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message,
                UiLanguage.T("Externe Programme verwalten"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _saving = false;
            if (!_windowClosed) root.IsEnabled = true;
        }
    }
}


