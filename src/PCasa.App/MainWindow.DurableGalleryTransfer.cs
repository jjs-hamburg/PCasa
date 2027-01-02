using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly DurableGalleryTransferJournal _durableGalleryTransfers;

    private sealed record DurableGalleryTransferRecipe(
        string[] Sources, string Destination, bool Move, bool NeverReplace = false,
        bool NativeShell = false,int[]? PublishedMoves=null,NameConflict? ConflictPolicy=null,
        int[]? CatalogFailures=null, GalleryTransferOutcome? Outcome=null);

    // This factory is called both for new manual drops and, with exactly the
    // same fixed step layout, by the scheduler after an application restart.
    private SchedulerTaskPackage BuildDurableGalleryTransferPackage(
        string key, string payload)
        => BuildDurableGalleryTransferPackage(key, payload, recovered: true);

    private SchedulerTaskPackage BuildDurableGalleryTransferPackage(
        string key, string payload, bool recovered)
    {
        var recipe = JsonSerializer.Deserialize<DurableGalleryTransferRecipe>(payload)
            ?? throw new InvalidDataException("Ungültiges Dateiübertragungspaket.");
        if (recipe.Sources is null || recipe.Sources.Length == 0 ||
            string.IsNullOrWhiteSpace(recipe.Destination))
            throw new InvalidDataException("Leeres Dateiübertragungspaket.");
        var journal = _durableGalleryTransfers;
        var package = new SchedulerTaskPackage(key);
        var phase = recipe.Sources.All(FolderScanner.IsSupportedImagePath)
            ? (recipe.Move ? "Bilder verschieben" : "Bilder kopieren")
            : (recipe.Move ? "Dateien verschieben" : "Dateien kopieren");
        var presentationTier = _activeBrowseTier;
        var navigationAtStart = _explicitGalleryNavigationVersion;
        var fencedEpochs = new Dictionary<string, long>(
            StringComparer.OrdinalIgnoreCase);

        MonitoredFolder OwnerOf(string target)
        {
            var owner = FolderExclusionRules.FindOwner(
                target, _folderRepository.GetAll());
            if (owner is null || !IsMonitoredGalleryDestination(target))
                throw new IOException(
                    "Ziel ist nicht mehr Teil eines überwachten Ordners: " + target);
            return owner;
        }

        void FenceInventory(MonitoredFolder root)
        {
            var epoch = _folderRepository.GetScanEpoch(root.CanonicalPath);
            if (fencedEpochs.TryGetValue(root.CanonicalPath, out var previous) &&
                previous == epoch) return;
            fencedEpochs[root.CanonicalPath] =
                _folderRepository.BeginManualScan(root.CanonicalPath);
        }

        GalleryTransferOutcome ReadOutcome()=>DurableGalleryTransferJournal.ReadOutcome(
            _database,key,recipe.CatalogFailures?.Length??0);
        GalleryTransferOutcome? lastReportedOutcome=null;
        void ReportTransfer(string caption,string? path=null,bool refresh=false)
        {
            var outcome=lastReportedOutcome=refresh||lastReportedOutcome is null
                ?ReadOutcome():lastReportedOutcome;
            _scheduler.ReportProgress(key,caption,outcome.Processed,recipe.Sources.Length,path,outcome);
        }

        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(recipe.Destination))
                throw new DurablePackageRetryException("Zielordner nicht erreichbar: " + recipe.Destination);
            _ = OwnerOf(recipe.Destination);
            ReportTransfer(phase);
            return Task.CompletedTask;
        });

        for (var index = 0; index < recipe.Sources.Length; index++)
        {
            var ordinal = index;
            var source = recipe.Sources[ordinal];

            // Step A: persist the chosen physical destination BEFORE mutation,
            // and acknowledge the physical result before the next step.
            package.AddStep(async token =>
            {
                token.ThrowIfCancellationRequested();
                // This becomes visible BEFORE waiting for a blocked SMB or
                // image-path lock. The scheduler owns progress even while
                // the physical operation has not yet started.
                ReportTransfer(phase,source);
                var receipt = journal.Get(key, ordinal);
                if (receipt is null)
                {
                    var proposedDestination = Path.Combine(
                        recipe.Destination, Path.GetFileName(source));
                    var destination = proposedDestination;
                    var replace = false;
                    var reserved = journal.ReservedDestinations(key);
                    var samePath = string.Equals(
                        source, proposedDestination, StringComparison.OrdinalIgnoreCase);
                    if (samePath && recipe.Move)
                    {
                        journal.Prepare(key, ordinal, new GalleryTransferReceipt(
                            source, destination, recipe.Move, false, 0,
                            null, null, null, "skipped"));
                        return;
                    }
                    if (reserved.Contains(destination))
                        destination = UniqueCopyPath(destination, reserved);
                    else if (samePath || File.Exists(destination))
                    {
                        // External editor results are always new files.
                        // Even after durable retry, a saved RAW/JPG original
                        // must never be a replaceable conflict candidate.
                        NameConflict choice;
                        if(recipe.NeverReplace||samePath)choice=NameConflict.KeepBoth;
                        else if(recipe.ConflictPolicy is NameConflict.Replace or NameConflict.KeepBoth or NameConflict.Skip)
                            choice=recipe.ConflictPolicy.Value;
                        else
                        {
                            var decision=await Dispatcher.InvokeAsync(
                                ()=>ResolveFileConflict(proposedDestination,recipe.Sources.Length>1));
                            token.ThrowIfCancellationRequested();
                            choice=decision.Choice;
                            if(decision.ApplyAll&&choice!=NameConflict.Cancel)
                            {
                                recipe=recipe with {ConflictPolicy=choice};
                                PersistWriteRecipe(key,recipe);
                            }
                        }
                        token.ThrowIfCancellationRequested();
                        if (choice == NameConflict.Cancel)
                            throw new OperationCanceledException(
                                "Dateiübertragung auf Benutzerwunsch abgebrochen.");
                        if (choice == NameConflict.Skip)
                        {
                            journal.Prepare(key, ordinal, new GalleryTransferReceipt(
                                source, destination, recipe.Move, false, 0,
                                null, null, null, "skipped"));
                            return;
                        }
                        if (choice == NameConflict.Replace && !samePath)
                            replace = true;
                        else destination = UniqueCopyPath(destination, reserved);
                    }

                    // Identity and root decisions belong to the same physical
                    // file gate. No second worker is allowed to change paths
                    // while we materialize the receipt.
                    using (SourceFileLocks.EnterPair(source, destination, token))
                    {
                        token.ThrowIfCancellationRequested();
                        var root = OwnerOf(destination);
                        var fromId = recipe.Move ? CatalogImageIdAtPath(source) : null;
                        var targetId = replace ? CatalogImageIdAtPath(destination) : null;
                        // This stable ID owns the EXISTING relocation intent,
                        // rather than spawning a second recovery subsystem.
                        var intentId = recipe.Move && fromId.HasValue
                            ? "gallery-transfer:" + key + ":" + ordinal
                            : null;
                        receipt = journal.Prepare(key, ordinal,
                            new GalleryTransferReceipt(source, destination,
                                recipe.Move, replace, root.Id, fromId, targetId,
                                intentId, "planned"));
                    }
                }

                if (receipt.Phase is "skipped" or "indexed" or "materialized")
                {
                    ReportTransfer(phase,receipt.Destination);
                    return;
                }

                using var ownTarget=OriginalFileMutationReceipts.Begin(receipt.Destination);
                using var ownSource=receipt.Move ? OriginalFileMutationReceipts.Begin(receipt.Source) : null;
                using (SourceFileLocks.EnterPair(
                    receipt.Source, receipt.Destination, token))
                {
                    token.ThrowIfCancellationRequested();
                    var owner = OwnerOf(receipt.Destination);
                    if (owner.Id != receipt.TargetRootId)
                        throw new IOException(
                            "Überwachter Zielordner wurde zwischenzeitlich geändert.");
                    var initialAttempt = receipt.Phase == "planned";
                    if (initialAttempt)
                    {
                        // Fence running inventory scans for both involved roots.
                        FenceInventory(owner);
                        if (receipt.Move)
                        {
                            var sourceRoot = FolderExclusionRules.FindOwner(
                                receipt.Source, _folderRepository.GetAll());
                            if (sourceRoot is not null) FenceInventory(sourceRoot);
                        }
                        // This intent precedes any physical move.
                        journal.EnsureRelocationIntent(receipt);
                        journal.Advance(key, ordinal, "planned", "executing");
                    }
                    else if (receipt.Phase != "executing")
                        throw new InvalidOperationException(
                            "Unerwarteter Datei-Checkpoint: " + receipt.Phase);

                    var sourcePresence = SourceFilePresence.Probe(receipt.Source);
                    var destinationPresence =
                        SourceFilePresence.Probe(receipt.Destination);
                    if (sourcePresence == FilePresence.Unknown ||
                        destinationPresence == FilePresence.Unknown)
                        throw new DurablePackageRetryException(
                            "Dateizustand unklar (NAS/VPN offline); Wiederaufnahme vorgemerkt: " +
                            receipt.Source);

                    if (!initialAttempt &&
                        sourcePresence == FilePresence.ConfirmedMissing &&
                        destinationPresence == FilePresence.Present &&
                        receipt.Move)
                    {
                        // A move completed immediately before process death.
                        // The next fixed step will reconcile its existing intent.
                        journal.Advance(key, ordinal, "executing", "materialized");
                    }
                    else if(!initialAttempt&&receipt.Move&&recipe.PublishedMoves?.Contains(ordinal)==true&&
                        sourcePresence==FilePresence.Present&&destinationPresence==FilePresence.Present)
                    {
                        // Only a positively persisted publication can authorize
                        // retrying source removal. Recheck both current bytes.
                        FolderTreeCopyService.RemoveVerifiedFileSource(receipt.Source,receipt.Destination,token);
                        journal.Advance(key,ordinal,"executing","materialized");
                    }
                    else if (!initialAttempt &&
                        !receipt.Move &&
                        sourcePresence == FilePresence.Present &&
                        destinationPresence == FilePresence.Present &&
                        FilesHaveEqualContent(receipt.Source, receipt.Destination, token))
                    {
                        // An atomic staged copy reached its final destination
                        // but died before SQLite acknowledged it. Never copy twice.
                        journal.Advance(key, ordinal, "executing", "materialized");
                    }
                    else
                    {
                        if (sourcePresence != FilePresence.Present)
                            throw new IOException(
                                "Quelldatei nicht erreichbar: " + receipt.Source);
                        if (destinationPresence == FilePresence.Present &&
                            (!initialAttempt || !receipt.Replace))
                            throw new IOException(
                                "Zielzustand nach Unterbrechung nicht eindeutig. " +
                                "Keine automatische Überschreibung: " +
                                receipt.Destination);

                        try
                        {
                            if (recipe.NativeShell && !recipe.NeverReplace && receipt.Move)
                            {
                                // The shell owns physical transfer and its native
                                // progress/cancel UI. PCasa owns only the receipt
                                // and the subsequent catalog mutation.
                                var hwnd = Dispatcher.Invoke(() =>
                                    new System.Windows.Interop.WindowInteropHelper(this).Handle);
                                var shell = WindowsShellTransfer.Execute(receipt.Source,
                                    receipt.Destination, receipt.Move, receipt.Replace, hwnd, token);

                                // The shell may return an error/abort AFTER the
                                // physical move. Reconcile the actual paths before
                                // reporting failure or permitting a retry.
                                var from = SourceFilePresence.Probe(receipt.Source);
                                var to = SourceFilePresence.Probe(receipt.Destination);
                                var materialized = to == FilePresence.Present &&
                                    (receipt.Move ? from == FilePresence.ConfirmedMissing :
                                     from == FilePresence.Present && (shell.Completed ||
                                     FilesHaveEqualContent(receipt.Source, receipt.Destination,
                                         CancellationToken.None)));
                                if (!materialized)
                                {
                                    if (shell.Aborted && !token.IsCancellationRequested &&
                                        from == FilePresence.Present)
                                    {
                                        // Explicit shell cancellation never replays
                                        // the remaining transfer or deletes a source.
                                        journal.SkipExecuting(key, ordinal, receipt.RelocationId);
                                        throw new OperationCanceledException();
                                    }
                                    token.ThrowIfCancellationRequested();
                                    throw new IOException("Dateiübertragung unterbrochen: " +
                                        receipt.Source, shell.Error);
                                }
                                if (!shell.Completed)
                                    PCasaDiagnostics.WriteMessage("Gallery.ShellTransfer",
                                        "Physical result confirmed after shell failure: " + receipt.Destination);
                            }
                            else if (receipt.Move)
                                _ = ServerSideFileMover.Move(
                                    receipt.Source, receipt.Destination,
                                    receipt.Replace,
                                    stagingPath: TransferStagePath(key, ordinal,
                                        receipt.Destination),
                                    cancellationToken: token,onCopyPublished:()=>
                                    {
                                        recipe=recipe with {PublishedMoves=(recipe.PublishedMoves??Array.Empty<int>()).Append(ordinal).Distinct().ToArray()};
                                        PersistWriteRecipe(key,recipe);
                                    });
                            else
                                FolderTreeCopyService.PublishVerifiedFile(
                                    receipt.Source, receipt.Destination,
                                    TransferStagePath(key,ordinal,receipt.Destination),
                                    key,token,replace:receipt.Replace);
                        }
                        catch (IOException ex)
                        {
                            // The durable 'executing' receipt is intentionally
                            // left intact. Replay probes both files before
                            // deciding whether anything may be repeated.
                            throw new DurablePackageRetryException(
                                "Dateiübertragung unterbrochen: " +
                                receipt.Source, ex);
                        }
                        // Cancellation is checked only AFTER this receipt:
                        // a completed filesystem change must not be forgotten.
                        journal.Advance(key, ordinal, "executing", "materialized");
                    }
                }
                var confirmed=new FileInfo(receipt.Destination);
                ownTarget.Confirm(confirmed.Length,confirmed.LastWriteTimeUtc.Ticks);
                ownSource?.ConfirmMissing();
                ReportTransfer(phase,receipt.Destination);
            });

            // Step B: catalog reconciliation; idempotent when the SQLite
            // relocation committed before its scheduler cursor was saved.
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                var receipt = journal.Get(key, ordinal) ??
                    throw new IOException("Datei-Checkpoint fehlt: " + ordinal);
                if (receipt.Phase is "skipped" or "indexed" ||
                    recipe.CatalogFailures?.Contains(ordinal)==true)
                {
                    ReportTransfer(phase,receipt.Destination,refresh:true);
                    return Task.CompletedTask;
                }
                if (receipt.Phase != "materialized")
                    throw new IOException(
                        "Datei wurde nicht bestätigt: " + receipt.Destination);
                var root = OwnerOf(receipt.Destination);
                if (root.Id != receipt.TargetRootId)
                    throw new IOException("Zielwurzel geändert; Katalog nicht aktualisiert.");
                if (SourceFilePresence.Probe(receipt.Destination) != FilePresence.Present)
                    throw new DurablePackageRetryException(
                        "Zieldatei nicht sicher erreichbar: " + receipt.Destination);

                long? previousFolderId = null;
                using (SourceFileLocks.EnterPair(
                    receipt.Source, receipt.Destination, token))
                {
                    token.ThrowIfCancellationRequested();
                    if (receipt.Move && receipt.SourceImageId is long imageId)
                    {
                        if (CatalogImageIdAtPath(receipt.Source) == imageId)
                            previousFolderId = _imageCatalog.GetImagePhotoFolderId(imageId);
                        if (CatalogImageIdAtPath(receipt.Destination) != imageId &&
                            !_imageCatalog.RelocateImage(imageId,
                                receipt.Source, receipt.Destination, root,
                                CancellationToken.None, receipt.RelocationId,
                                replaceCatalogImageId:receipt.Replace?receipt.ReplacedImageId:null) &&
                            CatalogImageIdAtPath(receipt.Destination) != imageId)
                            throw new IOException(
                                "Verschiebung nicht im Katalog bestätigt: " +
                                receipt.Destination);
                    }
                    else if(FolderScanner.IsSupportedImagePath(receipt.Destination))
                    {
                        // Never delete a newly indexed replacement on retry:
                        // detach ONLY the originally observed destination ID.
                        if (receipt.Replace &&
                            receipt.ReplacedImageId is long oldId &&
                            CatalogImageIdAtPath(receipt.Destination) == oldId)
                            new CatalogRemovalService(_database)
                                .DetachImage(oldId, receipt.Destination);
                        var scan = ScanTransferredFile(root,receipt.Destination,token);
                        bool knownDecodeFailure=scan.SingleFileDecodeFailure||
                            (scan.Unchanged>0&&HasTransferredImportError(receipt.Destination));
                        if (scan.Failed > 0||knownDecodeFailure)
                        {
                            // A permanent decoder failure is not a failed
                            // physical transfer. Preserve its materialized
                            // receipt, record the terminal outcome BEFORE
                            // advancing the package cursor, and continue.
                            // Editor imports and transient/catalog errors must
                            // still fail explicitly rather than be accepted.
                            if(recipe.NeverReplace||!knownDecodeFailure)
                                throw new IOException("Katalogaufnahme fehlgeschlagen: "+receipt.Destination);
                            using(var readable=File.Open(receipt.Destination,FileMode.Open,
                                FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                                _=readable.ReadByte();
                            recipe=recipe with {CatalogFailures=(recipe.CatalogFailures??Array.Empty<int>())
                                .Append(ordinal).Distinct().ToArray()};
                            PersistWriteRecipe(key,recipe);
                            PCasaDiagnostics.WriteMessage("Gallery.TransferDecodeFailure",receipt.Destination);
                            ReportTransfer(phase,receipt.Destination,refresh:true);
                            return Task.CompletedTask;
                        }
                        if(CatalogImageIdAtPath(receipt.Destination) is null)
                            throw new DurablePackageRetryException("Katalogaufnahme nicht bestätigt: "+receipt.Destination);
                    }
                    journal.Advance(key, ordinal, "materialized", "indexed");
                }
                // Publish intermediate source/target changes only if the
                // user still focuses one of those folders. The final package
                // step reconciles all hidden or unrelated changes at once.
                if (!recovered && recipe.Sources.Length>1 &&
                    CatalogImageIdAtPath(receipt.Destination) is long committedId)
                    PublishCommittedGalleryImage(presentationTier, committedId,
                        previousFolderId, receipt.ReplacedImageId, onlyFocusedFolder: true);
                ReportTransfer(phase,receipt.Destination,refresh:true);
                return Task.CompletedTask;
            });
        }

        // Step C: publication is part of the SAME durable package, and
        // rerunning it after a crash only reloads the authoritative catalog.
        package.AddStep(async token =>
        {
            token.ThrowIfCancellationRequested();
            var outcome=ReadOutcome();
            if(outcome.Processed!=recipe.Sources.Length)
                throw new IOException("Dateiübertragung noch nicht vollständig bestätigt.");
            recipe=recipe with {Outcome=outcome};
            PersistWriteRecipe(key,recipe);
            _scheduler.ReportProgress(key,"Galerie aktualisieren",outcome.Processed,
                recipe.Sources.Length,transferOutcome:outcome);
            // The final receipt identifies exact committed destinations and
            // replaced identities. No complete index read, even after restart.
            var changed=new HashSet<long>();
            var copies=new Dictionary<long,long>();
            var verifiedPreviews=new Dictionary<long,long>();
            using(var db=_database.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="""
                    SELECT d.id,s.id,r.replaced_image_id,r.source_image_id,r.move_file,
                           d.photo_folder_id,s.photo_folder_id,
                           CASE WHEN s.content_sha256 IS NOT NULL AND s.content_sha256=d.content_sha256 AND s.file_size=d.file_size THEN 1 ELSE 0 END
                    FROM gallery_transfer_receipts r
                    LEFT JOIN images d ON d.local_path=r.destination_path COLLATE NOCASE
                    LEFT JOIN images s ON s.local_path=r.source_path COLLATE NOCASE
                    WHERE r.package_key=$key AND r.phase IN ('indexed','materialized');
                    """;
                cmd.Parameters.AddWithValue("$key",key);
                using var rows=cmd.ExecuteReader();
                while(rows.Read())
                {
                    if(!rows.IsDBNull(2))changed.Add(rows.GetInt64(2));
                    if(!rows.IsDBNull(3))changed.Add(rows.GetInt64(3));
                    if(rows.IsDBNull(0))continue;
                    var id=rows.GetInt64(0);changed.Add(id);
                    if(rows.GetInt32(4)==0&&!rows.IsDBNull(1)&&!rows.IsDBNull(5)&&!rows.IsDBNull(6)&&
                        rows.GetInt64(5)==rows.GetInt64(6)&&id!=rows.GetInt64(1))
                        {
                        var sourceId=rows.GetInt64(1);
                        copies[id]=sourceId;
                        if(rows.GetInt32(7)!=0)
                        {
                            changed.Add(sourceId);
                            verifiedPreviews[id]=sourceId;
                        }
                    }
                }
            }
            await Dispatcher.InvokeAsync(async () =>
            {
                if (_shutdownStarted) return;
                await _scheduler.ExecuteDependentStepAsync(key,()=>
                    RefreshCommittedGalleryImagesAsync(changed,copies,verifiedPreviews));
                // Ordinary copies keep the original selection and scroll
                // anchor. Only moves retain the existing target navigation.
                if (recipe.Move && !recovered && navigationAtStart == _explicitGalleryNavigationVersion)
                {
                    var movedIds = journal.MovedImageIds(key);
                    _selectedImageIds.Clear();
                    _selectedImageIds.UnionWith(movedIds);
                    if (_selectedImageIds.Count == 0)
                        _gallerySelection.Reset();
                    ApplyGallerySelection();
                    var first = _displayedBrowseIndex.FirstOrDefault(
                        entry => movedIds.Contains(entry.ImageId));
                    if (first is not null &&
                        navigationAtStart == _explicitGalleryNavigationVersion)
                        ScrollGalleryImageIntoView(first.ImageId);
                }
                StatusText.Text = FormatGalleryTransferOutcome(outcome,recipe.Move);
            }).Task.Unwrap();
            _scheduler.ReportProgress(key,"Galerie aktualisiert",outcome.Processed,
                recipe.Sources.Length,transferOutcome:outcome);
        });
        return package;
    }

    // A committed transfer is not made unsuccessful by optional receipt
    // garbage collection. Completed receipts remain safe until the existing
    // startup cleanup or the next successful transfer can reclaim them.
    private Task<bool> ConfirmGalleryTransferCompletionAsync(string key)
        =>Task.Run(()=>
        {
            if(DurablePackageJournal.OpenExisting(_database).CompletedPayload(key) is null)
                return false;
            PCasaDiagnostics.WriteMessage("Gallery.TransferCompletion",$"Key={key}; Phase=JournalConfirmed");
            try{_durableGalleryTransfers.PruneCompleted();}
            catch(Exception ex){PCasaDiagnostics.Write("Gallery.TransferReceiptCleanup",ex);}
            return true;
        });

    private async Task ObserveRecoveredGalleryTransferAsync(Task completion,string key)
    {
        string? status=null;
        try
        {
            await completion;
            var payload=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key));
            if(payload is not null&&JsonSerializer.Deserialize<DurableGalleryTransferRecipe>(payload) is { } recipe)
            {
                if(await ConfirmGalleryTransferCompletionAsync(key))
                    status=GalleryTransferCompletionText(recipe);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.TransferRecovery",ex);}
        finally
        {
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                if(status is not null)PublishTransferCompletionStatus(status);
            }
        }
    }

    internal static string FormatGalleryTransferOutcome(GalleryTransferOutcome outcome,bool move)
        => UiLanguage.Format(move?"{0:N0} verschoben":"{0:N0} kopiert",outcome.Succeeded)
            +" · "+UiLanguage.Format("{0:N0} übersprungen",outcome.Skipped)
            +(outcome.Failed>0?" · "+UiLanguage.Format("{0:N0} fehlerhaft",outcome.Failed):"");

    private static string GalleryTransferCompletionText(DurableGalleryTransferRecipe recipe)
        => UiLanguage.T("Dateiübertragung abgeschlossen: ")+recipe.Destination+
            (recipe.Outcome is { } outcome?" · "+FormatGalleryTransferOutcome(outcome,recipe.Move):"");

    private const AutomaticChangeOrigin TransferWatcherOrigins=AutomaticChangeOrigin.WatcherCreated|
        AutomaticChangeOrigin.WatcherChanged|AutomaticChangeOrigin.WatcherRenamed;
    private static bool OnlyTransferWatcherOrigins(AutomaticChangeOrigin origins)
        =>origins!=AutomaticChangeOrigin.None&&(origins&~TransferWatcherOrigins)==0;

    private sealed record TransferNoticeProof(byte[] Hash,long Size,long Modified,long Created,DateTime Until);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,TransferNoticeProof> _transferNoticeProofs=
        new(StringComparer.OrdinalIgnoreCase);
    private enum TransferNoticeDecision { None,Verified,Changed }

    private TransferNoticeProof? ReadTransferProof(string path)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT content_sha256,file_size,modified_utc_ticks,created_utc_ticks FROM images
            WHERE local_path=$path COLLATE NOCASE AND length(content_sha256)=32
              AND created_utc_ticks IS NOT NULL AND import_error IS NULL
              AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification WHERE image_id=images.id);
            """;
        cmd.Parameters.AddWithValue("$path",path);
        using var row=cmd.ExecuteReader();
        return row.Read()?new TransferNoticeProof((byte[])row.GetValue(0),row.GetInt64(1),row.GetInt64(2),
            row.GetInt64(3),DateTime.UtcNow.AddMinutes(2)):null;
    }

    private bool HasTransferredImportError(string path)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM images WHERE local_path=$path COLLATE NOCASE AND import_error IS NOT NULL)";
        cmd.Parameters.AddWithValue("$path",path);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    private ScanResult ScanTransferredFile(MonitoredFolder root,string path,CancellationToken token,string? moveOperationId=null)
    {
        // A pre-scan watcher revision is covered by the fresh import.
        // Never retire a newer notice or mixed maintenance/audit request.
        var key=$"automatic:{root.Id}:{BackgroundFolderChangeKind.ScanFile}:{path}";
        var accepted=_folderRepository.GetPendingAutomaticChange(key);
        var scan=_folderScanner.ScanFile(root,path,cancellationToken:token,publishCatalogChange:false,moveOperationId:moveOperationId);
        if(scan.Failed==0&&scan.Updated>0&&ReadTransferProof(path) is { } proof)
        {
            _transferNoticeProofs[path]=proof;
            if(accepted is not null&&OnlyTransferWatcherOrigins(accepted.Change.EffectiveOrigins))
                _folderRepository.CompleteFilePackageMember(root.Id,Path.GetDirectoryName(path)!,accepted);
            if(_transferNoticeProofs.Count>4096)
                foreach(var item in _transferNoticeProofs)
                    if(item.Value.Until<DateTime.UtcNow)_transferNoticeProofs.TryRemove(item.Key,out _);
        }
        return scan;
    }

    private TransferNoticeDecision VerifyRecentTransferNotice(string path,CancellationToken token)
    {
        if(!_transferNoticeProofs.TryGetValue(path,out var proof))return TransferNoticeDecision.None;
        if(proof.Until<DateTime.UtcNow)
        {
            _transferNoticeProofs.TryRemove(path,out _);return TransferNoticeDecision.None;
        }
        var catalog=ReadTransferProof(path);
        if(catalog is null||!catalog.Hash.SequenceEqual(proof.Hash)||catalog.Size!=proof.Size||
            catalog.Modified!=proof.Modified||catalog.Created!=proof.Created)
        {
            _transferNoticeProofs.TryRemove(path,out _);return TransferNoticeDecision.None;
        }
        using var guard=SourceFileLocks.Enter(path,token);
        var info=new FileInfo(path);
        if(!info.Exists||info.Length!=proof.Size||info.LastWriteTimeUtc.Ticks!=proof.Modified||
            info.CreationTimeUtc.Ticks!=proof.Created)
        {
            _transferNoticeProofs.TryRemove(path,out _);return TransferNoticeDecision.Changed;
        }
        // Delayed notifications may also be genuine same-stamp external
        // changes. Verify bytes before skipping any forced EXIF reread.
        if(ContentHashService.HashFile(path,token).SequenceEqual(proof.Hash))return TransferNoticeDecision.Verified;
        _transferNoticeProofs.TryRemove(path,out _);return TransferNoticeDecision.Changed;
    }

    private static bool FilesHaveEqualContent(
        string source, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (new FileInfo(source).Length != new FileInfo(destination).Length)
            return false;
        using var a = File.OpenRead(source);
        using var b = File.OpenRead(destination);
        var sourceHash = ContentHashService.Hash(a,token);
        token.ThrowIfCancellationRequested();
        var destinationHash = ContentHashService.Hash(b,token);
        token.ThrowIfCancellationRequested();
        return sourceHash.AsSpan().SequenceEqual(destinationHash);
    }

    private static string TransferStagePath(
        string key, int ordinal, string destination)
    {
        var fingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(key + ":" + ordinal)))[..16];
        return destination + ".pcasa-" + fingerprint + ".tmp";
    }

}

