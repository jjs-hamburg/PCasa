using System.IO;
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
    private readonly TextBox _formats = new();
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
        Height = 520;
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
        Grid.SetColumn(right, 2);
        root.Children.Add(right);
        AddField(right, "Name im Menü", _name);
        AddField(right, "Programmdatei (*.exe)", MakeBrowseRow());
        AddField(right, "Dateiformate", _formats);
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
        AddButton(footer, "Speichern", Save, 90).IsDefault=true;
        RefreshList(0);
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

    private void CommitFields()
    {
        if (_changing || _editingIndex < 0 || _editingIndex >= _programs.Count) return;
        _programs[_editingIndex] = new ExternalEditorProgram(
            _name.Text.Trim(), _exe.Text.Trim().Trim('"'), _formats.Text.Trim(),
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
        _editingIndex = index;
        var entry = index is >= 0 && index < _programs.Count
            ? _programs[index] : new ExternalEditorProgram("", "", "photo");
        _changing = true;
        _name.Text = entry.Name;
        _exe.Text = entry.ExecutablePath;
        _formats.Text = entry.Formats;
        _exchange.Text = entry.ExchangeDirectory ??
            ExternalEditTransaction.DirectoryPath;
        _standardExchange.IsChecked = entry.ExchangeDirectory is null;
        _panorama.IsChecked = entry.Panorama;
        _psd.IsChecked = entry.Psd;
        _raw.IsChecked = entry.Raw;
        _multi.IsChecked = entry.MultiEdit;
        _name.IsEnabled = _exe.IsEnabled = _formats.IsEnabled =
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
        return settings;
    }

    private async void Save()
    {
        try
        {
            var settings=SaveConfiguration();
            // EXE icon extraction occurs ONLY when editor definitions are
            // explicitly saved. Viewer/card opening never extracts them.
            // Unchanged programs need no new icon extraction on save.
            var executables = settings.Programs.Select(p => p.ExecutablePath)
                .Where(path=>!string.IsNullOrWhiteSpace(path)&&!_originalExecutablePaths.Contains(path))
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
            SavedSettings = settings;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message,
                UiLanguage.T("Externe Programme verwalten"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
