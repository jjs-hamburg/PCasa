using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using PCasa.App.Data;

namespace PCasa.App.Services;

/// <summary>
/// Full-resolution still-photo editing, performed only by the durable manual/P0
/// scheduler worker. Original bytes remain untouched until the central Undo
/// archive is verified and the staged result passes full decoding/metadata
/// validation. RAW never enters this writer; no sidecar is retained.
/// </summary>
public static class JpegCropWriter
{
    public static void Save(string originalPath, Rect normalized, CancellationToken token)
        => Save(originalPath, [new PhotoEditStep("crop", normalized.X, normalized.Y,
            normalized.Width, normalized.Height)], token);

    /// <summary>
    /// Atomic multi-step editor commit: replay the unsaved UI history once,
    /// at full resolution, retain source format/metadata and capture Undo
    /// before replacing the original. No sidecars.
    /// </summary>
    public static void Save(string originalPath,
        IReadOnlyList<PhotoEditStep> operations, CancellationToken token,
        Action<string>? beforePublish = null, IReadOnlyList<XmpFaceRegions.Region>? confirmed = null,
        Action<ImageGeometry,string>? geometryReady = null,FaceGeometryCatalog.Snapshot? faceSnapshot=null)
        => SaveCore(originalPath, null, operations, token, beforePublish: beforePublish,confirmed:confirmed,geometryReady:geometryReady,faceSnapshot:faceSnapshot);

    // The destination name is picked outside the UI dispatcher and persisted
    // in the same durable edit recipe as the source image and the steps.
    // No overwrite: even a retried durable job must not replace an existing
    // copy or accidentally modify the source.
    // JPEG quarter-turns use EXIF orientation; the compressed image data
    // remains untouched. Stage and verify before replacing the source.
    public static void RotateGalleryImage(string originalPath, int turns, CancellationToken token,
        Action<string>? beforePublish = null,IReadOnlyList<XmpFaceRegions.Region>? confirmed=null)
    {
        turns = ((turns % 4) + 4) % 4;
        if (turns == 0) return;
        if (Path.GetExtension(originalPath).ToLowerInvariant() is not (".jpg" or ".jpeg"))
        {
            SaveCore(originalPath, null, [new PhotoEditStep("rotate", Degrees: turns * 90)],
                token, captureUndo: false, beforePublish: beforePublish,confirmed:confirmed);
            return;
        }
        using var lease = SourceFileLocks.Enter(originalPath, token);
        using var readerLease = MetadataWriteScope.RentReader();
        var reader = readerLease.Value;
        var before = reader.Read(originalPath, token);
        var target = ExifOrientation.RotateQuarterTurns(MetadataFileWriter.Orientation(before), turns);
        SetGalleryOrientation(originalPath, target, token, before);
    }

    // Absolute orientation is also safe when a durable recipe is replayed.
    public static void SetGalleryOrientation(string path, int target, CancellationToken token)
        => SetGalleryOrientation(path, target, token, null);

    internal static void SetGalleryOrientation(string path, int target,
        CancellationToken token, ImageExifData? initial)
    {
        using var lease = SourceFileLocks.Enter(path, token);
        using var readerLease = MetadataWriteScope.RentReader();
        var reader = readerLease.Value;
        var before = initial ?? reader.Read(path, token);
        if (MetadataFileWriter.Orientation(before) == target) return;
        var info = new FileInfo(path);
        var modified = info.LastWriteTimeUtc;
        var created = info.CreationTimeUtc;
        using var writerLease = MetadataWriteScope.RentWriter();
        var writer = writerLease.Value;
        writer.WriteOrientation(path, target, token);
        var verified = writer.LastVerifiedExif ?? reader.Read(path, CancellationToken.None);
        if (MetadataFileWriter.Orientation(verified) != target ||
            !ExifDateMetadata.ParseJson(before.Json).All(pair =>
                ExifDateMetadata.SameProtectedTag(pair.Key, pair.Value,
                    ExifDateMetadata.ParseJson(verified.Json)[pair.Key])))
            throw new InvalidDataException("JPEG orientation or protected dates could not be verified.");
        File.SetCreationTimeUtc(path, created);
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(path, now > modified ? now : modified.AddMilliseconds(1));
    }

    public static string GetAvailableCopyPath(string originalPath)
    {
        var source = Path.GetFullPath(originalPath);
        var directory = Path.GetDirectoryName(source)!;
        var baseName = Path.GetFileNameWithoutExtension(source);
        var extension = Path.GetExtension(source);
        var initial = Path.Combine(directory, baseName + "-Kopie" + extension);
        if (!File.Exists(initial)) return initial;
        for (var number = 2; number < 100000; number++)
        {
            var path = Path.Combine(directory,
                baseName + "-Kopie-" + number + extension);
            if (!File.Exists(path)) return path;
        }
        throw new IOException("Kein freier Dateiname für die Bildkopie.");
    }

