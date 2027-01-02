using System.Diagnostics;
using System.IO;
using System.Text.Json;
using PCasa.App.Data;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{

    // Input handlers use the already published folder-tree snapshot.
    // Only the scheduler may perform authoritative SQLite revalidation.
    private MonitoredFolder? DisplayedMonitoredRoot(string path)
        => FolderExclusionRules.FindOwner(
            path, _dropTargetProjection.Select(entry => entry.Folder));

    private IReadOnlyList<string> DisplayedExcludedPaths(long folderId)
        => _dropTargetProjection.FirstOrDefault(entry =>
            entry.Folder.Id == folderId).ExcludedPaths ?? Array.Empty<string>();

    private IReadOnlyList<string> DisplayedIncludedPaths(long folderId)
        => _dropTargetProjection.FirstOrDefault(entry =>
            entry.Folder.Id == folderId).IncludedPaths ?? Array.Empty<string>();

    private FolderTreeTag? ContextFolder()
        => FoldersTree.SelectedItem is TreeViewItem { Tag: FolderTreeTag tag }
            ? tag : null;

    private async void FolderContext_CreateDirectory_Click(object sender, RoutedEventArgs e)
    {
        if(_shutdownStarted||Dispatcher.HasShutdownStarted||RejectFaceFileOperation("CreateFolder"))return;
        var selected = FoldersTree.SelectedItem as TreeViewItem;
        if (selected?.Tag is not FolderTreeTag tag) return;
        if (FolderTreeCopyService.IsStagingPath(tag.FullPath)) return;

        var dialog = new Window
        {
            Title = UiLanguage.T("Neuen Unterordner anlegen"), Owner = this,
            Width = 355, Height = 142, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "PcasaPanelBrush");
        var panel = new StackPanel { Margin = new Thickness(14) };
        var nameField = new TextBox { Text = "", Margin = new Thickness(0, 0, 0, 10) };
        var accept = new Button { Content = UiLanguage.T("Anlegen"), Width = 85,
            Style = (Style)FindResource("PcasaStatusButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        panel.Children.Add(nameField);
        panel.Children.Add(accept);
        dialog.Content = panel;
        accept.Click += (_, _) => dialog.DialogResult = true;
        nameField.Loaded += (_, _) => { nameField.SelectAll(); nameField.Focus(); };
        if (dialog.ShowDialog() != true||_shutdownStarted||Dispatcher.HasShutdownStarted) return;
        var name = nameField.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(' ') || name.EndsWith('.'))
        {
            PcasaDialog.Show(this, UiLanguage.T("Ungültiger Ordnername."), "PCasa",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var destination = Path.Combine(tag.FullPath, name);
        if(RejectFaceFileOperation("CreateFolderAfterDialog",destination))return;
        var key = $"folder:create:{Guid.NewGuid():N}";
        // Publish the user's request immediately, before SMB/SQLite work.
        // The scheduler remains the sole authority for physical creation.
        var parentOwner=DisplayedMonitoredRoot(tag.FullPath);
        var monitored=parentOwner is not null&&!FolderExclusionRules.IsExcluded(destination,
            DisplayedExcludedPaths(parentOwner.Id),DisplayedIncludedPaths(parentOwner.Id));
        var pendingAdded = monitored && _createdEmptyFolderPaths.Add(destination);
        if (FindFolderTreeItemByPath(FoldersTree, destination) is null)
        {
            var item = new TreeViewItem
            {
                Header = name, Tag = CreateFolderTreeTag(destination, null),
                AllowDrop = true
            };
            ToolTipService.SetIsEnabled(item, false);
            MaterializeFolderChildren(selected);
            InsertPhysicalFolderRow(selected,item);
            selected.IsExpanded = true;
        }
        StatusText.Text = UiLanguage.T("Ordner anlegen … ") + name;
        BeginVisibleManualOperation(key, UiLanguage.T("Ordner anlegen"), 1);
        await CompleteGallerySubfolderAsync(CreateGallerySubfolderAsync(destination,key),
            destination,key,monitored,pendingAdded);
    }

    private async Task CompleteGallerySubfolderAsync(Task completion,string destination,string key,bool monitored,bool pendingAdded)
    {
        bool completed=false;
        try
        {
            await completion;
            // Durable recipe ownership remains with the scheduler. The UI
            // continuation must not read or publish against a retired window.
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if(await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is null)return;
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if(!monitored)PublishPhysicalCopyRoot(destination);
            // Do not pull the user back if they navigated elsewhere while
            // the scheduler was creating the directory.
            if(FoldersTree.SelectedItem is TreeViewItem {Tag:FolderTreeTag parent}&&
                string.Equals(parent.FullPath,Path.GetDirectoryName(destination),StringComparison.OrdinalIgnoreCase)&&
                FindFolderTreeItemByPath(FoldersTree,destination) is { } created)
            {
                created.IsSelected=true;
                created.BringIntoView();
            }
            completed=true;
        }
        catch (OperationCanceledException) when (_shutdownStarted||Dispatcher.HasShutdownStarted)
        {
            // Shutdown parks accepted durable work for restart; no rollback.
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("FolderContext.Create", ex);
            // A late worker failure is diagnostic information, not a reason
            // to reopen an old window or undo its optimistic tree projection.
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if (pendingAdded || !monitored)
            {
                _createdEmptyFolderPaths.Remove(destination);
                RemoveVisualFolderNode(FoldersTree,destination);
                // Rebuild only the cached tree projection: no SQLite/NAS
                // reads on the dispatcher; rollback the optimistic node.
                RefreshFolderTree(preserveGalleryAnchor: true);
            }
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Ordner anlegen"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndVisibleManualOperation(key);
            if(completed&&!_shutdownStarted&&!Dispatcher.HasShutdownStarted&&_visibleManualOperations.Count==0)
                StatusText.Text = UiLanguage.T("Unterordner angelegt: ") + destination;
        }
    }

    private SchedulerTaskPackage BuildCreateGalleryFolderPackage(string key, string payload)
        => BuildCreateGalleryFolderPackage(key, payload, recovery: true);

    private SchedulerTaskPackage BuildCreateGalleryFolderPackage(
        string key, string payload, bool recovery)
    {
        var destination = System.Text.Json.JsonSerializer.Deserialize<string>(payload)
            ?? throw new InvalidDataException("Ungültiger Ordnerauftrag.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key, "Ordner auf Datenträger anlegen", 0, 1,
                destination);
            var owner = ResolveFolderTargetOwner(destination,null,allowLegacyRepair:true,token:token,allowUnmonitored:true);
            FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
                throw new IOException("Eine Datei mit diesem Namen existiert.");
            if (Directory.Exists(destination))
            {
                if (!recovery)
                    throw new IOException("Der Ordner existiert bereits.");
                // A crash may occur after creation but before SQLite commit.
                // Adopt only the same explicitly requested directory.
            }
            using var ownDirectory=OriginalFileMutationReceipts.Begin(destination);
            if(!Directory.Exists(destination))Directory.CreateDirectory(destination);
            try
            {
                if(owner is not null)_folderRepository.RegisterCreatedDirectory(owner.Id, destination);
            }
            catch
            {
                // A registration failure is recoverable from the journal.
                // Never remove an existing directory on replay.
                if (!recovery && Directory.Exists(destination) &&
                    !Directory.EnumerateFileSystemEntries(destination).Any())
                    Directory.Delete(destination);
                throw;
            }
            var createdDirectory=new DirectoryInfo(destination);
            ownDirectory.ConfirmDirectory(createdDirectory.CreationTimeUtc.Ticks,createdDirectory.LastWriteTimeUtc.Ticks);
            _scheduler.ReportProgress(key, "Ordner angelegt", 1, 1, destination);
            return Task.CompletedTask;
        });
        return package;
    }

    private async Task CreateGallerySubfolderAsync(string destination, string key)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(destination);
        var package = BuildCreateGalleryFolderPackage(key, payload, recovery: false);
        var completion=await _scheduler.AdmitDurablePackageAsync(package,
            "create-gallery-folder-v1", payload, SchedulerPriority.ManualAction,
            SchedulerWorkKind.SourceProbe);
        await completion;
    }

    private async void FolderContext_DeletePhysicalDirectory_Click(
        object sender, RoutedEventArgs e)
    {
        if(RejectFaceFileOperation("DeleteFolder"))return;
        var tag = ContextFolder();
        if (tag is null) return;
        var path = FolderExclusionRules.Normalize(tag.FullPath);
        var owner = DisplayedMonitoredRoot(path);
        // A physical folder is independent of monitoring. A root or
        // private transfer stage, however, is never a valid delete target.
        if (IsProtectedPhysicalDeletePath(path))
        {
            PcasaDialog.Show(this, UiLanguage.T("Laufwerks- und Freigabewurzeln dürfen nicht gelöscht werden."),
                "PCasa", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // A monitored root can contain another independently monitored root.
        // Never delete a tree that crosses such a boundary.
        if (_dropTargetProjection.Any(entry => entry.Folder.Id != (owner?.Id ?? 0) &&
            FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath, path)))
        {
            PcasaDialog.Show(this,
                UiLanguage.T("Dieser Ordner enthält einen weiteren überwachten Stammordner. Die Ordner müssen zuerst getrennt werden."),
                "PCasa", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var count = _photoFolders.Where(f =>
            FolderExclusionRules.IsAtOrBelow(f.LocalPath, path))
            .Sum(f => f.ImageCount);
        var root = owner is not null && string.Equals(path,
            FolderExclusionRules.Normalize(owner.LocalPath),
            StringComparison.OrdinalIgnoreCase);
        var key = $"folder:filesystem-delete:{Guid.NewGuid():N}";
        const string type="folder-filesystem-delete-v1";
        var payload=JsonSerializer.Serialize(new FolderDeleteRecipe(owner?.Id ?? 0,path,root));
        var approval=PcasaDialog.RequestDeletion(this,key,type,payload,
            UiLanguage.T("Ordner einschließlich sämtlicher Unterordner und Dateien DAUERHAFT auf dem Datenträger löschen?") + "\n\n" +
            path + "\n\n" +
            UiLanguage.Format("{0:N0} katalogisierte Bilder sind betroffen. Zusätzlich werden alle anderen Dateien in diesem Ordner gelöscht.", count) + "\n\n" +
            UiLanguage.T("Dies ist NICHT nur ein Entfernen aus PCasa. Auf Netzlaufwerken ist möglicherweise kein Papierkorb verfügbar."),
            UiLanguage.T("Ordner endgültig löschen"),"FolderContextMenu");
        if(approval is null||RejectFaceFileOperation("DeleteFolderAfterConfirmation",path))return;
        try
        {
            BeginVisibleManualOperation(key, "Ordner auf Datenträger löschen", 1);
            try
            {
                var completion=await _scheduler.AdmitConfirmedDeletionAsync(key,type,payload,approval);
                await completion;
                if (await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is null)
                    return;
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
                ForgetDeletedFolderProjection(path);
                if(owner is not null)await RefreshFolderMutationProjectionAsync();
                else if(_explorerModeActive)PublishPhysicalCopyRoot(path);
            }
            finally { EndVisibleManualOperation(key); }
            StatusText.Text = UiLanguage.T("Ordner dauerhaft gelöscht: ") + path;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            PCasaDiagnostics.Write("FolderContext.PhysicalDelete", ex);
            PcasaDialog.Show(this,
                UiLanguage.T("Der Löschauftrag konnte nicht vollständig abgeschlossen werden.") + "\n\n" +
                ex.Message, UiLanguage.T("Ordner löschen"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool IsProtectedPhysicalDeletePath(string path)
        => !Path.IsPathFullyQualified(path) || FolderTreeCopyService.IsStagingPath(path) ||
           (Path.GetPathRoot(path) is string root &&
            string.Equals(path.TrimEnd('\\'),root.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase));

    // FolderId=0 is an explicitly physical-only deletion. Existing positive
    // IDs and durable creation-stamp receipts retain their original meaning.
    private sealed record FolderDeleteRecipe(long FolderId, string Path, bool RemoveRoot,
        long? CreationTicks = null);

    private SchedulerTaskPackage BuildFolderDeletePackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<FolderDeleteRecipe>(payload)
            ?? throw new InvalidDataException("Invalid folder deletion recipe.");
        var package = new SchedulerTaskPackage(key) { FixedLocalScope = request.Path };
        package.AddStep(async token =>
        {
            token.ThrowIfCancellationRequested();
            var path = request.Path;
            _scheduler.ReportProgress(key, "Dateisystemordner löschen", 0, 1, path);
            if (IsProtectedPhysicalDeletePath(path))
                throw new IOException("Laufwerks- und Freigabewurzeln dürfen nicht gelöscht werden.");

            var roots = _folderRepository.GetAll();
            if (roots.Any(entry => entry.Id != request.FolderId &&
                FolderExclusionRules.IsAtOrBelow(entry.LocalPath, path)))
                throw new IOException("Ein weiterer überwachter Stammordner liegt im Löschbereich.");
            var owner = roots.FirstOrDefault(entry => entry.Id == request.FolderId);
            bool physicalOnly=request.FolderId==0;
            if(physicalOnly&&(request.RemoveRoot||FolderExclusionRules.FindOwner(path,roots) is not null))
                throw new IOException("Löschbereich hat sich geändert.");
            if (owner is not null &&
                (!FolderExclusionRules.IsAtOrBelow(path, owner.LocalPath) ||
                 request.RemoveRoot != string.Equals(path, FolderExclusionRules.Normalize(owner.LocalPath),
                     StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Löschbereich hat sich geändert.");

            if (!_scheduler.SourceAvailability.CanAccess(path, token))
                throw new DurablePackageRetryException("Quelle vorübergehend offline: " +
                    SourceAvailabilityGate.RootOf(path));
            var presence = SourceFilePresence.Probe(path);
            if (presence == FilePresence.Unknown &&
                !_scheduler.SourceAvailability.CheckAfterSourceError(path, token))
                throw new DurablePackageRetryException("Quelle vorübergehend offline: " +
                    SourceAvailabilityGate.RootOf(path));
            if (presence == FilePresence.ConfirmedMissing &&
                (request.CreationTicks.HasValue || (owner is not null && !request.RemoveRoot)))
            {
                // A previous execution deleted the confirmed directory.
                // Never delete anything on an unreachable source.
            }
            else
            {
                if (presence != FilePresence.Present || !Directory.Exists(path) ||
                    (!physicalOnly && owner is null && (!request.RemoveRoot || !request.CreationTicks.HasValue)))
                    throw new IOException("Der Ordner ist nicht erreichbar; er wurde nicht gelöscht: " + path);
                var creation = Directory.GetCreationTimeUtc(path).Ticks;
                if (request.CreationTicks is long prepared && creation != prepared)
                    throw new IOException("Der Ordner wurde seit der Löschvorbereitung ersetzt: " + path);
                // Also reject linked ancestors: an apparently ordinary
                // child below a junction must not redirect a physical delete.
                FolderTreeCopyService.RejectLinkedAncestors(path);
                // Validate the entire tree before any irreversible mutation.
                var stack = new Stack<string>();
                stack.Push(path);
                while (stack.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var current = stack.Pop();
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Verknüpfter Ordner wird nicht gelöscht: " + current);
                    foreach (var child in Directory.EnumerateFileSystemEntries(current))
                    {
                        var attrs = File.GetAttributes(child);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Ordner enthält eine Dateisystem-Verknüpfung: " + child);
                        if ((attrs & FileAttributes.Directory) != 0) stack.Push(child);
                    }
                }
                request = request with { CreationTicks = creation };
                PersistWriteRecipe(key, request);
            }
            // A physical deletion is not an exclusion. Never remove the
            // catalog before confirming the disk operation. A durable
            // creation stamp allows reconciliation after a process exit.
            if(CatalogRenameService.HasUncommittedMove(_database,path))
                throw new DurablePackageRetryException("Ein offener Ordnertransfer schützt diesen Ordner.");
            using var ownDelete=OriginalFileMutationReceipts.Begin(path);
            if (presence == FilePresence.Present)
            {
                token.ThrowIfCancellationRequested();
                if (Directory.GetCreationTimeUtc(path).Ticks != request.CreationTicks)
                    throw new IOException("Der Ordner wurde seit der Löschvorbereitung ersetzt: " + path);
                Directory.Delete(path, recursive: true);
            }
            if(SourceFilePresence.Probe(path)!=FilePresence.ConfirmedMissing)
                throw new DurablePackageRetryException("Der gelöschte Ordner ist nicht sicher abwesend: "+path);
            if(owner is not null)
            {
                if(request.RemoveRoot)
                    _folderRepository.Remove(request.FolderId);
                else
                    new CatalogRemovalService(_database)
                        .DetachPhysicallyDeletedDirectory(request.FolderId,path,CancellationToken.None);
            }
            ownDelete.ConfirmMissing();
            await _scheduler.RetireRemovedFolderCopiesAsync(path).ConfigureAwait(false);
            _scheduler.ReportProgress(key, "Datenträgerordner gelöscht", 1, 1, path);
        });
        return package;
    }

    private int _createdFolderProjectionRequest;

    private void ForgetDeletedFolderProjection(string path)
    {
        ++_createdFolderProjectionRequest;
        _createdEmptyFolderPaths.RemoveWhere(p=>FolderExclusionRules.IsAtOrBelow(p,path));
        foreach(var id in _liveFolderCountSummaries.Where(pair=>pair.Value is { } folder&&
            FolderExclusionRules.IsAtOrBelow(folder.LocalPath,path)).Select(pair=>pair.Key).ToArray())
            _liveFolderCountSummaries.Remove(id);
        ForgetFolderActivity(path);
        FindFolderTreeItemByPath(FoldersTree,path);
        RemoveVisualFolderNode(FoldersTree,path);
    }

    private async Task RefreshCreatedFolderProjectionAsync()
    {
        // Preserve optimistic additions made while the committed snapshot is
        // being read; do not retain older registrations that disappeared.
        var request=++_createdFolderProjectionRequest;
        var before=_createdEmptyFolderPaths.ToArray();
        var committed=await _galleryCatalogReader.ReadAsync(_=>_folderRepository.GetCreatedDirectories());
        if(_shutdownStarted||Dispatcher.HasShutdownStarted||request!=_createdFolderProjectionRequest)return;
        var current=committed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var path in before)
            if(!current.Contains(path))_createdEmptyFolderPaths.Remove(path);
        _createdEmptyFolderPaths.UnionWith(current);
    }

    private async Task RefreshFolderMutationProjectionAsync(bool refreshMonitor = true, string? copiedTarget = null, bool publishToWorkspaces = true)
    {
        if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
        var watch=Stopwatch.StartNew();
        _dropTargetProjection = await _galleryCatalogReader.ReadAsync(
            _ => ReadFolderTreeConfigurationSnapshot());
        await RefreshCreatedFolderProjectionAsync();
        // A directory mutation can rebase both the source and explicit target
        // of a favorite. Read the committed definitions before projecting aliases.
        _favoriteFolders=await Task.Run(()=>new FavoriteRepository(_database).ReadFolders());
        if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
        _dragTargetValidity.Clear();
        long configurationMs=watch.ElapsedMilliseconds;
        await RefreshBrowseGalleryAsync(forceIndexReload: true, warmViewport: false,
            fromScanner: copiedTarget is not null);
        long galleryMs=watch.ElapsedMilliseconds-configurationMs;
        if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
        long treeStart=watch.ElapsedMilliseconds;
        await RefreshFolderTreeAfterMutationAsync();
        long treeMs=watch.ElapsedMilliseconds-treeStart;
        if (refreshMonitor) RefreshBackgroundMonitor();
        if (publishToWorkspaces)
            foreach (var window in WorkspaceWindows.Where(w => w != this && w._browseInitialized && !w._shutdownStarted).ToArray())
                await window.RefreshFolderMutationProjectionAsync(false, copiedTarget, false);
        PCasaDiagnostics.WriteMessage("Folder.MutationProjectionTiming",
            $"ConfigurationMs={configurationMs}; GalleryMs={galleryMs}; TreeMs={treeMs}; TotalMs={watch.ElapsedMilliseconds}");
    }

    // Building the pure tree model does not require the WPF dispatcher.
    // Use only immutable snapshots and publish only while their identities
    // and live count revision still match the current view.
    private async Task RefreshFolderTreeAfterMutationAsync()
    {
        var config=_dropTargetProjection;
        var originalFolders=_photoFolders;
        var serial=_liveFolderCountSerial;
        var committed=originalFolders.ToDictionary(f=>f.Id);
        foreach(var (id,latest) in _liveFolderCountSummaries)
        {
            if(latest is null)committed.Remove(id);
            else committed[id]=latest;
        }
        var folders=committed.Values.ToArray();
        var created=_createdEmptyFolderPaths.ToArray();
        var hidden=_folderRemovalPending?_pendingFolderRemovalPath:null;
        var clock=Stopwatch.StartNew();
        var model=await Task.Run(()=>BuildFolderTreeModel(config,folders,created,
            p=>hidden is not null&&FolderExclusionRules.IsAtOrBelow(p,hidden)));
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        long modelMs=clock.ElapsedMilliseconds;
        bool current=ReferenceEquals(config,_dropTargetProjection)&&
            ReferenceEquals(originalFolders,_photoFolders)&&serial==_liveFolderCountSerial&&
            _createdEmptyFolderPaths.SetEquals(created)&&
            string.Equals(hidden,_folderRemovalPending?_pendingFolderRemovalPath:null,StringComparison.OrdinalIgnoreCase);
        await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.Background);
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        current=current&&ReferenceEquals(config,_dropTargetProjection)&&
            ReferenceEquals(originalFolders,_photoFolders)&&serial==_liveFolderCountSerial&&
            _createdEmptyFolderPaths.SetEquals(created)&&
            string.Equals(hidden,_folderRemovalPending?_pendingFolderRemovalPath:null,StringComparison.OrdinalIgnoreCase);
        long uiStart=clock.ElapsedMilliseconds;
        RefreshFolderTreeCore(preserveGalleryAnchor:true,preparedModel:current?model:null);
        PCasaDiagnostics.WriteMessage("Folder.TreeProjectionTiming",
            $"ModelMs={modelMs}; Reused={current}; UiMs={clock.ElapsedMilliseconds-uiStart}");
    }

    private void FolderContext_OpenExplorer_Click(object sender, RoutedEventArgs e)
    {
        var tag = ContextFolder();
        if (tag is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = "\"" + tag.FullPath + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            PcasaDialog.Show(this, ex.Message, "Windows Explorer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void FolderContext_Info_Click(object sender, RoutedEventArgs e)
    {
        var tag = ContextFolder();
        if (tag is null) return;
        ShowFolderContextInfo(tag);
    }

    private void ShowFolderContextInfo(FolderTreeTag tag)
    {
        var root = DisplayedMonitoredRoot(tag.FullPath);
        var folders = _photoFolders.Where(f => IsInside(f.LocalPath, tag.FullPath)).ToArray();
        var total = folders.Sum(f => f.ImageCount);
        var excluded = root is not null &&
            FolderExclusionRules.IsExcluded(tag.FullPath,
                DisplayedExcludedPaths(root.Id), DisplayedIncludedPaths(root.Id));
        var state = root is null ? UiLanguage.T("Nicht überwacht") :
            excluded ? UiLanguage.T("Im Ordnermanager deaktiviert") : UiLanguage.T("Überwacht");
        PcasaDialog.Show(this,
            UiLanguage.Format("Pfad: {0}\n\nBilder (einschließlich Unterordner): {1:N0}\nBildordner: {2:N0}\nStatus: {3}",
                tag.FullPath, total, folders.Length, state),
            UiLanguage.T("PCasa – Ordnerinformationen"), MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void FolderContext_Exclude_Click(object sender, RoutedEventArgs e)
    {
        var tag = ContextFolder();
        if (tag is null) return;
        var root = DisplayedMonitoredRoot(tag.FullPath);
        if (root is null)
        {
            PcasaDialog.Show(this, UiLanguage.T("Dieser Ordner liegt außerhalb der PCasa-Überwachung."),
                "PCasa", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var path = FolderExclusionRules.Normalize(tag.FullPath);
        if (FolderExclusionRules.IsExcluded(path,
                DisplayedExcludedPaths(root.Id), DisplayedIncludedPaths(root.Id)))
        {
            PcasaDialog.Show(this, UiLanguage.T("Der Ordner ist bereits deaktiviert."),
                "PCasa", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var removeMonitoredRoot = string.Equals(
            path, FolderExclusionRules.Normalize(root.LocalPath),
            StringComparison.OrdinalIgnoreCase);
        var count = _photoFolders.Where(f => IsInside(f.LocalPath, path))
            .Sum(f => f.ImageCount);
        var actionDescription = removeMonitoredRoot
            ? UiLanguage.T("Der überwachte Ordner wird auch aus dem Ordnermanager entfernt.")
            : UiLanguage.T("Der Unterordner bleibt im Ordnermanager deaktiviert auswählbar.");
        var answer = PcasaDialog.Show(this,
            UiLanguage.Format("Ordner einschließlich Unterordnern aus PCasa entfernen?\n\n{0}\n\n{1:N0} katalogisierte Bilder verschwinden sofort aus PCasa.\n", path, count) +
            UiLanguage.T("Die Originaldateien bleiben unverändert. ") + actionDescription,
            UiLanguage.T("Aus PCasa entfernen"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            await RemoveFolderFromPcasaAsync(root.Id, path, removeMonitoredRoot);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("FolderContext.Remove", ex);
            PcasaDialog.Show(this, UiLanguage.T("Die Bereinigung konnte nicht abgeschlossen werden.") + "\n\n" +
                ex.Message, "PCasa", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void FolderContext_Rename_Click(object sender, RoutedEventArgs e)
    {
        if (FoldersTree.SelectedItem is TreeViewItem item &&
            FindFolderRenameLabel(item) is { } label)
            BeginFolderInlineRename(item, label);
    }

    private async Task EnableFolderRenameIfAvailableAsync(
        ContextMenu parent, MenuItem item, string path)
    {
        var available = await FolderRenameAvailableAsync(path);
        if (!Dispatcher.HasShutdownStarted &&
            parent.Items.Contains(item) &&
            ContextFolder() is { } current &&
            string.Equals(current.FullPath, path,
                StringComparison.OrdinalIgnoreCase))
            item.IsEnabled = available;
    }

    // Context menu contents reflect the currently selected physical folder;
    // never display an action that cannot apply to that folder.
    private void FolderContext_LinkDevelopments_Click(object sender,RoutedEventArgs e)
    {
        if(ContextFolder() is { } tag && IsRawFolder(tag)) OpenDevelopmentLinkDialog(tag.FullPath);
    }

    private void FoldersTree_ContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var tag = ContextFolder();
        UpdateFolderTransferMenu(tag);
        ContextCreateVirtualFolderMenuItem.Visibility=_appearance.VirtualFoldersEnabled&&tag is not null?Visibility.Visible:Visibility.Collapsed;
        ContextCreateVirtualFolderMenuItem.IsEnabled=!FaceFileOperationsBlocked;
        ContextLinkDevelopmentsMenuItem.Visibility=IsRawFolder(tag)?Visibility.Visible:Visibility.Collapsed;
        if(menu.Items.OfType<MenuItem>().FirstOrDefault(x=>x.Name=="ContextFavoriteFolderMenuItem") is { } favorite)
            ConfigureFavoriteFolderMenuItem(menu,favorite,tag?.PhotoFolderId);

        var add = menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
            item.Name == "ContextAddToPcasaMenuItem");
        var remove = menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
            item.Name == "ContextRemoveFromPcasaMenuItem");
        var rename = menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
            item.Name == "ContextRenameFolderMenuItem");
        if (add is null || remove is null || rename is null) return;
        rename.IsEnabled = false;
        if (tag is null)
        {
            add.Visibility = Visibility.Collapsed;
            remove.Visibility = Visibility.Collapsed;
            rename.Visibility = Visibility.Collapsed;
            return;
        }
        var root = DisplayedMonitoredRoot(tag.FullPath);
        var covered = root is not null &&
            !FolderExclusionRules.IsExcluded(tag.FullPath,
                DisplayedExcludedPaths(root.Id), DisplayedIncludedPaths(root.Id));
        add.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
        remove.Visibility = covered ? Visibility.Visible : Visibility.Collapsed;
        rename.Visibility = FolderTransferSourceAllowed(tag.FullPath) ? Visibility.Visible : Visibility.Collapsed;
        if (rename.Visibility==Visibility.Visible)
            _ = EnableFolderRenameIfAvailableAsync(menu, rename, tag.FullPath);
    }
}
