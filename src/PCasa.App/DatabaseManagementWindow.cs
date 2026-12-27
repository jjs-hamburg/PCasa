using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

/// <summary>
/// Compact local-database control surface. File picking and root remapping
/// use native Windows dialogs; paths are never typed in editable text boxes.
/// </summary>
public sealed class DatabaseManagementWindow : Window
{
    private readonly DatabaseMaintenance _maintenance;
    private readonly Func<DatabaseMaintenance.Request, bool> _startMaintenance;
    private readonly Func<string,DatabaseMaintenance.SettingsSelection,bool>? _startBackup;
    private readonly BackupSettingsChoices _backupSettings=new(DatabaseMaintenance.SettingCategories);
    private readonly TextBlock _status;
    private bool _busy;
    private bool _backupBusy;
    private Grid? _operationButtons;

    public DatabaseManagementWindow(DatabaseMaintenance maintenance,
        Func<DatabaseMaintenance.Request, bool> startMaintenance,
        Func<string,DatabaseMaintenance.SettingsSelection,bool>? startBackup = null)
    {
        _maintenance = maintenance;
        _startMaintenance = startMaintenance;
        _startBackup = startBackup;
        Title = "PCasa – " + UiLanguage.T("Datenbankverwaltung");
        Width = 720;
        MinWidth = 640;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 80;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");
        var root = new StackPanel { Margin = new Thickness(19, 16, 19, 17) };
        Content = new ScrollViewer{Content=root,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        root.Children.Add(new TextBlock
        {
            Text = UiLanguage.T("Datenbankverwaltung"),
            FontSize = 19, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 14)
        });
        _status = new TextBlock
        {
            Text = UiLanguage.T("Datenbankinformationen werden gelesen …"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14),
            MinHeight = 108
        };
        root.Children.Add(_status);
        var buttons = new Grid { Margin = new Thickness(0, 4, 0, 6) };
        _operationButtons = buttons;
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(left);
        Grid.SetColumn(right, 1);
        buttons.Children.Add(right);
        root.Children.Add(buttons);
        Add(left, "Datenbank sichern …", Backup);
        Add(right, "Datenbank wiederherstellen …", Restore);
        Add(left, "Datenbank optimieren", Optimize);
        Add(right, "Datenbank zurücksetzen …", Reset);
        var backupChoices = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        backupChoices.Children.Add(new TextBlock
        {
            Text = UiLanguage.T("Zusätzlich sichern"), Margin = new Thickness(0, 0, 0, 6)
        });
        backupChoices.Children.Add(_backupSettings);
        root.Children.Add(backupChoices);
        var storage=new Grid{Margin=new Thickness(0,8,0,0)};
        storage.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        storage.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        storage.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        storage.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        storage.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        storage.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        var rawLabel=new TextBlock{Text=UiLanguage.T("RAW-Vorschau-Cache (GB)"),VerticalAlignment=VerticalAlignment.Center};
        storage.Children.Add(rawLabel);
        var rawLimit=new TextBox{Width=90,Margin=new Thickness(4),Text=(RawPreviewOptions.Load().MaximumBytes/1073741824d).ToString("0.###",CultureInfo.CurrentCulture)};
        Grid.SetColumn(rawLimit,1);storage.Children.Add(rawLimit);
        var applyRaw=new Button{Content=UiLanguage.T("Übernehmen"),Padding=new Thickness(9,4,9,4),Margin=new Thickness(4)};
        Grid.SetColumn(applyRaw,2);storage.Children.Add(applyRaw);
        var cacheNote=new TextBlock{Text=UiLanguage.T("0 GB: RAW-Vorschauen nur bei Bedarf erzeugen und anschließend löschen."),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,6)};
        Grid.SetRow(cacheNote,1);Grid.SetColumnSpan(cacheNote,3);storage.Children.Add(cacheNote);
        var undoOptions=new Button{Content=UiLanguage.T("Undo-Einstellungen"),Height=35,Margin=new Thickness(0,3,0,3)};
        Grid.SetRow(undoOptions,2);Grid.SetColumnSpan(undoOptions,3);storage.Children.Add(undoOptions);
        undoOptions.Click+=(_,_)=>{if(!_busy)new UndoOptionsWindow(this,UndoOptions.Load()).ShowDialog();};
        applyRaw.Click+=async (_,_)=>{
            if(_busy)return;
            if(!double.TryParse(rawLimit.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var gb)||
                !double.IsFinite(gb)||gb<0||gb>RawPreviewOptions.MaximumAllowedBytes/1073741824d)
            {
                PcasaDialog.Show(this,UiLanguage.T("Ungültige Zahl."),Title,MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            var options=new RawPreviewOptions{MaximumBytes=(long)(gb*1073741824d)};
            _busy=true;applyRaw.IsEnabled=undoOptions.IsEnabled=false;
            if(_operationButtons is not null)_operationButtons.IsEnabled=false;
            try
            {
                var bytes=await Task.Run(()=>{options.Save();return RawPreviewCache.Shared.SetLimit(options.MaximumBytes);});
                cacheNote.Text=UiLanguage.Format("RAW-Vorschau-Cache: {0:N2} GB belegt.",bytes/1073741824d);
            }
            catch(Exception ex){PcasaDialog.Show(this,ex.Message,Title,MessageBoxButton.OK,MessageBoxImage.Error);}
            finally
            {
                _busy=false;applyRaw.IsEnabled=undoOptions.IsEnabled=true;
                if(_operationButtons is not null)_operationButtons.IsEnabled=true;
            }
        };
        root.Children.Add(storage);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var explanation = new TextBlock
        {
            Text = UiLanguage.T("Originalfotos werden durch die Datenbankverwaltung nie verändert."),
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(explanation, Dock.Left);
        footer.Children.Add(explanation);
        var close = new Button
        {
            Content = UiLanguage.T("Schließen"), Width = 92, Height = 30, IsDefault=true, IsCancel=true,
            Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        footer.Children.Add(close);
        root.Children.Add(footer);
        Loaded += async (_, _) => await RefreshInfoAsync();
        Closing += (_, args) =>
        {
            // Keep the visible status window alive until the SQLite snapshot
            // and corresponding cache archive have been completely published.
            if (_backupBusy||_busy&& !applyRaw.IsEnabled) args.Cancel = true;
        };
    }

    private static void Add(Panel parent, string label, Action action)
    {
        var button = new Button
        {
            Content = UiLanguage.T(label),
            Height = 39, Margin = new Thickness(0, 0, 0, 10),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        button.Click += (_, _) => action();
        parent.Children.Add(button);
    }

    private async Task RefreshInfoAsync()
    {
        try
        {
            var summary = await Task.Run(_maintenance.ReadSummary);
            if (_backupBusy) return; // An older info read must not erase the live backup status.
            _status.Text = UiLanguage.Format(
                "Datenbank: {0}\nFotos: {1:N0}    Überwachte Verzeichnisse: {2:N0}\n" +
                "Datenbankgröße: {3:N1} MB    Vorschaudaten: {4:N1} MB\n" +
                "Offene Aufträge: {5:N0}    Vorgemerkte Tag-Änderungen: {6:N0}",
                summary.Path, summary.Images, summary.Roots,
                summary.DatabaseBytes / 1048576.0,
                summary.CacheBytes / 1048576.0,
                summary.OpenTasks, summary.OpenWrites);
        }
        catch (Exception ex)
        {
            if (!_backupBusy)
                _status.Text = UiLanguage.T("Datenbankinformationen nicht verfügbar: ") +
                               ex.Message;
        }
    }

    private void Begin(DatabaseMaintenance.Request request)
    {
        if (_busy) return;
        _busy = true;
        if (!_startMaintenance(request))
            _busy = false;
        else
            Close();
    }

    private async void Backup()
    {
        if (_busy) return;
        var picker = new SaveFileDialog
        {
            Title = UiLanguage.T("PCasa-Datenbank sichern"),
            Filter = "PCasa-Sicherung (*.pcasa.zip)|*.pcasa.zip",
            FileName = "PCasa-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".pcasa.zip",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != true) return;
        await BackupToAsync(picker.FileName);
    }

    // A backup is READ-ONLY and runs with PCasa open. The SQLite online
    // backup and thumbnail archive share the existing cache lock, so the
    // referenced thumbnail packs cannot be compacted away mid-snapshot.
    // Restore/reset still require the separate offline maintenance process.
    internal async Task BackupToAsync(string destination)
    {
        if (_busy) return;
        var settings = _backupSettings.Selection;
        if (_startBackup is not null)
        {
            // The owner registers the job in the ONE scheduler, then this
            // dialog closes. The existing shared progress presenter remains
            // visible (or user-hidden) for the entire backup lifetime.
            if (_startBackup(destination, settings)) Close();
            return;
        }
        // Keep the standalone fallback for callers without a MainWindow.
        _busy = _backupBusy = true;
        if (_operationButtons is not null) _operationButtons.IsEnabled = false;
        _status.Text = UiLanguage.T(
            "Sicherung läuft: Datenbank und Vorschaudaten werden konsistent gespeichert …");
        try
        {
            await Task.Run(() => _maintenance.Backup(destination, settings: settings));
            _status.Text = UiLanguage.T("Sicherung erfolgreich erstellt: ") + destination;
            PcasaDialog.Show(this, UiLanguage.T("Sicherung erfolgreich erstellt.") +
                Environment.NewLine + destination,
                UiLanguage.T("Datenbank sichern"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _status.Text = UiLanguage.T("Sicherung fehlgeschlagen: ") + ex.Message;
            PcasaDialog.Show(this, ex.Message,
                UiLanguage.T("Datenbank sichern"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = _backupBusy = false;
            if (_operationButtons is not null) _operationButtons.IsEnabled = true;
        }
    }

    private async void Restore()
    {
        if (_busy) return;
        var picker = new OpenFileDialog
        {
            Title = UiLanguage.T("PCasa-Sicherung auswählen"),
            Filter = "PCasa-Sicherung (*.pcasa.zip)|*.pcasa.zip|ZIP (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        _busy = true;
        _status.Text = UiLanguage.T("Sicherung wird geprüft …");
        try
        {
            var backup = await Task.Run(() => _maintenance.InspectBackupDetails(picker.FileName));
            var select = new DatabaseRestoreFoldersWindow(backup.Folders, backup.AvailableSettings,backup.AvailableCategories) { Owner = this };
            if (select.ShowDialog() == true)
            {
                var pending = select.Selections;
                var included = pending.Count(choice => choice.Include);
                var approve = PcasaDialog.Show(this,
                    !select.RestoreCatalog?UiLanguage.T("Nur ausgewählte Einstellungen wiederherstellen? PCasa wird neu gestartet."):UiLanguage.Format(
                        "{0:N0} Verzeichnisse werden übernommen. Nicht ausgewählte Bestände des Zielkatalogs bleiben erhalten. Die Originaldateien bleiben unberührt.\n\n" +
                        "PCasa wird zur Wiederherstellung neu gestartet. Fortfahren?",
                        included),
                    UiLanguage.T("Datenbank wiederherstellen"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (approve == MessageBoxResult.Yes)
                {
                    _busy = false;
                    Begin(new DatabaseMaintenance.Request(
                        "restore", picker.FileName, pending, 0,
                        select.RebuildDamagedPreviews, select.Settings,select.RestoreCatalog));
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Sicherung ungültig"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            if (IsLoaded && IsVisible) await RefreshInfoAsync();
        }
    }

    private void Optimize()
    {
        if (PcasaDialog.Show(this,
            UiLanguage.T("PCasa wird zur Optimierung der lokalen Datenbank beendet und anschließend neu gestartet. Fortfahren?"),
            UiLanguage.T("Datenbank optimieren"),
            MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Begin(new DatabaseMaintenance.Request("optimize", null, [], 0));
    }

    private void Reset()
    {
        if (PcasaDialog.Show(this,
            UiLanguage.T("Die lokale PCasa-Datenbank einschließlich aller Katalogeinträge, " +
                         "Aufträge und Vorschaudaten wird gelöscht. Originalfotos und Programmeinstellungen bleiben erhalten.\n\nFortfahren?"),
            UiLanguage.T("Datenbank zurücksetzen"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (PcasaDialog.Show(this,
            UiLanguage.T("Letzte Bestätigung: Auch noch nicht ausgeführte GPS- und Tag-Aufträge " +
                         "werden unwiderruflich verworfen. Die lokale Datenbank wird vollständig neu angelegt.\n\nJetzt zurücksetzen?"),
            UiLanguage.T("Datenbank endgültig zurücksetzen"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Begin(new DatabaseMaintenance.Request("reset", null, [], 0));
    }
}

public sealed class DatabaseRestoreFoldersWindow : Window
{
    private sealed class Entry(DatabaseMaintenance.FolderInfo folder)
    {
        public DatabaseMaintenance.FolderInfo Folder { get; } = folder;
        public bool Include { get; set; } = folder.Location == DatabaseMaintenance.RestoreLocation.Matching;
        public string? TargetIdentity { get; set; } = folder.TargetIdentity;
        public string Target { get; set; } = folder.LocalPath;
    }

    private readonly List<Entry> _entries;
    private readonly CheckBox _rebuildDamagedPreviews;
    private readonly BackupSettingsChoices _restoreSettings;
    private readonly CheckBox _restoreCatalog=new(){Content=UiLanguage.T("Datenbank und Vorschaudaten wiederherstellen"),IsChecked=true,
        Margin=new Thickness(4,0,4,8)};
    public DatabaseMaintenance.SettingsSelection Settings=>_restoreSettings.Selection;
    public bool RestoreCatalog=>_restoreCatalog.IsChecked==true;
    public bool RebuildDamagedPreviews => _rebuildDamagedPreviews.IsChecked == true;
    public DatabaseMaintenance.FolderChoice[] Selections =>
        _entries.Select(e => new DatabaseMaintenance.FolderChoice(
            e.Folder.Id, e.Folder.LocalPath, e.Folder.CanonicalPath,
            e.Target, e.Include, e.TargetIdentity)).ToArray();

    public DatabaseRestoreFoldersWindow(
        IReadOnlyList<DatabaseMaintenance.FolderInfo> folders,
        DatabaseMaintenance.SettingsSelection availableSettings = default,IReadOnlyList<string>? availableCategories=null)
    {
        _entries = folders.Select(f => new Entry(f)).ToList();
        Title = "PCasa – " + UiLanguage.T("Verzeichnisse wiederherstellen");
        Width = 900;
        // A single restored folder should not occupy a full-size list dialog.
        // Keep the large, scrollable workspace only for substantial backups.
        Height = Math.Min(SystemParameters.WorkArea.Height - 70,
            Math.Clamp(425 + folders.Count * 50, 520, 800));
        MinWidth = 740;
        MinHeight = 365;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");
        var body = new DockPanel { Margin = new Thickness(15) };
        Content = body;
        var heading = new TextBlock
        {
            Text = UiLanguage.T("Verzeichnisse aus der Sicherung auswählen. " +
                "Abgewählte Verzeichnisse werden nicht wiederhergestellt. Für einen neuen Zielpfad auf „…“ klicken."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 2, 4, 15)
        };
        DockPanel.SetDock(heading, Dock.Top);
        body.Children.Add(heading);
        DockPanel.SetDock(_restoreCatalog,Dock.Top);body.Children.Add(_restoreCatalog);
        var bottom = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var cancel = new Button { Content = UiLanguage.T("Abbrechen"), IsCancel=true,
            MinWidth = 100, Height = 32, Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        var accept = new Button { Content = UiLanguage.T("Weiter"),
            MinWidth = 100, Height = 32, Margin = new Thickness(8, 0, 0, 0),
            IsDefault = true };
        accept.Click += (_, _) =>
        {
            try
            {
                if(RestoreCatalog)DatabaseMaintenance.ValidateRestoreChoices(folders, Selections);
                else if(Settings.Categories is not {Length:>0})
                    throw new InvalidDataException(UiLanguage.T("Keine Einstellungen ausgewählt."));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                PcasaDialog.Show(this, ex.Message, "PCasa", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DialogResult = true;
            Close();
        };
        bottom.Children.Add(cancel);
        bottom.Children.Add(accept);
        DockPanel.SetDock(bottom, Dock.Bottom);
        body.Children.Add(bottom);
        var restoreChoices = new StackPanel { Margin = new Thickness(4, 8, 4, 0) };
        restoreChoices.Children.Add(new TextBlock{Text=UiLanguage.T("Einstellungen wiederherstellen"),Margin=new Thickness(0,0,0,4)});
        var available=availableCategories??DatabaseMaintenance.SettingCategories.Where(category=>
            category is "Externe Programme" or "RAW / Panorama"?availableSettings.ExternalPrograms:availableSettings.ProgramSettings).ToArray();
        _restoreSettings=new BackupSettingsChoices(available);
        restoreChoices.Children.Add(_restoreSettings);
        DockPanel.SetDock(restoreChoices, Dock.Bottom);
        body.Children.Add(restoreChoices);
        _rebuildDamagedPreviews = new CheckBox
        {
            Content = UiLanguage.T("Bei beschädigten Vorschaudaten nur den Katalog retten und Vorschauen neu aufbauen"),
            Margin = new Thickness(4, 8, 4, 0),
            IsChecked = false
        };
        DockPanel.SetDock(_rebuildDamagedPreviews, Dock.Bottom);
        body.Children.Add(_rebuildDamagedPreviews);
        var scroller = new ScrollViewer {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        body.Children.Add(scroller);
        var items = new StackPanel();
        scroller.Content = items;
        CalmDialogScroll.Attach(scroller);
        void SyncRestoreCatalog()
        {
            scroller.IsEnabled=RestoreCatalog;
            _rebuildDamagedPreviews.IsEnabled=RestoreCatalog;
        }
        _restoreCatalog.Checked+=(_,_)=>SyncRestoreCatalog();_restoreCatalog.Unchecked+=(_,_)=>SyncRestoreCatalog();
        SyncRestoreCatalog();
        foreach (var entry in _entries)
            AddEntry(items, entry);
    }

    private void AddEntry(Panel items, Entry entry)
    {
        var panel = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(5, 5, 5, 5)
        };
        panel.SetResourceReference(Border.BorderBrushProperty, "PcasaDividerBrush");
        items.Children.Add(panel);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(41) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(83) });
        panel.Child = row;
        var check = new CheckBox { IsChecked = entry.Include, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0) };
        row.Children.Add(check);
        var pathBlock = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pathBlock, 1);
        row.Children.Add(pathBlock);
        var old = new TextBlock { Text = entry.Folder.LocalPath,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = entry.Folder.LocalPath };
        pathBlock.Children.Add(old);
        var target = new TextBlock
        {
            Text = "→  " + entry.Target,
            Visibility = Visibility.Collapsed,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = entry.Target,
            Margin = new Thickness(0, 5, 0, 0)
        };
        pathBlock.Children.Add(target);
        void UpdateAppearance()
        {
            var remapped = !string.Equals(entry.Target,entry.Folder.LocalPath,StringComparison.OrdinalIgnoreCase);
            var normal = entry.Include;
            old.SetResourceReference(TextBlock.ForegroundProperty, normal ? "PcasaTextBrush" : "PcasaMutedTextBrush");
            target.SetResourceReference(TextBlock.ForegroundProperty, normal ? "PcasaTextBrush" : "PcasaMutedTextBrush");
            target.Visibility = remapped ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateAppearance();
        var browse = new Button { Content = "…", Width = 35, Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = UiLanguage.T("Neues Zielverzeichnis mit der Maus auswählen") };
        Grid.SetColumn(browse, 2);
        row.Children.Add(browse);
        var original = new Button { Content = UiLanguage.T("Original"),
            Width = 73, Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = UiLanguage.T("Ursprünglichen Pfad wiederherstellen") };
        Grid.SetColumn(original, 3);
        row.Children.Add(original);
        check.Checked += (_, _) => {
            entry.Include = true;
            UpdateAppearance();
        };
        check.Unchecked += (_, _) => {
            entry.Include = false;
            UpdateAppearance();
        };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog
            {
                Title = UiLanguage.T("Neues Zielverzeichnis auswählen"),
                Multiselect = false
            };
            if (Directory.Exists(entry.Target))
                dialog.InitialDirectory = entry.Target;
            if (dialog.ShowDialog(this) == true)
            {
                entry.Target = dialog.FolderName;
                entry.TargetIdentity = null;
                entry.Include = true; check.IsChecked = true;
                UpdateAppearance();
                target.Text = "→  " + entry.Target;
                target.ToolTip = entry.Target;
            }
        };
        original.Click += (_, _) =>
        {
            entry.Target = entry.Folder.LocalPath;
            entry.TargetIdentity = entry.Folder.TargetIdentity;
            entry.Include = entry.Folder.Location == DatabaseMaintenance.RestoreLocation.Matching;
            check.IsChecked = entry.Include;
            UpdateAppearance();
            target.Text = "→  " + entry.Target;
            target.ToolTip = entry.Target;
        };
    }
}




// The same category catalog drives both backup and restore, without a
// separate set of checkbox-specific flags or archive entry names.
internal sealed class BackupSettingsChoices : WrapPanel
{
    private readonly Dictionary<string,CheckBox> _choices=new(StringComparer.Ordinal);
    public BackupSettingsChoices(IEnumerable<string> available)
    {
        var enabled=available.ToHashSet(StringComparer.Ordinal);
        foreach(var category in DatabaseMaintenance.SettingCategories)
        {
            var choice=new CheckBox{Content=UiLanguage.T(category),IsEnabled=enabled.Contains(category),
                IsChecked=enabled.Contains(category),Margin=new Thickness(0,0,8,5),MinWidth=185};
            _choices.Add(category,choice);Children.Add(choice);
        }
    }
    public DatabaseMaintenance.SettingsSelection Selection=>DatabaseMaintenance.SettingsSelection.Granular(
        _choices.Where(pair=>pair.Value.IsEnabled&&pair.Value.IsChecked==true).Select(pair=>pair.Key));
}