    public static void SaveAsCopy(string originalPath, string copyPath,
        IReadOnlyList<PhotoEditStep> operations, CancellationToken token,
        Action<string>? beforePublish = null, string? existingCopyHash = null,
        IReadOnlyList<XmpFaceRegions.Region>? confirmed=null,Action<ImageGeometry,string>? geometryReady=null)
        => SaveCore(originalPath, copyPath, operations, token, beforePublish: beforePublish, existingCopyHash: existingCopyHash,confirmed:confirmed,geometryReady:geometryReady);

    // An external editor has not yet committed its result to the gallery.
    // Apply approved internal adjustments to that EXISTING isolated output,
    // reusing precisely the same full-resolution renderer, staging, format
    // encoder, metadata transfer and validated File.Replace as normal Save.
    // The central external transaction captures ONE Undo of the real
    // original when the user subsequently chooses Save; the temporary
    // workspace itself must never enter the user's Undo archive.
    internal static string EditExternalWorkspaceResult(
        string resultPath, string sessionDirectory,
        IReadOnlyList<PhotoEditStep> operations, CancellationToken token)
    {
        var result = Path.GetFullPath(resultPath);
        var workspace = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(sessionDirectory));
        if (!string.Equals(Path.GetDirectoryName(result), workspace,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Externe Bearbeitung außerhalb des isolierten Arbeitsverzeichnisses.");
        if (!EditableImageFormats.Supports(result))
            throw new NotSupportedException(
                "Das externe Ergebnisformat erlaubt keine interne Bildbearbeitung.");

        // Topaz/another editor may still hold its export open. Never replace
        // an editor-owned file: prepare the internal recipe on our private
        // copy, then submit that image to the existing external transaction.
        // The copy also prevents later external writes from undoing the
        // in-PCasa straighten/crop while Save is in progress.
        var privateDirectory = Path.Combine(workspace, ".pcasa-internal");
        Directory.CreateDirectory(privateDirectory);
        var candidate = Path.Combine(privateDirectory,
            "result" + Path.GetExtension(result).ToLowerInvariant());
        if (File.Exists(candidate))
            throw new IOException(
                "Interne Arbeitskopie ist bereits vorhanden; bitte den vorigen Auftrag abschließen.");
        try
        {
            using (var source = new FileStream(result, FileMode.Open,
                       FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var target = new FileStream(candidate, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
                source.CopyTo(target);
            token.ThrowIfCancellationRequested();
            SaveCore(candidate, null, operations, token, captureUndo: false);
            return candidate;
        }
        catch
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    // Materialize an accepted edit cursor without touching the gallery file
    // or the permanent Undo archive. The latest external checkpoint already
    // includes all preceding operations; replay only its subsequent steps.
    internal static string MaterializeWorkingImage(string original,
        string directory, string stem, IReadOnlyList<PhotoEditStep> steps,
        CancellationToken token)
    {
        var lastExternal = -1;
        for (var i = 0; i < steps.Count; i++)
            if (steps[i].Kind == "external") lastExternal = i;
        var source = lastExternal < 0 ? original : steps[lastExternal].ExternalPath
            ?? throw new InvalidDataException("External history file missing.");
        var tail = steps.Skip(lastExternal + 1).ToArray();
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, stem + Path.GetExtension(source).ToLowerInvariant());
        if (File.Exists(target)) throw new IOException("Working result already exists.");
        try
        {
            ExternalEditTransaction.CopyAtomic(source, target, false, token);
            if (tail.Length > 0) SaveCore(target, null, tail, token, captureUndo: false);
            return target;
        }
        catch
        {
            try { if (File.Exists(target)) File.Delete(target); } catch (IOException) { }
            throw;
        }
    }

    private static void SaveCore(string originalPath, string? copyPath,
        IReadOnlyList<PhotoEditStep> operations, CancellationToken token,
        bool captureUndo = true, Action<string>? beforePublish = null, string? existingCopyHash = null,
        IReadOnlyList<XmpFaceRegions.Region>? confirmed=null,Action<ImageGeometry,string>? geometryReady=null,FaceGeometryCatalog.Snapshot? faceSnapshot=null)
    {
        var extension = Path.GetExtension(originalPath);
        if (!EditableImageFormats.Supports(originalPath))
            throw new NotSupportedException(
                UiLanguage.T("Dieses Format kann nicht bearbeitet werden. RAW und Videos bleiben unverändert."));
        if (operations.Count == 0)
            throw new InvalidDataException("Keine Bildbearbeitung zu speichern.");
        var fullPath = Path.GetFullPath(originalPath);
        string? destination = copyPath is null ? null : Path.GetFullPath(copyPath);
        if (destination is not null)
        {
            // A copy is ALWAYS a sibling of the source and must use our
            // explicit -Kopie / -Kopie-2 naming scheme.
            var dir = Path.GetDirectoryName(fullPath)!;
            var stem = Path.GetFileNameWithoutExtension(fullPath) + "-Kopie";
            var suffix = Path.GetFileNameWithoutExtension(destination);
            var extra = suffix.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                ? suffix[stem.Length..] : "INVALID";
            if (!string.Equals(Path.GetDirectoryName(destination), dir,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(destination), extension,
                    StringComparison.OrdinalIgnoreCase) ||
                (extra.Length != 0 &&
                 !(extra.StartsWith("-", StringComparison.Ordinal) &&
                   int.TryParse(extra[1..], out var sequence) && sequence >= 2)))
                throw new InvalidDataException("Ungültiger Pfad für die Bildkopie.");
        }

        // One source lock and one validated temporary image for both save
        // modes. Preserve the original extension; avoid JPEG conversion.
        using var lease = SourceFileLocks.Enter(fullPath, token);
        var original = new FileInfo(fullPath);
        var originalWriteTime = original.LastWriteTimeUtc;
        var originalCreationTime = original.CreationTimeUtc;
        var staged = Path.Combine(Path.GetDirectoryName(fullPath)!,
            ".pcasa-edit-" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            token.ThrowIfCancellationRequested();
            if (destination is not null && existingCopyHash is null && File.Exists(destination))
                throw new IOException("Die Bildkopie existiert bereits: " +
                    Path.GetFileName(destination));
            EditableImageFormats.ValidateStillImage(fullPath);
            var pixels = EditableImageFormats.DecodeForEdit(fullPath);
            var geometry=new ImageGeometry(pixels.PixelWidth,pixels.PixelHeight);
            var result = PhotoEditSession.Render(pixels, operations, token,geometry:geometry);
            var width = result.PixelWidth;
            var height = result.PixelHeight;
            token.ThrowIfCancellationRequested();
            EditableImageFormats.Encode(result, staged);
            // Preserve EXIF/IPTC/XMP/GPS from the original in BOTH modes.
            // Pixels are already upright; EXIF Orientation must reset to 1.
            System.Text.Json.Nodes.JsonObject? regions=null;
            System.Text.Json.Nodes.JsonArray? regionHistory=null;
            bool verifyRegions=false;
            if(XmpFaceRegions.SupportsPath(fullPath)&&!geometry.Unknown)
            {
                using var reader=MetadataWriteScope.RentReader();
                var metadata=reader.Value.Read(fullPath,token);
                verifyRegions=XmpFaceRegions.Structure(metadata.Json) is not null||confirmed is {Count:>0};
                if(verifyRegions)
                {
                    if(XmpFaceRegions.HasMismatchedDimensions(metadata.Json))
                        metadata=reader.Value.Read(fullPath,token,includeRegionHistory:true);
                    var prepared=XmpFaceRegions.PrepareTransform(metadata.Json,geometry,width,height,confirmed);
                    regions=prepared.Regions;regionHistory=prepared.History;
                    if(regionHistory is not null)PCasaDiagnostics.WriteMessage("Image.Edit.XmpRegionArchive","Unverified source region geometry archived in XMP history: "+fullPath);
                }
            }
            CopyMetadata(fullPath, staged, width, height, token,verifyRegions?XmpFaceRegions.Command(regions):null,regionHistory is null?null:XmpFaceRegions.HistoryCommand(regionHistory));
            // The generic ExifTool -TagsFromFile/-all:all transfer does not
            // always reproduce every camera's date-group and subsecond tag
            // verbatim (and the image encoder may have supplied its own).
            // Reconcile ONLY protected date tags on the STAGED image. Never
            // loosen their equality check or touch the original before the
            // candidate is fully verified.
            ExifDateMetadata.Preserve(fullPath, staged, token);
            ExifToolKeywordWriter.PreserveImageKeywords(fullPath, staged, token);
            // Validate before the atomic original replacement. No internal
            // crop, adjustment or duplicate may rewrite camera dates.
            ExifDateMetadata.VerifyUnchanged(fullPath, staged, token);
            if(verifyRegions)
            {
                using var reader=MetadataWriteScope.RentReader();
                var actual=reader.Value.Read(staged,token,includeRegionHistory:regionHistory is not null);
                if(!XmpFaceRegions.Equivalent(regions,XmpFaceRegions.Structure(actual.Json)))
                    {
                    var difference=XmpFaceRegions.Difference(regions,XmpFaceRegions.Structure(actual.Json));
                    PCasaDiagnostics.WriteMessage("Image.Edit.XmpRegionVerification",difference??"Unknown structural difference");
                    throw new InvalidDataException("Transformed XMP regions could not be verified: "+difference);
                }
                if(regionHistory is not null&&!XmpFaceRegions.Equivalent(regionHistory,XmpFaceRegions.HistoryStructure(actual.Json)))
                    throw new InvalidDataException("Archived XMP regions could not be verified.");
            }
            geometryReady?.Invoke(geometry,staged);
            var savedDimensions = EditableImageFormats.Dimensions(staged);
            if (savedDimensions.Width != width || savedDimensions.Height != height)
                throw new InvalidDataException(
                    UiLanguage.T("Die bearbeitete Bilddatei ist nicht vollständig."));
            _ = ContentHashService.HashFile(staged,token);
            token.ThrowIfCancellationRequested();
            if (destination is not null)
            {
                // File.Move never replaces an existing file. A racing
                // process or durable retry therefore cannot destroy a copy.
                beforePublish?.Invoke(staged);
                token.ThrowIfCancellationRequested();
                try
                {
                    if (existingCopyHash is not null)
                    {
                        if (Convert.ToHexString(ContentHashService.HashFile(destination,token)) != existingCopyHash)
                            throw new IOException("Die Zieldatei wurde verändert.");
                        new UndoHistoryService(UndoOptions.Load()).CaptureBeforeSave(destination, token);
                    }
                    File.Move(staged, destination, overwrite: existingCopyHash is not null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileLockDiagnostics.ReportFailure("Image.Edit.SaveCopy.Move:" +
                        string.Join(",", operations.Select(step => step.Kind)),
                        ex, fullPath, staged, destination);
                    throw;
                }
            }
            else
            {
                // Only in-place writes need a pre-save Undo snapshot.
                if (captureUndo)
                {
                    try
                    {
                        new UndoHistoryService(UndoOptions.Load())
                            .CaptureBeforeSave(fullPath, token,faceSnapshot);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        FileLockDiagnostics.ReportFailure("Image.Edit.UndoSnapshot:" +
                            string.Join(",", operations.Select(step => step.Kind)),
                            ex, fullPath, staged);
                        throw;
                    }
                }
                beforePublish?.Invoke(staged);
                token.ThrowIfCancellationRequested();
                try
                {
                    // A durable publication already has a scheduler retry
                    // policy. Do not occupy its worker in a second retry loop.
                    if (beforePublish is not null) File.Replace(staged, fullPath, null);
                    else ReplaceWithSharingRetry(staged, fullPath, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileLockDiagnostics.ReportFailure("Image.Edit.Replace:" +
                        string.Join(",", operations.Select(step => step.Kind)),
                        ex, fullPath, staged);
                    throw;
                }
                // A successful pixel edit is a new file revision. Preserve
                // creation time, but advance modification time so OneDrive,
                // FileSystemWatcher and the packed-cache stamp can detect it.
                // The old timestamp caused a changed image to masquerade as
                // the previously cached original.
                try
                {
                    File.SetCreationTimeUtc(fullPath, originalCreationTime);
                    var now = DateTime.UtcNow;
                    File.SetLastWriteTimeUtc(fullPath, now > originalWriteTime
                        ? now : originalWriteTime.AddMilliseconds(1));
                }
                catch (IOException ex)
                { PCasaDiagnostics.Write("Image.Edit.Timestamp", ex); }
                catch (UnauthorizedAccessException ex)
                { PCasaDiagnostics.Write("Image.Edit.Timestamp", ex); }
            }
        }
        finally
        {
            try { if (File.Exists(staged)) File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // A foreground save must tolerate a short-lived Windows sharing lock
    // left by an overlapping reader (native codec, antivirus, thumbnailer).
    // Reuse the SAME fully validated staged image and the SAME Undo snapshot;
    // NEVER re-run edits or create a second durable file write. An actual
    // persistent foreign lock still fails after a bounded, cancelable wait.
    // Retain the three-argument entry point used by existing Crop callers
    // and Windows regression tests. Checked metadata commits use the same
    // implementation, with source-identity validation between retries.
    internal static void ReplaceWithSharingRetry(string staged, string original,
        CancellationToken token)
        => ReplaceWithSharingRetryCore(staged, original, token, null, null);

    internal static void ReplaceWithVerifiedSharingRetry(string staged, string original,
        CancellationToken token, long expectedSize, DateTime expectedWriteUtc)
        => ReplaceWithSharingRetryCore(staged, original, token,
            expectedSize, expectedWriteUtc);

    private static void ReplaceWithSharingRetryCore(string staged, string original,
        CancellationToken token, long? expectedSize, DateTime? expectedWriteUtc)
    {
        const int maxRetries = 16;
        for (var retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            // A foreign writer may alter the source while our validated
            // candidate waits for Windows to release a transient reader.
            // Never replace newer bytes with an obsolete candidate.
            if (expectedSize is long size && expectedWriteUtc is DateTime stamp)
            {
                var source = new FileInfo(original);
                if (source.Length != size || source.LastWriteTimeUtc != stamp)
                    throw new IOException(
                        "JPEG-Original während des Wartens auf Dateifreigabe verändert.");
            }
            try
            {
                File.Replace(staged, original, null);
                if (retry > 0)
                    PCasaDiagnostics.WriteMessage("Image.Edit.SharingRetry",
                        $"File.Replace succeeded after {retry} retry(s): {original}");
                return;
            }
            catch (IOException ex) when (
                (ex.HResult & 0xFFFF) is 32 or 33 or 1175 or 1176 or 1177 &&
                retry < maxRetries)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(400, 100 + retry * 35));
                // The scheduler owns this worker; never delay the WPF UI.
                if (token.WaitHandle.WaitOne(delay))
                    token.ThrowIfCancellationRequested();
            }
        }
    }

    private static void CopyMetadata(string original, string candidate,
        int width, int height, CancellationToken token,string? regionCommand=null,string? historyCommand=null)
    {
        var exifTool = Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
        if (string.IsNullOrWhiteSpace(exifTool))
            exifTool = Path.Combine(AppContext.BaseDirectory, "exiftool", "exiftool.exe");
        if (!File.Exists(exifTool))
            throw new FileNotFoundException(UiLanguage.T("ExifTool fehlt – Original nicht verändert."),
                exifTool);
        var start = new ProcessStartInfo(exifTool)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var value in new[]
        {
            "-overwrite_original", "-P", "-q", "-q",
            "-TagsFromFile", original, "-all:all",
            "-Orientation#=1", "-ExifImageWidth=" + width,
            "-ExifImageHeight=" + height
        })
            start.ArgumentList.Add(value);
        // History is a list: ExifTool merges copied list entries with explicit
        // assignments in the same invocation. The replacement already includes
        // every original entry, so exclude only this tag from -TagsFromFile.
        // RegionInfo contains a list as well. Never copy the superseded
        // source structure when the complete transformed structure is supplied.
        if(regionCommand is not null)start.ArgumentList.Add("--"+XmpFaceRegions.Tag);
        if(historyCommand is not null)start.ArgumentList.Add("--"+XmpFaceRegions.HistoryTag);
        start.ArgumentList.Add(candidate);
        // Keep native tag copy and explicit structured replacements in
        // separate ExifTool transactions, even though we start one process.
        // This also avoids list aggregation if a flattened source tag was
        // copied by an ExifTool version despite the structured exclusion.
        if(regionCommand is not null||historyCommand is not null)
        {
            foreach(var value in new[]{"-execute","-overwrite_original","-P","-q","-q"})
                start.ArgumentList.Add(value);
            if(regionCommand is not null)start.ArgumentList.Add(regionCommand);
            if(historyCommand is not null)start.ArgumentList.Add(historyCommand);
            start.ArgumentList.Add(candidate);
        }
        using var child = ExifToolProcessRegistry.Start(start);
        try
        {
            using var cancelled = token.Register(() =>
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            });
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            var finished = child.WaitForExit(120000);
            if (!finished)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            token.ThrowIfCancellationRequested();
            var detail = errors.GetAwaiter().GetResult().Trim();
            if (string.IsNullOrWhiteSpace(detail))
                detail = output.GetAwaiter().GetResult().Trim();
            if (!finished || child.ExitCode != 0)
                throw new IOException(
                    UiLanguage.T("ExifTool konnte die Metadaten nicht vollständig übertragen.") +
                    (string.IsNullOrWhiteSpace(detail) ? "" :
                        Environment.NewLine + detail[..Math.Min(detail.Length, 900)]));
        }
        finally { ExifToolProcessRegistry.Retire(child); }
    }
}

