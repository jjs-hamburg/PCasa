using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // In-flight counts are UI-thread ownership markers, NOT a second queue.
    // Multiple manual transfers all enter the same scheduler manual lane;
    // none may be silently discarded by a local boolean guard.
    private int _outstandingGalleryMutations;
    private int _outstandingFileTransfers;
    private bool _galleryFileOperationRunning => _outstandingGalleryMutations != 0;
    private bool _manualFileTransferActive => _outstandingFileTransfers != 0;

    private sealed record GalleryFileOperation(string Source, string Destination,
        bool Move, bool Replace, long? CatalogImageId, long? ExistingTargetId);

    // Only a fallback for selected IDs absent from the current browse index.
    // This cache is populated by scheduler catalog reads before mouse dragging;
    // no await may ever interrupt an active WPF mouse gesture.
    private readonly Dictionary<long, string> _dragSelectionPathCache = new();
    // Immutable catalog browse projection, indexed ONCE at publication.
    // MouseMove/DoDragDrop cannot enumerate 500k thumbnails or open SQLite.
    private Dictionary<long, BrowseThumbnailIndexEntry> _dragPublishedImages = [];
    private Dictionary<long, string> _dragPublishedFolders = [];

    private void RebuildDragPublishedIndex()
    {
        _dragPublishedImages = _browseIndex.ToDictionary(image => image.ImageId);
    }


    private async Task<string[]> SelectedGalleryPathsAsync(long[] selectedIds)
        => (await SelectedGalleryImagePathsAsync(selectedIds))
            .Select(item => item.Path).ToArray();

    private async Task<(long Id, string Path)[]> SelectedGalleryImagePathsAsync(
        long[] selectedIds, SchedulerPriority priority = SchedulerPriority.Interactive)
    {
        if (selectedIds.Length == 0) return [];

        // The gallery index is a disposable, read-only catalog projection.
        // Use it immediately without touching SQLite or the filesystem.
        var selected = selectedIds.ToHashSet();
        var folders = _dragPublishedFolders;
        var pathsById = new Dictionary<long, string>(selected.Count);
        foreach (var id in selected)
            if (_dragSelectionPathCache.TryGetValue(id, out var cachedPath))
                pathsById[id] = cachedPath;
        foreach (var id in selectedIds)
        {
            if (_dragPublishedImages.TryGetValue(id, out var image) &&
                folders.TryGetValue(image.PhotoFolderId, out var folderPath))
                pathsById[id] = Path.Combine(folderPath, image.FileName);
        }

        var missingIds = selected.Where(id => !pathsById.ContainsKey(id)).ToArray();
        if (missingIds.Length > 0)
        {
            // A selected image may have no prepared thumbnail tier. Read its
            // authoritative path on the catalog-read lane, NEVER on the WPF
            // dispatcher. The selection snapshot also prevents later clicks
            // from changing this particular drag or clipboard request.
            var uncachedPaths = await _scheduler.RunAsync(
                $"catalog:selected-gallery-paths:{Guid.NewGuid():N}",
                priority,
                token =>
                {
                    var result = new Dictionary<long, string>();
                    using var db = _database.OpenConnection();
                    foreach (var group in missingIds.Chunk(400))
                    {
                        token.ThrowIfCancellationRequested();
                        using var command = db.CreateCommand();
                        var placeholders = group.Select((_, i) => "$id" + i).ToArray();
                        for (var i = 0; i < group.Length; i++)
                            command.Parameters.AddWithValue(placeholders[i], group[i]);
                        command.CommandText = "SELECT id, local_path FROM images WHERE id IN (" +
                            string.Join(",", placeholders) + ");";
                        using var reader = command.ExecuteReader();
                        while (reader.Read())
                            result[reader.GetInt64(0)] = reader.GetString(1);
                    }
                    return result;
                }, workKind: SchedulerWorkKind.CatalogRead);
            foreach (var (id, path) in uncachedPaths)
            {
                pathsById[id] = path;
                _dragSelectionPathCache[id] = path;
            }
        }
        return pathsById
            .Select(item => (Id: item.Key, Path: item.Value))
            .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // Called SYNCHRONOUSLY from MouseMove. A native OLE drag can only start
    // while the initiating mouse button remains pressed. Waiting for SQLite
    // here silently loses the gesture, even if the read later succeeds.
    private string[]? PreparedDragFilesOrQueueLookup(long[] selectedIds,Func<bool>? stillSelected=null)
    {
        var pending = SelectedGalleryPathsAsync(selectedIds);
        if (!pending.IsCompletedSuccessfully)
        {
            StatusText.Text = "Bildpfade werden vorbereitet – anschließend erneut ziehen";
            _ = CompleteDeferredDragLookupAsync(pending, selectedIds,stillSelected);
            return null;
        }
        var paths = pending.GetAwaiter().GetResult();
        if (paths.Length != selectedIds.Length)
        {
            StatusText.Text = "Nicht alle ausgewählten Dateien sind im Katalog vorhanden";
            return null;
        }
        return paths;
    }

    private async Task CompleteDeferredDragLookupAsync(
        Task<string[]> pending, long[] selectedIds,Func<bool>? stillSelected)
    {
        try
        {
            var paths = await pending;
            if (Dispatcher.HasShutdownStarted ||
                !(stillSelected?.Invoke()??_selectedImageIds.SetEquals(selectedIds))) return;
            StatusText.Text = paths.Length == selectedIds.Length
                ? "Bildpfade vorbereitet – jetzt erneut ziehen"
                : "Nicht alle ausgewählten Dateien sind im Katalog vorhanden";
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.PrepareDrag", ex);
            if (!Dispatcher.HasShutdownStarted)
                StatusText.Text = "Bildpfade konnten nicht geladen werden";
        }
    }

    private async Task CopyGalleryFilesToClipboardAsync(bool cut)
    {
        if(VirtualCollectionActive)cut=false;
        if(RejectFaceFileOperation(cut ? "ClipboardCut" : "ClipboardCopy"))return;
        var selected = _selectedImageIds.ToArray();
        if (selected.Length == 0) return;
        try
        {
            var paths = await SelectedGalleryPathsAsync(selected);
            if (paths.Length == 0 || Dispatcher.HasShutdownStarted ||
                RejectFaceFileOperation(cut ? "ClipboardCutAfterLookup" : "ClipboardCopyAfterLookup")) return;
            var data = new DataObject(DataFormats.FileDrop, paths);
            data.SetData(VirtualImageDragFormat,string.Join(",",selected));
            data.SetData("Preferred DropEffect",
                new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1)));
            Clipboard.SetDataObject(data, true);
            StatusText.Text = cut
                ? $"{paths.Length:N0} Datei(en) zum Verschieben vorgemerkt"
                : $"{paths.Length:N0} Datei(en) kopiert";
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.CopyToClipboard", ex);
            if (!Dispatcher.HasShutdownStarted)
                StatusText.Text = "Ausgewählte Bildpfade konnten nicht gelesen werden";
        }
    }

    private async Task PasteGalleryFilesAsync()
    {
        if(RejectFaceFileOperation("ClipboardPaste"))return;
        if(_virtualFolderId is {Length:>0} folder)
        {
            var ids=ParseVirtualImageIds(Clipboard.GetData(VirtualImageDragFormat));
            if(ids.Length==0&&Clipboard.ContainsFileDropList())ids=Clipboard.GetFileDropList().Cast<string>().Select(CatalogImageIdAtPath).OfType<long>().ToArray();
            await AssignVirtualImagesAsync(folder,ids);
            return;
        }
        if(VirtualCollectionActive)return;
        if (!Clipboard.ContainsFileDropList()) return;
        if (SelectedGalleryDirectory() is not string target)
        {
            StatusText.Text = UiLanguage.T("Zum Einfügen einen Zielordner im Ordnerbaum auswählen");
            return;
        }
        var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
        var move = false;
        if (Clipboard.GetData("Preferred DropEffect") is MemoryStream stream &&
            stream.Length >= 4)
        {
            stream.Position = 0;
            move = (new BinaryReader(stream).ReadInt32() & 2) != 0;
        }
        await TransferGalleryFilesFromAsync(paths, target, move, "ClipboardPaste");
    }

    private string? SelectedGalleryDirectory()
    {
        if ((FoldersTree.SelectedItem as TreeViewItem)?.Tag is
            not FolderTreeTag tag) return null;
        // Only capture the selected tree path. NAS reachability and monitoring
        // validity are checked by the actual scheduler operation below.
        return tag.FullPath;
    }

    private bool IsMonitoredGalleryDestination(string path)
    {
        // The scanner and the file operation must resolve the SAME owning
        // root. A permissive outer root cannot override the exclusion of a
        // nested monitored root.
        var root = FolderExclusionRules.FindOwner(
            path, _folderRepository.GetAll());
        return root is not null &&
            !FolderExclusionRules.IsExcluded(path,
                _folderRepository.GetExcludedPaths(root.Id));
    }

    private long? CatalogImageIdAtPath(string path)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM images WHERE local_path = $path COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", path);
        return cmd.ExecuteScalar() is { } value ? Convert.ToInt64(value) : null;
    }

    private static string UniqueCopyPath(string target, IReadOnlySet<string> reserved)
        => ExternalCopyNames.NextAvailable(target, reserved, requireCopySuffix: true);

    private enum NameConflict { Replace, KeepBoth, Skip, Cancel }

    private sealed record FileConflictChoice(NameConflict Choice,bool ApplyAll);

    private FileConflictChoice ResolveFileConflict(string path,bool multiple)
    {
        // Explicit four-way choice; never silently overwrite a source photo.
        var choice = NameConflict.Cancel;
        var dialog = new Window
        {
            Owner = this,
            Title = UiLanguage.T("Datei bereits vorhanden"),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "PcasaPanelBrush");
        var panel = new StackPanel { Margin = new Thickness(18) };
        var message = new TextBlock
        {
            Text = UiLanguage.T("Am Ziel existiert bereits:") + "\n" + Path.GetFileName(path),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        panel.Children.Add(message);
        var all=new CheckBox{Content=UiLanguage.T("Für alle anwenden"),Margin=new Thickness(0,0,0,12),
            Visibility=multiple?Visibility.Visible:Visibility.Collapsed};
        all.SetResourceReference(Control.ForegroundProperty,"PcasaTextBrush");
        panel.Children.Add(all);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (title, value) in new[]
        {
            (UiLanguage.T("Ersetzen"), NameConflict.Replace),
            (UiLanguage.T("Beide behalten"), NameConflict.KeepBoth),
            (UiLanguage.T("Überspringen"), NameConflict.Skip),
            (UiLanguage.T("Abbrechen"), NameConflict.Cancel)
        })
        {
            var button = new Button
            {
                Content = title,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(3, 0, 3, 0),
                Style = (Style)FindResource("PcasaStatusButtonStyle")
            };
            button.Click += (_, _) => { choice = value; dialog.Close(); };
            buttons.Children.Add(button);
        }
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();
        return new FileConflictChoice(choice,multiple&&all.IsChecked==true&&choice!=NameConflict.Cancel);
    }

    // A single UI projection of the scheduler owns manual progress. It is
    // not a second job queue. If a new manual action starts before an older
    // action ends, its status takes precedence; ending the older action must
    // never close the newer action's window.
    private readonly Dictionary<string, (string Title, int Total, string? Directory)>
        _visibleManualOperations = new(StringComparer.Ordinal);
    private readonly List<string> _visibleManualOrder = new();
    private DurablePackageJournal? _manualProgressJournal;
    private string? _visibleManualActiveKey;
    private BrowseCacheProgressWindow? _visibleManualWindow;
    private readonly Dictionary<string,Action> _manualCancellation=new(StringComparer.Ordinal);

    // Read-only UI projection across a continuous burst of durable Tag jobs.
    // Entries remain visible in this projection after each package finishes,
    // until ALL tag packages of this burst finish. It is never an execution
    // queue and does not replace scheduler or pending_tag_edits state.
    private readonly Dictionary<string, (int Total, int Processed)>
        _visibleTagSeries = new(StringComparer.Ordinal);

    private static bool IsTagSeriesKey(string key)
        => key.StartsWith("tags:", StringComparison.Ordinal);

    private void SeedVisibleTagSeriesCheckpoint(string key, int confirmed)
    {
        if (!_visibleTagSeries.TryGetValue(key, out var record)) return;
        _visibleTagSeries[key] =
            (record.Total, Math.Clamp(confirmed, 0, record.Total));
        RenderVisibleTagSeries();
    }

    private void UpdateVisibleTagSeries(SchedulerJobSnapshot status)
    {
        if (!_visibleTagSeries.TryGetValue(status.Key, out var previous))
            return;
        var total = Math.Max(previous.Total, status.Total);
        var processed = status.State == SchedulerJobState.Completed
            ? total
            : Math.Clamp(Math.Max(previous.Processed, status.Processed), 0, total);
        _visibleTagSeries[status.Key] = (total, processed);
    }

    private void RenderVisibleTagSeries()
    {
        if (_visibleManualActiveKey is null ||
            !IsTagSeriesKey(_visibleManualActiveKey)) return;
        // Display just one truthful overall count for the tag work burst.
        // Total grows when another manual packet is submitted; completed
        // packets remain in the sum until the whole burst ends.
        var processed = _visibleTagSeries.Values.Sum(x => (long)x.Processed);
        var total = _visibleTagSeries.Values.Sum(x => (long)x.Total);
        _visibleManualWindow?.UpdateTagAggregateProgress(
            (int)Math.Min(int.MaxValue, processed),
            (int)Math.Min(int.MaxValue, total));
    }

    // The status bar observes the SAME presenter as the floating progress
    // window. There is no second progress counter or polling loop.
    private BrowseCacheProgressWindow? _attachedProgressPresenter;

    // A verified transfer completion must be readable even if a watcher
    // starts scanning at the same instant. This is presentation only: no
    // additional job, counter, timer or change to scheduler ordering.
    private string? _recentTransferCompletion;
    private long _transferCompletionUntil;

    private string? RecentTransferCompletion =>
        Environment.TickCount64 < _transferCompletionUntil
            ? _recentTransferCompletion : null;

    private void PublishTransferCompletionStatus(string text)
    {
        _recentTransferCompletion = text;
        _transferCompletionUntil = Environment.TickCount64 + 5000;
        StatusText.Text = text;
    }

    private void PublishPassiveStatus(string text)
    {
        if (RecentTransferCompletion is null)
            StatusText.Text = text;
    }

    private void AttachProgressStatus(BrowseCacheProgressWindow presenter)
    {
        if (ReferenceEquals(_attachedProgressPresenter, presenter)) return;
        if (_attachedProgressPresenter is not null)
            _attachedProgressPresenter.ProgressPresentationChanged -=
                VisibleProgressStatusChanged;
        _attachedProgressPresenter = presenter;
        presenter.ProgressPresentationChanged += VisibleProgressStatusChanged;
    }

    private void VisibleProgressStatusChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || sender is not BrowseCacheProgressWindow
            presenter || !ReferenceEquals(_attachedProgressPresenter, presenter) ||
            (!ReferenceEquals(_browseProgressWindow, presenter) &&
             !ReferenceEquals(_visibleManualWindow, presenter)))
            return;
        // A manual operation can be displayed in a presenter that has already
        // been detached from the background-cache window field. Its progress
        // still owns the status bar; do not discard those notifications.
        var text = presenter.ProgressStatusText;
        bool manual = presenter.IsManualPresentationActive &&
            !presenter.ShowingScanDuringManualWait && _visibleManualActiveKey is not null;
        if(IsVisibleTransfer(_visibleManualActiveKey)&&manual&&
            _visibleManualOperations.TryGetValue(_visibleManualActiveKey!,out var operation)&&
            !string.IsNullOrWhiteSpace(operation.Directory))
            text+=" · "+operation.Directory;
        if (manual)
            StatusText.Text = RecentTransferCompletion is string completed
                ? text + " · " + completed : text;
        else
            PublishPassiveStatus(text);
    }

    private static bool IsVisibleTransfer(string? key)=>key is not null&&
        (key.StartsWith("folder:copy:",StringComparison.Ordinal)||
         key.StartsWith("folder:move:",StringComparison.Ordinal)||
         key.StartsWith("gallery:file-transfer:",StringComparison.Ordinal));

    // The status bar is a second view of the existing scheduler snapshot.
    // It owns neither a counter nor a timer, and is independent of the
    // floating presenter's visibility.
    private void UpdateStatusTransferProgress(string? key,SchedulerJobSnapshot? snapshot)
    {
        if(!IsVisibleTransfer(key)&&!(key?.StartsWith("ai:",StringComparison.Ordinal)==true)&&!(key is not null&&_manualCancellation.ContainsKey(key)))
        {
            StatusTransferProgress.Visibility=Visibility.Collapsed;
            StatusTransferProgress.IsIndeterminate=false;
            return;
        }
        if(snapshot is {State:SchedulerJobState.Canceled or SchedulerJobState.Failed})
        {
            StatusTransferProgress.Visibility=Visibility.Collapsed;
            StatusTransferProgress.IsIndeterminate=false;
            return;
        }
        StatusTransferProgress.Visibility=Visibility.Visible;
        if(snapshot is null||snapshot.Total<=0||
            snapshot.State==SchedulerJobState.Queued)
        {
            StatusTransferProgress.IsIndeterminate=true;
            return;
        }
        StatusTransferProgress.IsIndeterminate=false;
        StatusTransferProgress.Value=Math.Clamp(100d*snapshot.Processed/snapshot.Total,0d,100d);
    }

    // Keep the original three-argument entry point used by existing
    // Tag/GPS workflows and their WPF tests. Only restored folder scans
    // need to supply an immutable root directory.
    private void BeginCancelableManualOperation(string key,string title,int total,Action cancel)
    {
        _manualCancellation[key]=cancel;
        BeginVisibleManualOperation(key,title,total);
    }

    private void BeginVisibleManualOperation(string key, string title, int total)
        => BeginVisibleManualOperationForDirectory(key, title, total, null);

    private void BeginVisibleManualOperationForDirectory(
        string key, string title, int total, string? directory)
    {
        if (_visibleManualOperations.ContainsKey(key)) return;
        // A new explicit action may immediately take over the status bar.
        _transferCompletionUntil = 0;
        if (_visibleManualOperations.Count == 0)
        {
            _visibleManualWindow = AcquireProgressPresenter(_manualProgressOwner);
            _scheduler.ProgressChanged += VisibleManualProgressChanged;
        }
        _visibleManualOperations.Add(key, (title, total, directory));
        if (IsTagSeriesKey(key))
            _visibleTagSeries.TryAdd(key, (Math.Max(0, total), 0));
        _visibleManualOrder.Add(key);
        DisplayManualOperation(PreferredVisibleManualOperation() ?? key);
    }

    // The most recently requested tag job can be queued while an older,
    // non-interruptible original-file write is genuinely executing.
    // Select the actual running scheduler job for the visible filename and
    // phase; retain the existing aggregate series counter across all jobs.
    // A queued P0 packet does not constitute actual I/O. Present a live
    // NAS scan until a manual scheduler worker actually begins execution.
    private bool ScanMayReplaceWaitingManualPresentation()
        => _visibleManualOperations.Count > 0 &&
            !_scheduler.Snapshot().Any(job =>
                _visibleManualOperations.ContainsKey(job.Key) &&
                (job.State == SchedulerJobState.Running ||
                    job.SessionWrite && job.State == SchedulerJobState.YieldRequested));

    private void RestoreWaitingManualPresentationAfterScan()
    {
        if (_visibleManualWindow?.ShowingScanDuringManualWait == true &&
            _visibleManualOrder.Count > 0)
            DisplayManualOperation(PreferredVisibleManualOperation() ??
                _visibleManualOrder[^1]);
    }

    private string? PreferredVisibleManualOperation()
    {
        // Actual work ALWAYS wins. A yielded worker is already giving up the
        // lane and must not be shown as running in another UI projection.
        var running = _scheduler.Snapshot()
            .Where(job => _visibleManualOperations.ContainsKey(job.Key) &&
                (job.State == SchedulerJobState.Running ||
                    job.SessionWrite && job.State == SchedulerJobState.YieldRequested))
            .OrderByDescending(job => job.StartedAt)
            .FirstOrDefault();
        if (running is not null) return running.Key;

        // At startup the recovered P0 jobs are registered with the presenter
        // before the scheduler rebuilds in-memory snapshots. The display
        // MUST use their persisted dispatch rank, not registration order.
        // The taskmanager and presenter now read this SAME scheduler journal.
        // Reuse the read-only journal accessor instead of running schema
        // migrations on the WPF thread for every scheduler state callback.
        var queued = (_manualProgressJournal ??=
                new DurablePackageJournal(_database)).Pending()
            .FirstOrDefault(record => _visibleManualOperations.ContainsKey(record.Key));
        return queued?.Key ?? _visibleManualOrder.LastOrDefault();
    }

    // Regular scan receipts store the number of compared directory names,
    // not the number of imported images. Never substitute them into the UI.
    private static int ConfirmedManualScanCount(string key, int displayed)
        => displayed;

    private void DisplayManualOperation(string key)
    {
        if (!_visibleManualOperations.TryGetValue(key, out var item)) return;
        _visibleManualActiveKey = key;
        var snapshot = _scheduler.Snapshot().LastOrDefault(job => job.Key == key);
        UpdateStatusTransferProgress(key,snapshot);
        if (snapshot is { State: SchedulerJobState.Queued })
        {
            _visibleManualWindow?.EndManualOperation();
            if(IsVisibleTransfer(key))
                StatusText.Text=UiLanguage.T(item.Title)+" · "+UiLanguage.T("wartet")+
                    (string.IsNullOrWhiteSpace(item.Directory)?"":" · "+item.Directory);
            return;
        }
        // BeginManualOperation clears the previous picture. Also reset the
        // matching preview de-duplication key, including when the SAME source
        // is processed by the next Tag package. Otherwise its preview could
        // never reappear after the window is reset.
        _lastManualThumbnailPath = null;
        _visibleManualWindow?.BeginManualOperation(item.Title, item.Total);
        _visibleManualWindow?.SetManualCancellation(_manualCancellation.GetValueOrDefault(key));
        var latest = _scheduler.Snapshot().LastOrDefault(snapshot => snapshot.Key == key);
        if (latest is not null)
        {
            if (IsTagSeriesKey(key)) UpdateVisibleTagSeries(latest);
            _visibleManualWindow?.UpdateManualOperationWithContext(latest,
                item.Title, item.Directory,
                ConfirmedManualScanCount(key, latest.Processed));
            RequestVisibleTagThumbnail(latest);
        }
        RenderVisibleTagSeries();
    }

    private bool _manualThumbnailBusy;
    private string? _lastManualThumbnailPath;
    // Keep the most recent request while an older local image is being
    // decoded. A completed/recovered UI projection can be absent from the
    // scheduler snapshot; losing this request would leave its preview blank.
    private SchedulerJobSnapshot? _pendingManualThumbnailSnapshot;

    private void RequestVisibleTagThumbnail(SchedulerJobSnapshot status)
    {
        // The same local-cache preview serves Tag writes AND recovered
        // manual scans. Never decode a NAS original in the presenter.
        if (status.State != SchedulerJobState.Running ||
            !(status.Key.StartsWith("tags:", StringComparison.Ordinal) ||
              status.Key.StartsWith("catalog:complete-scan:", StringComparison.Ordinal) ||
              status.Key.StartsWith("catalog:scan-all:", StringComparison.Ordinal)) ||
            status.CurrentPath is not { Length: > 0 } source)
            return;

        if (_manualThumbnailBusy)
        {
            // Never drop a newer image while an older preview owns the single
            // local reader. The last request wins and is replayed on release.
            _pendingManualThumbnailSnapshot = status;
            return;
        }
        if (string.Equals(_lastManualThumbnailPath, source,
                StringComparison.OrdinalIgnoreCase))
            return;

        // A bounded local thumbnail lookup; never decode the NAS original
        // and never start a second progress/scheduler subsystem.
        _manualThumbnailBusy = true;
        _lastManualThumbnailPath = source;
        _ = LoadVisibleTagThumbnailAsync(status.Key, source);
    }

    private async Task LoadVisibleTagThumbnailAsync(string jobKey, string source)
    {
        try
        {
            var bitmap = await _scheduler.RunAsync(
                "ui:tag-progress-preview:" + Guid.NewGuid().ToString("N"),
                SchedulerPriority.Interactive, token =>
                {
                    using var connection = _database.OpenConnection();
                    using var lookup = connection.CreateCommand();
                    lookup.CommandText =
                        "SELECT id, thumbnail_path FROM images " +
                        "WHERE local_path=$path COLLATE NOCASE LIMIT 1;";
                    lookup.Parameters.AddWithValue("$path", source);
                    long imageId;
                    string? localThumbnailPath;
                    using (var result = lookup.ExecuteReader())
                    {
                        if (!result.Read())
                            return (System.Windows.Media.Imaging.BitmapSource?)null;
                        imageId = result.GetInt64(0);
                        localThumbnailPath = result.IsDBNull(1) ? null : result.GetString(1);
                    }

                    // First prefer the same packed thumbnail as the gallery.
                    // An incomplete browse-cache rebuild must not leave Tag
                    // progress blank when the legacy LOCAL cache already exists.
                    var repository = new BrowseCacheRepository(_database);
                    var tiers = _browseProfileRepository.Get().Tiers;
                    using (var packedReader = new PackedThumbnailReader(repository))
                    {
                        foreach (var tier in tiers)
                        {
                            token.ThrowIfCancellationRequested();
                            var entry = repository.GetPresentationEntries(tier, new[] { imageId }, token).FirstOrDefault();
                            if (entry is null) continue;
                            try
                            {
                                var picture = packedReader.Load(entry, token);
                                if (picture is not null) return picture;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                // A stale or damaged pack is a preview fault,
                                // never a reason to interrupt durable Tag writes.
                                PCasaDiagnostics.Write("Tags.ProgressPreview.Packed", ex);
                            }
                        }
                    }

                    // Only PCasa's verified local thumbnail directory is a
                    // valid fallback. Never open an original on SMB/NAS/VPN.
                    if (string.IsNullOrWhiteSpace(localThumbnailPath))
                        return null;
                    var localRoot = Path.GetFullPath(Path.Combine(
                        PcasaDataPaths.SharedDataRoot, "thumbnails")) +
                        Path.DirectorySeparatorChar;
                    var thumbnailPath = Path.GetFullPath(
                        ThumbnailCache.ResolveExistingLocalPath(localThumbnailPath)
                        ?? localThumbnailPath);
                    if (!thumbnailPath.StartsWith(localRoot,
                            StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(thumbnailPath))
                        return null;
                    return new ThumbnailImageLoader().Load(thumbnailPath, 92, token);
                }, workKind: SchedulerWorkKind.ThumbnailRead,
                parentKey: jobKey);
            if (!Dispatcher.HasShutdownStarted &&
                _visibleManualActiveKey == jobKey)
                _visibleManualWindow?.ShowManualThumbnail(source, bitmap);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // A preview is nonessential. It must never fail or hold up the
            // original's durable metadata write.
            PCasaDiagnostics.Write("Tags.ProgressPreview", ex);
        }
        finally
        {
            _manualThumbnailBusy = false;
            // A preview from an older visible job must never swallow a new
            // request. Replay the last actual UI event FIRST: synthetic
            // progress projections and retired jobs need not be present in
            // the scheduler snapshot anymore.
            var pending = _pendingManualThumbnailSnapshot;
            _pendingManualThumbnailSnapshot = null;
            if (!Dispatcher.HasShutdownStarted &&
                _visibleManualActiveKey is string activeKey)
            {
                if (pending is not null &&
                    string.Equals(pending.Key, activeKey, StringComparison.Ordinal))
                    RequestVisibleTagThumbnail(pending);
                else
                {
                    var current = _scheduler.Snapshot().LastOrDefault(
                        snapshot => snapshot.Key == activeKey);
                    if (current?.CurrentPath is { Length: > 0 } currentPath &&
                        (!string.Equals(activeKey, jobKey, StringComparison.Ordinal) ||
                         !string.Equals(currentPath, source,
                             StringComparison.OrdinalIgnoreCase)))
                        RequestVisibleTagThumbnail(current);
                }
            }
        }
    }

    private void VisibleManualProgressChanged(SchedulerJobSnapshot status)
    {
        if (Dispatcher.HasShutdownStarted) return;
        // ProgressChanged is raised by the scheduler worker. Presentation
        // ownership belongs exclusively to the WPF dispatcher; never read
        // the UI-owned job dictionary on a background thread.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_shutdownStarted||Dispatcher.HasShutdownStarted||!_visibleManualOperations.ContainsKey(status.Key)) return;
            // Status notifications originate on worker threads. A queued
            // BeginInvoke callback may arrive after a newer Running/Queued
            // transition. Render the CURRENT scheduler snapshot, exactly as
            // the taskmanager does, never the captured stale event.
            var latest = _scheduler.Snapshot()
                .LastOrDefault(job => job.Key == status.Key);
            var current = latest is null ? status :
                latest.Id == status.Id ? latest : null;
            if (current is null) return; // retired worker identity
            if (IsTagSeriesKey(current.Key))
                UpdateVisibleTagSeries(current);
            var preferred = PreferredVisibleManualOperation();
            if (preferred is not null &&
                !string.Equals(preferred, _visibleManualActiveKey,
                    StringComparison.Ordinal))
                DisplayManualOperation(preferred);
            if ((current.State == SchedulerJobState.Running ||
                 current.SessionWrite && current.State == SchedulerJobState.YieldRequested) &&
                (_visibleManualWindow?.ShowingScanDuringManualWait == true ||
                 _visibleManualWindow?.IsManualPresentationActive != true) && current.Key == preferred)
                DisplayManualOperation(current.Key);
            if(current.Key==_visibleManualActiveKey)
                UpdateStatusTransferProgress(current.Key,current);
            if (current.State == SchedulerJobState.Queued && current.Key == _visibleManualActiveKey &&
                !_scheduler.Snapshot().Any(job => _visibleManualOperations.ContainsKey(job.Key) &&
                    (job.State == SchedulerJobState.Running ||
                    job.SessionWrite && job.State == SchedulerJobState.YieldRequested)))
            {
                _visibleManualWindow?.EndManualOperation();
                if(IsVisibleTransfer(current.Key)&&_visibleManualOperations.TryGetValue(current.Key,out var waiting))
                    StatusText.Text=UiLanguage.T(waiting.Title)+" · "+UiLanguage.T("wartet")+
                        (string.IsNullOrWhiteSpace(waiting.Directory)?"":" · "+waiting.Directory);
                return;
            }
            if (current.Key == _visibleManualActiveKey &&
                _visibleManualWindow?.ShowingScanDuringManualWait != true)
            {
                var item = _visibleManualOperations[current.Key];
                _visibleManualWindow?.UpdateManualOperationWithContext(current,
                    item.Title, item.Directory,
                    ConfirmedManualScanCount(current.Key, current.Processed));
                RequestVisibleTagThumbnail(current);
            }
            // A *different* older Tag package may have progressed in its
            // scheduler lane. Its completed images count toward the SAME
            // overall total even while the newest package is displayed.
            RenderVisibleTagSeries();
        }));
    }

    private void EndVisibleManualOperation(string key)
    {
        _manualCancellation.Remove(key);
        if (!_visibleManualOperations.Remove(key)) return;
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)
        {
            // Retire bookkeeping without acquiring or updating a presenter
            // owned by a window which is closing (or already closed).
            _visibleManualOrder.Remove(key);
            _visibleTagSeries.Remove(key);
            if(_visibleManualOperations.Count==0)
            {
                _scheduler.ProgressChanged-=VisibleManualProgressChanged;
                _visibleManualActiveKey=null;
                _visibleManualWindow=null;
            }
            return;
        }
        if (IsTagSeriesKey(key) &&
            _visibleTagSeries.TryGetValue(key, out var last))
        {
            var final = _scheduler.Snapshot().LastOrDefault(x => x.Key == key);
            if (final is not null) UpdateVisibleTagSeries(final);
            // Do not count failed originals as successful. The scheduler's
            // last confirmed cursor/progress remains authoritative.
        }
        _visibleManualOrder.Remove(key);
        if (!_visibleManualOperations.Keys.Any(IsTagSeriesKey))
            _visibleTagSeries.Clear();
        if (_visibleManualOrder.Count != 0)
        {
            if (_visibleManualActiveKey == key)
                DisplayManualOperation(PreferredVisibleManualOperation() ??
                    _visibleManualOrder[^1]);
            else
                RenderVisibleTagSeries();
            return;
        }

        _scheduler.ProgressChanged -= VisibleManualProgressChanged;
        _visibleManualActiveKey = null;
        UpdateStatusTransferProgress(null,null);
        var window = _visibleManualWindow;
        _visibleManualWindow = null;
        window?.EndManualOperation();
        ReleaseProgressPresenter(_manualProgressOwner);
    }

    // Stable shared three-argument gallery transfer entry point.
    // Existing gestures, tests and callers must not pick up external-editor
    // options or change their established behavior.
    private Task TransferGalleryFilesAsync(IEnumerable<string> input,
        string targetDirectory, bool move)
        => TransferGalleryFilesCoreAsync(input, targetDirectory, move,
            neverReplace: false, throwOnFailure: false);

    // Dedicated external-edit import options, still using the ONE durable
    // gallery transfer path and its existing scheduler identity.
    private Task TransferGalleryFilesFromAsync(IEnumerable<string> input,
        string targetDirectory, bool move, string origin)
        => TransferGalleryFilesCoreWithOriginAsync(input,targetDirectory,move,false,false,origin);

    // Keep the existing five-argument entry point for explicit import
    // callers and tests. The shared core always checks the live policy.
    private Task TransferGalleryFilesCoreAsync(IEnumerable<string> input,
        string targetDirectory, bool move, bool neverReplace,
        bool throwOnFailure)
        => TransferGalleryFilesCoreWithOriginAsync(input,targetDirectory,move,neverReplace,
            throwOnFailure,"DirectGalleryTransfer");

    private async Task TransferGalleryFilesCoreWithOriginAsync(IEnumerable<string> input,
        string targetDirectory, bool move, bool neverReplace,
        bool throwOnFailure,string trigger)
    {
        // All live gallery transfers, including stale menu callbacks and
        // direct callers, pass this check before creating a durable job.
        if(RejectFaceFileOperation(move ? "Move" : "Copy",$"Trigger={trigger}; Destination={targetDirectory}"))return;
        // Final fence for any delayed drop callback. Explicit Duplicate
        // still deliberately permits the source folder.
        if(trigger=="ExplorerTreeDrop"||trigger.StartsWith("GalleryDrop;",StringComparison.Ordinal)||
           trigger.StartsWith("FolderDrop;",StringComparison.Ordinal)||
           trigger.StartsWith("RightDropMenu",StringComparison.Ordinal))
        {
            var eligible=FilesOutsideDropDestination(input.ToArray(),targetDirectory);
            if(eligible.Length==0)
            {
                PCasaDiagnostics.WriteMessage("FileOperation.Blocked",
                    $"Trigger={trigger}; Reason=SameSourceFolder; Destination={targetDirectory}");
                return;
            }
            input=eligible;
        }
        var origin=new System.Diagnostics.StackTrace(1,false).ToString();
        string[] requested;
        string target;
        try
        {
            requested = input.Where(path=>trigger=="ExplorerTreeDrop"||FolderScanner.IsSupportedImagePath(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (requested.Length == 0)
            {
                StatusText.Text = UiLanguage.T("Keine unterstützten Bilddateien für die Ablage");
                return;
            }
            target = Path.GetFullPath(targetDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or
            NotSupportedException or PathTooLongException)
        {
            ShowFileActionError(ex);
            return;
        }

        var key = "gallery:file-transfer:" + Guid.NewGuid().ToString("N");
        PCasaDiagnostics.WriteMessage("FileOperation.Admitted",
            $"Key={key}; Trigger={trigger}; Action={(move?"Move":"Copy")}; Destination={target}; Count={requested.Length}; " +
            $"{FaceFileOperationContext()}; Sources(first 16)={string.Join(" | ",requested.Take(16))}; Caller={origin}");
        var payload = System.Text.Json.JsonSerializer.Serialize(
            new DurableGalleryTransferRecipe(requested, target, move, neverReplace));
        // New jobs use the verified central transfer path. A persisted old
        // NativeShell recipe remains recoverable through its legacy branch.
        _outstandingGalleryMutations++;
        _outstandingFileTransfers++;
        _backgroundDebounceTimer?.Stop();
        bool transferCompleted=false;
        string? transferCompletionText=null;
        try
        {
            BeginVisibleManualOperationForDirectory(key,
                requested.All(FolderScanner.IsSupportedImagePath)
                    ? (move ? "Bilder verschieben" : "Bilder kopieren")
                    : (move ? "Dateien verschieben" : "Dateien kopieren"), requested.Length,target);
            var package = BuildDurableGalleryTransferPackage(
                key, payload, recovered: false);
            var completion=await _scheduler.AdmitDurablePackageAsync(
                    package, "gallery-transfer-v1", payload,
                    SchedulerPriority.ManualAction);
            await completion;
            PCasaDiagnostics.WriteMessage("Gallery.TransferCompletion",$"Key={key}; Phase=SchedulerReturned");
            transferCompleted=await ConfirmGalleryTransferCompletionAsync(key);
            if(transferCompleted)
            {
                var completedPayload=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key));
                if(completedPayload is not null&&System.Text.Json.JsonSerializer.Deserialize<DurableGalleryTransferRecipe>(completedPayload) is { } completed)
                    transferCompletionText=GalleryTransferCompletionText(completed);
            }
            if(!transferCompleted&&throwOnFailure)
                throw new DurablePackageRetryException("File transfer is not durably completed: "+target);
        }
        catch (OperationCanceledException)
        {
            if (!Dispatcher.HasShutdownStarted)
                await RefreshBrowseGalleryAsync(forceIndexReload: true);
            StatusText.Text = UiLanguage.T("Dateiübertragung abgebrochen");
            // External editing must report an unsuccessful import as such.
            if (throwOnFailure) throw;
        }
        catch (Exception ex)
        {
            // Record the original error before attempting a UI refresh or
            // opening a modal dialog; neither may conceal the failing phase.
            PCasaDiagnostics.Write("Gallery.TransferFailed:"+key,ex);
            if (!Dispatcher.HasShutdownStarted)
                await RefreshBrowseGalleryAsync(forceIndexReload: true);
            if (throwOnFailure) throw;
            ShowFileActionError(ex);
        }
        finally
        {
            try
            {
                EndVisibleManualOperation(key);
                if(transferCompleted&&!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                    PublishTransferCompletionStatus(transferCompletionText??UiLanguage.T("Dateiübertragung abgeschlossen: ")+target);
            }
            finally
            {
                _outstandingGalleryMutations--;
                _outstandingFileTransfers--;
                if (!_manualFileTransferActive)
                {
                    PublishDeferredScanGallery();
                    QueuePendingInitialScans();
                    if (_backgroundPending.Count > 0 &&
                        _backgroundScanSettings?.Enabled == true)
                        _backgroundDebounceTimer?.Start();
                }
            }
        }
    }

    private sealed record DuplicateDeleteRevision(long Id, string Path, long Size, long Modified);
    private sealed record DuplicateDeleteGuard(DuplicateDeleteRevision Target, DuplicateDeleteRevision? Survivor, bool DeleteAll=false);
    private sealed record DurableDeleteItem(long Id, string Path, DuplicateDeleteGuard? Guard = null);

    private bool DuplicateRevisionStillPresent(DuplicateDeleteRevision revision)
    {
        if (CatalogImageIdAtPath(revision.Path) != revision.Id) return false;
        var file = new FileInfo(revision.Path);
        return file.Exists && file.Length == revision.Size &&
            file.LastWriteTimeUtc.Ticks == revision.Modified;
    }

    private static DuplicateDeleteRevision DeleteRevision(BrowseThumbnailIndexEntry e)
        => new(e.ImageId, e.DuplicateDetail!, e.FileSize, e.ModifiedUtcTicks);

    private SchedulerTaskPackage BuildDurableDeletePackage(string key, string payload)
        => BuildDurableDeletePackage(key, payload, null, null);

    private SchedulerTaskPackage BuildDurableDeletePackage(string key, string payload,
        List<long>? succeeded, List<string>? errors)
    {
        var selected = System.Text.Json.JsonSerializer.Deserialize<DurableDeleteItem[]>(payload)
            ?? throw new InvalidDataException("Ungültiger Löschauftrag.");
        var package = new SchedulerTaskPackage(key);
        for (var i = 0; i < selected.Length; i++)
        {
            var (id, path, guard) = selected[i];
            var ordinal = i + 1;
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                RequireEarlierImageFileOperations(key,path);
                try
                {
                    using var ownDelete=OriginalFileMutationReceipts.Begin(path);
                    using (SourceFileLocks.Enter(path, token))
                    {
                        token.ThrowIfCancellationRequested();
                        var currentId = CatalogImageIdAtPath(path);
                        var presence = SourceFilePresence.Probe(path);
                        if (currentId == id && presence == FilePresence.Present)
                        {
                            // A duplicate result is evidence about specific file
                            // revisions, not a permanent authorization to erase a path.
                            // Validate both the candidate and a kept version at
                            // execution (including after a durable restart).
                            if (guard is not null &&
                                (guard.Target.Id != id ||
                                 !string.Equals(guard.Target.Path, path, StringComparison.OrdinalIgnoreCase) ||
                                 !DuplicateRevisionStillPresent(guard.Target) ||
                                 (guard.DeleteAll ? guard.Survivor is not null :
                                  guard.Survivor is null || guard.Survivor.Id == id ||
                                  !DuplicateRevisionStillPresent(guard.Survivor))))
                                throw new InvalidOperationException(
                                    "Duplikat oder beizubehaltende Version wurde verändert oder ist nicht erreichbar.");
                            if (PathClassifier.Classify(path).IsNetwork)
                                File.Delete(path);
                            else
                                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs,
                                    RecycleOption.SendToRecycleBin);
                            // The operation may be interrupted between the
                            // physical deletion and SQLite reconciliation.
                            if (!new CatalogRemovalService(_database).DetachImage(id, path))
                                throw new InvalidOperationException(
                                    "Datei entfernt, Katalogeintrag nicht bestätigt.");
                        }
                        else if (currentId == id &&
                                 presence == FilePresence.ConfirmedMissing)
                        {
                            // Crash after the physical delete, before the
                            // catalogue commit. Resume only when missing is
                            // authoritative, never for an unreachable NAS.
                            if (!new CatalogRemovalService(_database).DetachImage(id, path))
                                throw new InvalidOperationException(
                                    "Bereits gelöschte Datei nicht aus dem Katalog entfernt.");
                        }
                        else if (currentId is null &&
                                 presence == FilePresence.ConfirmedMissing)
                        {
                            // Already fully committed before the crash.
                        }
                        else throw new InvalidOperationException(
                            "Unklarer oder inzwischen veränderter Dateizustand: " + path);
                    }
                    ownDelete.ConfirmMissing();
                    succeeded?.Add(id);
                }
                catch (Exception ex) when (SourceAvailabilityGate.IsTemporaryFileLock(ex))
                {
                    // A blocked file must retain this exact step cursor;
                    // do not swallow the exception and mark deletion done.
                    throw;
                }
                catch (Exception ex) when (ex is IOException or
                    UnauthorizedAccessException or InvalidOperationException)
                {
                    errors?.Add(Path.GetFileName(path) + ": " + ex.Message);
                    PCasaDiagnostics.Write("Gallery.Delete", ex);
                }
                _scheduler.ReportProgress(key, UiLanguage.T("Bilder löschen"),
                    ordinal, selected.Length, path);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    // Checking the recycle-bin policy must never enter the scheduler or
    // resolve a mapped drive through WNetGetUniversalName over a stalled VPN.
    // GetDriveType reads the locally configured Windows volume type. When it
    // is unknown, conservatively warn that deletion may be permanent.
    internal static bool MayDeletePermanently(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrWhiteSpace(root) ||
                new DriveInfo(root).DriveType is DriveType.Network or
                    DriveType.Unknown or DriveType.NoRootDirectory;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or
            UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }
    }

    private object? _galleryDeleteRequest;

    private Task DeleteSelectedImagesAsync(string trigger,long[]? imageIds = null,
        DuplicateKeepSelection.Deletion[]? duplicatePlan = null)
        => DeleteSelectionAsync(trigger,imageIds??_selectedImageIds.ToArray(),duplicatePlan,CurrentVirtualDeleteScope());

    private async Task DeleteSelectionAsync(string trigger,long[] imageIds,
        DuplicateKeepSelection.Deletion[]? duplicatePlan,VirtualDeleteScope? scope)
    {
        if(_galleryDeleteRequest is not null)return;
        var request=new object();
        _galleryDeleteRequest=request;
        try
        {
            if(scope is not null&&!ReviewGalleryReadOnly)
            {
                await RemoveVirtualImagesAsync(scope,imageIds);
                return;
            }
            // A captured physical command must never fall through to file
            // deletion if the current visual scope is now virtual.
            if(!ReviewGalleryReadOnly&&CurrentVirtualDeleteScope() is not null)return;
            await DeleteSelectedImagesCoreAsync(request,trigger,imageIds,duplicatePlan);
        }
        finally{if(ReferenceEquals(_galleryDeleteRequest,request))_galleryDeleteRequest=null;}
    }

    private async Task DeleteSelectedImagesCoreAsync(object request,string trigger,long[]? imageIds,
        DuplicateKeepSelection.Deletion[]? duplicatePlan)
    {
        // Viewer Delete always operates on the displayed photo, not on
        // a potentially stale multi-selection in the hidden gallery.
        if (duplicatePlan is null && IsDuplicateAttribute(CurrentAttributeFilter))
        {
            StatusText.Text = UiLanguage.T("Zum Löschen von Duplikaten zuerst die zu behaltenden Versionen markieren.");
            return;
        }
        var duplicateFilterVersion = _attributeFilterChangeVersion;
        var ids = imageIds ?? _selectedImageIds.ToArray();
        if(ReviewGalleryReadOnly)
        {
            await RemoveReviewPhotosAsync(ids);return;
        }
        if (RejectFaceFileOperation("Delete")) return;
        if (ids.Length == 0) return;
        var viewerDeleting = imageIds is not null && _viewerOpen &&
            _viewerSequence is { } viewerSeq && _viewerCurrentIndex >= 0 &&
            _viewerCurrentIndex < viewerSeq.Count &&
            ids.Contains(viewerSeq.At(_viewerCurrentIndex).ImageId);
        long? nextViewerId = null;
        if (viewerDeleting && _viewerSequence is { } oldSequence)
        {
            for (var offset = 1; offset < oldSequence.Count; offset++)
            {
                var candidate = oldSequence.At(
                    oldSequence.Move(_viewerCurrentIndex, offset)).ImageId;
                if (ids.Contains(candidate)) continue;
                nextViewerId = candidate;
                break;
            }
        }
        (long Id, string Path)[] selected;
        bool anyNetwork;
        try
        {
            // Gallery selection/paths are a published in-memory snapshot in
            // the common case. A missing tier uses a P0 catalog lookup:
            // confirmation for a MANUAL delete cannot queue behind scanning.
            selected = duplicatePlan is null
                ? await SelectedGalleryImagePathsAsync(ids, SchedulerPriority.ManualAction)
                : duplicatePlan.Select(item => (Id: item.Target.ImageId, Path: item.Target.DuplicateDetail!)).ToArray();
            if (selected.Length == 0) return;
            // No scheduler work and no network provider lookup before the
            // user's confirmation. Actual existence, identity and deletion
            // remain inside the durable P0 delete package after confirmation.
            anyNetwork = selected.Any(item => MayDeletePermanently(item.Path));
        }
        catch (Exception ex) { ShowFileActionError(ex); return; }

        var prompt = anyNetwork
            ? UiLanguage.Format("{0:N0} Bilddatei(en) löschen?", selected.Length) +
              "\n\n" + UiLanguage.T(
                  "Mindestens eine liegt auf einem Netzlaufwerk und wird dort ENDGÜLTIG gelöscht.")
            : UiLanguage.Format(
                "{0:N0} Bilddatei(en) in den Windows-Papierkorb verschieben?",
                selected.Length);
        if (duplicatePlan is not null)
            prompt += "\n\n" + UiLanguage.Format("{0:N0} Duplikatgruppen · {1} Dateigröße. Markierte Versionen bleiben erhalten.",
                duplicatePlan.Select(x => x.Target.DuplicateGroupId).Distinct().Count(),
                GalleryInformationSize(duplicatePlan.Sum(x => x.Target.FileSize)));
        if (duplicatePlan is not null && _appearance.DuplicateNames && _appearance.DuplicateScope!="Folder")
            prompt += "\n\n" + UiLanguage.T("Gleiche Dateinamen können unterschiedliche Bilder enthalten.");
        if (duplicatePlan?.Any(x=>x.Survivor is null)==true)
            prompt += "\n\n" + UiLanguage.Format("{0:N0} Gruppen werden vollständig gelöscht.",duplicatePlan.Where(x=>x.Survivor is null).Select(x=>x.Target.DuplicateGroupId).Distinct().Count());
        var key = $"gallery:delete:{Guid.NewGuid():N}";
        const string type="gallery-delete-v1";
        var payload = System.Text.Json.JsonSerializer.Serialize(
            duplicatePlan is null
                ? selected.Select(image => new DurableDeleteItem(image.Id, image.Path)).ToArray()
                : duplicatePlan.Select(item => new DurableDeleteItem(item.Target.ImageId,
                    item.Target.DuplicateDetail!,
                    new DuplicateDeleteGuard(DeleteRevision(item.Target), item.Survivor is null?null:DeleteRevision(item.Survivor), item.Survivor is null))).ToArray());
        var approval=PcasaDialog.RequestDeletion(this,key,type,payload,
            prompt,UiLanguage.T("Bilder löschen"),trigger);
        if(approval is null||RejectFaceFileOperation("DeleteAfterConfirmation"))return;
        _outstandingGalleryMutations++;
        var succeeded = new List<long>();
        var errors = new List<string>();
        try
        {
            BeginVisibleManualOperation(key, UiLanguage.T("Bilder löschen"), selected.Length);
            var package = BuildDurableDeletePackage(key, payload, succeeded, errors);
            var completion=await _scheduler.AdmitConfirmedDeletionAsync(package,type,payload,approval);
            // Only the confirmation/admission is exclusive, not execution.
            if(ReferenceEquals(_galleryDeleteRequest,request))_galleryDeleteRequest=null;
            await completion;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            _selectedImageIds.ExceptWith(succeeded);
            if (_selectedImageIds.Count == 0) _gallerySelection.Reset();
            await RefreshCommittedGalleryImagesAsync(succeeded);
            // Only a published, empty result of the same search can close it.
            // Selection presets alone, cancellation and another filter's result
            // must never be treated as a completed duplicate cleanup.
            if (ShouldExitResolvedDuplicateFilter(duplicatePlan is not null,succeeded.Count,errors.Count,
                duplicateFilterVersion == _attributeFilterChangeVersion,
                IsDuplicateAttribute(CurrentAttributeFilter),_duplicateResultPublished,_displayedBrowseIndex.Count))
                await ChangeGalleryAttributeFilterAsync("None", false);
            ApplyGallerySelection();
            if (viewerDeleting && succeeded.Any(id => ids.Contains(id)) && _viewerOpen)
            {
                // Recreate the sequence from the just-published gallery,
                // preserving the same scope and order. Never show a deleted
                // viewer entry or navigate to a stale index.
                var next = nextViewerId is long id &&
                    _displayedBrowseIndex.Any(item => item.ImageId == id)
                    ? PhotoSequence.Create(_displayedBrowseIndex,
                        BrowseSurface.HiddenFolderIds, id,
                        _viewerSettings.SequenceScope)
                    : null;
                var newIndex = nextViewerId is long survivor && next is not null
                    ? next.IndexOfImage(survivor) : -1;
                if (next is not null && newIndex >= 0)
                {
                    _viewerSequence = next;
                    _viewerCurrentIndex = newIndex;
                    SelectViewerImage(next.At(newIndex).ImageId);
                    ShowViewerImage();
                }
                else ClosePhotoViewer();
            }
            StatusText.Text = $"{succeeded.Count:N0} Datei(en) gelöscht" +
                (errors.Count == 0 ? "" : $" · {errors.Count:N0} Fehler");
            if (errors.Count > 0)
                PcasaDialog.Show(this, string.Join("\n", errors.Take(15)),
                    UiLanguage.T("Einige Dateien konnten nicht gelöscht werden"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"{succeeded.Count:N0} Datei(en) gelöscht · weitere Löschung abgebrochen";
        }
        catch (Exception ex) { ShowFileActionError(ex); }
        finally
        {
            EndVisibleManualOperation(key);
            _outstandingGalleryMutations--;
        }
    }

}


