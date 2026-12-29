using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly Dictionary<long, int> _galleryRotationDraft = [];
    private readonly Dictionary<long, int> _galleryRotationWriting = [];
    private DispatcherTimer? _galleryRotationTimer;
    private readonly Dictionary<string, long[]> _rotationJobImages = new(StringComparer.Ordinal);
    private const string RotationRecipeType = "gallery-rotation-v1";
    private sealed record RotationPreparation(string Path, long Size, long ModifiedTicks,
        int? TargetOrientation, string? OriginalHash, string? CandidateHash,
        FaceGeometryCatalog.Snapshot? FaceSnapshot=null);
    private sealed record RotationRecipe(long[] ImageIds, int[] Turns, RotationPreparation?[] Prepared);

    private bool CanRotateGalleryImage(long id) =>
        !_pendingEditImageIds.Contains(id) &&
        _dragPublishedImages.TryGetValue(id, out var entry) &&
        !entry.HasImportError && EditableImageFormats.Supports(entry.FileName);

    private void UpdateGalleryRotationButtons()
    {
        UpdateViewerRotationButtons();
        if (GalleryRotationButtons is null) return;
        GalleryRotationButtons.Visibility = !_viewerOpen && !FaceFileOperationsBlocked &&
            _selectedImageIds.Any(CanRotateGalleryImage)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GalleryRotateLeft_Click(object sender, RoutedEventArgs e)
        => RotateGallerySelection(-1);

    private void GalleryRotateRight_Click(object sender, RoutedEventArgs e)
        => RotateGallerySelection(1);

    private void RotateGallerySelection(int turns)
    {
        if (_viewerOpen || _shutdownStarted || _databaseMaintenancePending ||
            RejectFaceFileOperation("RotateGallery")) return;
        QueueGalleryRotation(_selectedImageIds,turns);
    }

    private bool CanRotateViewerImage()=>_viewerOpen&&!_shutdownStarted&&!_databaseMaintenancePending&&
        !_comparisonActive&&!FaceFileOperationsBlocked&&!ReviewGalleryReadOnly&&
        _externalEditReview is null&&!HasInteractiveExternalBatch&&!_externalEditLaunchPending&&
        !_cropSavePending&&!_cropActive&&!_straightenActive&&!_advancedToneActive&&
        _pendingAutomaticEdit is null&&_photoEditSession?.HasChanges!=true&&
        _viewerHasOriginal&&_viewerImageInfo is { } info&&CanRotateGalleryImage(info.Id);

    private void UpdateViewerRotationButtons()
    {
        if(ViewerRotationButtons is not null)
            ViewerRotationButtons.IsEnabled=CanRotateViewerImage();
    }

    private async void ViewerRotate_Click(object sender,RoutedEventArgs e)
    {
        if(!CanRotateViewerImage()||_viewerImageInfo is not { } info||
            sender is not System.Windows.Controls.Button {Tag:string direction})return;
        if(RejectFaceFileOperation("RotateGallery"))return;
        // A clean edit session still owns the previous original bitmap.
        // Release it before the same durable rotation operation updates it.
        _photoEditSession=null;
        QueueGalleryRotation(new[]{info.Id},direction=="Left"?-1:1);
        await FlushGalleryRotationsAsync();
    }

    private void QueueGalleryRotation(IEnumerable<long> ids,int turns)
    {
        foreach (var id in ids.Where(CanRotateGalleryImage))
        {
            var angle = (_galleryRotationDraft.GetValueOrDefault(id) + turns + 4) % 4;
            if (angle == 0) _galleryRotationDraft.Remove(id);
            else _galleryRotationDraft[id] = angle;
        }
        UpdateGalleryRotationPreview();
        if (_galleryRotationTimer is null)
        {
            _galleryRotationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _galleryRotationTimer.Tick += async (_, _) => await FlushGalleryRotationsAsync();
        }
        _galleryRotationTimer.Stop();
        if (_galleryRotationDraft.Count != 0) _galleryRotationTimer.Start();
    }

    private void UpdateGalleryRotationPreview()
    {
        var preview = new Dictionary<long, int>(_galleryRotationWriting);
        foreach (var (id, angle) in _galleryRotationDraft) preview[id] = angle;
        BrowseSurface.SetPreviewRotations(preview);
    }

    // Close and timer share one admission task. A later rotation can
    // accumulate while admission waits; never clear it with the older batch.
    private Task<bool>? _rotationAdmission;

    private async Task<bool> FlushGalleryRotationsAsync()
    {
        _galleryRotationTimer?.Stop();
        while(true)
        {
            var pending=_rotationAdmission;
            if(pending is null)
            {
                if(_galleryRotationDraft.Count==0)return true;
                pending=FlushGalleryRotationsCoreAsync();
                _rotationAdmission=pending;
            }
            bool accepted=await pending;
            if(ReferenceEquals(_rotationAdmission,pending))_rotationAdmission=null;
            if(!accepted)return false;
        }
    }

    private async Task<bool> FlushGalleryRotationsCoreAsync()
    {
        if (_galleryRotationDraft.Count == 0) return true;
        var items = _galleryRotationDraft.ToArray();
        _galleryRotationDraft.Clear();
        foreach (var (id, angle) in items)
        {
            _galleryRotationWriting[id] = angle;
            _pendingEditImageIds.Add(id);
        }
        UpdateGalleryRotationButtons();
        var key = "image:gallery-rotation:" + Guid.NewGuid().ToString("N");
        var title = SchedulerTaskView.GalleryRotationCaption;
        _rotationJobImages[key] = items.Select(item => item.Key).ToArray();
        BeginVisibleManualOperation(key, title, items.Length);
        try
        {
            var recipe = new RotationRecipe(items.Select(x => x.Key).ToArray(),
                items.Select(x => x.Value).ToArray(), new RotationPreparation?[items.Length]);
            var payload = JsonSerializer.Serialize(recipe);
            var task = await _scheduler.AdmitDurableRecipeAsync(key, RotationRecipeType, payload,
                    SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
            _ = ObserveGalleryRotationAsync(task, key, items.Select(item => item.Key).ToArray(), title);
            return true;
        }
        catch (Exception ex)
        {
            foreach (var (id, _) in items)
            {
                _galleryRotationWriting.Remove(id);
                _pendingEditImageIds.Remove(id);
                _galleryRotationDraft[id] = items.First(item => item.Key == id).Value;
            }
            UpdateGalleryRotationPreview();
            UpdateGalleryRotationButtons();
            _rotationJobImages.Remove(key);
            EndVisibleManualOperation(key);
            PCasaDiagnostics.Write("Image.GalleryRotation.Enqueue", ex);
            PcasaDialog.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private SchedulerTaskPackage BuildGalleryRotationPackage(string key, string payload)
    {
        var recipe = JsonSerializer.Deserialize<RotationRecipe>(payload)
            ?? throw new InvalidDataException("Invalid rotation recipe.");
        if (recipe.ImageIds.Length != recipe.Turns.Length ||
            recipe.ImageIds.Length != recipe.Prepared.Length)
            throw new InvalidDataException("Invalid rotation recipe length.");
        var package = new SchedulerTaskPackage(key);
        for (int i = 0; i < recipe.ImageIds.Length; i++)
        {
            int index = i;
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                var id = recipe.ImageIds[index];
                if(FaceGeometryCatalog.EarlierRegionWrite(_database,key,id) is string regionBlocker)
                    throw new DurablePackageRetryException("Warte auf vorherigen XMP-Gesichtsauftrag: "+regionBlocker,fileDependency:true);
                string path; long folderId;
                using (var db = _database.OpenConnection())
                using (var command = db.CreateCommand())
                {
                    command.CommandText = "SELECT local_path,folder_id FROM images WHERE id=$id;";
                    command.Parameters.AddWithValue("$id", id);
                    using var row = command.ExecuteReader();
                    if (!row.Read()) throw new IOException("Image no longer in catalog.");
                    path = row.GetString(0); folderId = row.GetInt64(1);
                }
                var title = SchedulerTaskView.GalleryRotationCaption;
                _scheduler.ReportProgress(key, title, index, recipe.ImageIds.Length, path);
                using var lease = SourceFileLocks.Enter(path, token);
                var before = new FileInfo(path);
                if (!before.Exists) throw new FileNotFoundException("Rotation source missing.", path);
                bool jpeg = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";
                using var reader = new ImageExifReader();
                ImageExifData? current = jpeg ? reader.Read(path, token) : null;
                string Hash(string file) => Convert.ToHexString(ContentHashService.HashFile(file,token));
                void Persist(RotationPreparation prepared)
                {
                    recipe.Prepared[index] = prepared;
                    // The immutable acceptance identity and cursor remain the
                    // same. Record the absolute target BEFORE touching pixels.
                    PersistWriteRecipe(key,recipe);
                }
                var prepared = recipe.Prepared[index];
                if (prepared is null)
                {
                    var capturedFaces=FaceGeometryCatalog.Read(_database,id);
                    var verified=capturedFaces.Fingerprint is { } sourceFingerprint&&
                        VipsFaceInference.MatchesPixelFingerprint(path,path,sourceFingerprint,token);
                    prepared = new RotationPreparation(path, before.Length, before.LastWriteTimeUtc.Ticks,
                        jpeg ? ExifOrientation.RotateQuarterTurns(MetadataFileWriter.Orientation(current!),
                            recipe.Turns[index]) : null, jpeg ? null : Hash(path), null,verified?capturedFaces:null);
                    Persist(prepared);
                }
                if (!string.Equals(prepared.Path, path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Rotation source changed after preparation.");
                bool applied = jpeg
                    ? MetadataFileWriter.Orientation(current!) == prepared.TargetOrientation
                    : prepared.CandidateHash is not null && Hash(path) == prepared.CandidateHash;
                if (!applied)
                {
                    if (before.Length != prepared.Size || before.LastWriteTimeUtc.Ticks != prepared.ModifiedTicks ||
                        !jpeg && Hash(path) != prepared.OriginalHash)
                        throw new IOException("Rotation source changed after preparation.");
                    if (jpeg && prepared.TargetOrientation is int target)
                        JpegCropWriter.SetGalleryOrientation(path, target, token, current);
                    else
                        JpegCropWriter.RotateGalleryImage(path, recipe.Turns[index], token,
                            candidate => Persist(prepared with { CandidateHash = Hash(candidate) }),prepared.FaceSnapshot?.Confirmed());
                }
                // EXIF-only rotation retains the stored XMP rectangles; the
                // catalog's upright rectangles rotate with the display instead.
                if(prepared.FaceSnapshot is { Fingerprint:not null } snapshot)
                {
                    var geometry=new ImageGeometry(1,1);
                    geometry.RotateQuarter(recipe.Turns[index]);
                    var fingerprint=VipsFaceInference.CurrentPixelFingerprint(path,token);
                    var receipt=FaceGeometryCatalog.Map(snapshot,geometry,fingerprint);
                    if(jpeg)
                    {
                        var confirmed=receipt.After.Where(f=>(f.State is 1 or 2)&&f.Name is not null)
                            .Select(f=>f.Box with{Name=f.Name!}).ToArray();
                        if(confirmed.Length>0)
                        {
                            using var writer=MetadataWriteScope.RentWriter();
                            writer.Value.WriteFaceRegions(path,[],confirmed,
                                local=>VipsFaceInference.MatchesPixelFingerprint(local,local,fingerprint,token),token);
                        }
                    }
                    FaceGeometryCatalog.Apply(_database,receipt);
                }
                // Reconcile even after a crash between replacement and the
                // package checkpoint. Never repeat a relative rotation.
                ReindexDurableImage(id, folderId, path, token);
                _scheduler.ReportProgress(key, title, index+1, recipe.ImageIds.Length, path);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task ObserveGalleryRotationAsync(Task task, string key, long[] ids, string title)
    {
        Exception? failure = null;
        try { await task; }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _rotationJobImages.Remove(key);
            foreach (var id in ids)
            {
                _galleryRotationWriting.Remove(id);
                _pendingEditImageIds.Remove(id);
                _viewerOriginalCache.Remove(id);
                _viewerOriginalLru.Remove(id);
            }
        }
        if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
        EndVisibleManualOperation(key);
        UpdateGalleryRotationPreview();
        UpdateGalleryRotationButtons();
        // The current navigation identity remains valid even while metadata
        // is loading. Do not let a pending quality read suppress a committed rotation.
        if (_viewerOpen && _viewerSequence is { } sequence &&
            _viewerCurrentIndex >= 0 && _viewerCurrentIndex < sequence.Count &&
            ids.Contains(sequence.At(_viewerCurrentIndex).ImageId))
            ShowViewerImage(keepCurrentAsPlaceholder: true, forceOriginalReload: true);
        await RefreshCommittedGalleryImagesAsync(ids);
        _ = RefreshRestoreBadgesAsync();
        if (failure is not null && failure is not OperationCanceledException)
            PcasaDialog.Show(this, failure.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }
}


