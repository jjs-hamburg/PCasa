using System.IO;

namespace PCasa.App.Services;

/// <summary>
/// A panorama uses immutable copies of multiple source images. Unlike an
/// in-place editor there is no source replacement, undo or resume/replay.
/// One dedicated flat exchange directory is shared by single-image edits,
/// panoramas and batches, but only ONE workflow may own it at a time.
/// </summary>
public sealed record PanoramaSession(
    Guid Id, long[] ImageIds, string[] Sources, string[] Inputs,
    string Directory, string[] Tags, double? Latitude, double? Longitude,
    bool IsPanorama = true, string[]? InputHashes = null);

// SourceIndex is always explicit: never associate the Nth result with the
// Nth original by filesystem enumeration order.
public sealed record ExternalBatchOutput(int SourceIndex, string Path);

public static class PanoramaTransaction
{
    public static string SessionRoot => ExternalEditTransaction.DirectoryPath;
    internal const string BatchMarker = ".pcasa-batch-session";

    // Previous releases used %LocalAppData%/PCasa/Panorama/session-GUID.
    // Abandoned copies must not accumulate after upgrading to the shared
    // flat workspace. Delete ONLY our exact legacy session names, leaving
    // any unrelated user files or folders untouched.
    public static void CleanupLegacySessions()
    {
        var legacy = Path.Combine(
            Path.GetDirectoryName(ExternalEditTransaction.DirectoryPath)!,
            "Panorama");
        if (!Directory.Exists(legacy)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(
                         legacy, "session-*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(dir);
                if (name.Length != 40 || !name.StartsWith("session-",
                        StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(name[8..], "N", out _))
                    continue;
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { PCasaDiagnostics.Write("Panorama.LegacyCleanup", ex); }
            }
            if (!Directory.EnumerateFileSystemEntries(legacy).Any())
                Directory.Delete(legacy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PCasaDiagnostics.Write("Panorama.LegacyCleanup", ex); }
    }

    public static PanoramaSession Begin(
        (long Id, string Path)[] images, string[] tags,
        double? latitude, double? longitude,
        CancellationToken token = default, Action<long, long>? progress = null,
        bool isPanorama = true, string? workspaceRoot = null)
    {
        var rawDevelopment = !isPanorama && images.Length > 0 &&
            images.All(image => RawImageSource.IsRawPath(image.Path));
        if (images.Length < (rawDevelopment ? 1 : 2)) throw new ArgumentException(
            "Für ein Panorama sind mindestens zwei Bilder erforderlich.");
        if (images.Any(image => VideoFormats.IsVideo(image.Path)))
            throw new NotSupportedException("Videos können keine Panoramabilder bilden.");
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        var directory = Path.GetFullPath(workspaceRoot ?? SessionRoot);
        if (Path.GetPathRoot(directory) == directory)
            throw new ArgumentException("Ein Laufwerksstamm ist kein Austauschverzeichnis.");
        if (images.Any(image => Path.GetFullPath(image.Path).StartsWith(
                Path.TrimEndingDirectorySeparator(directory) +
                Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Die Originale dürfen nicht im Austauschordner liegen.");
        Directory.CreateDirectory(directory);
        if (ExternalEditTransaction.FindPending() is not null ||
            File.Exists(Path.Combine(directory, BatchMarker)))
            throw new InvalidOperationException(
                "Bitte die laufende externe Bearbeitung zuerst abschließen.");
        // Before starting, discard old exports from PCasa's dedicated
        // workspace. Legacy nested session directories are not created
        // again; ownership of a custom root must first be established.
        var custom = !directory.Equals(SessionRoot,
            StringComparison.OrdinalIgnoreCase);
        var owner = Path.Combine(directory, ".pcasa-exchange-root");
        if (custom && !File.Exists(owner) &&
            Directory.EnumerateFiles(directory).Any())
            throw new IOException(
                "Das Austauschverzeichnis enthält fremde Dateien; bitte einen eigenen Ordner wählen.");
        if (!custom)
            ExternalEditTransaction.CleanupCompletedWorkspaces();
        else if (File.Exists(owner))
            foreach (var stale in Directory.EnumerateFiles(directory))
            {
                if (stale.Equals(owner, StringComparison.OrdinalIgnoreCase)) continue;
                File.Delete(stale);
            }
        if (custom) File.WriteAllText(owner, "PCasa external exchange");
        File.WriteAllText(Path.Combine(directory, BatchMarker), id.ToString("N"));
        var staged = new List<string>();
        var stagedHashes = new List<string>();
        try
        {
            var total = images.Sum(image => new FileInfo(image.Path).Length);
            long copied = 0;
            foreach (var (index, image) in images.Select((value, i) => (i, value)))
            {
                token.ThrowIfCancellationRequested();
                var original = Path.GetFullPath(image.Path);
                var input = Path.Combine(directory,
                    (index + 1).ToString("D4") + "-" + Path.GetFileName(original));
                using (SourceFileLocks.Enter(original, token))
                using (var source = new FileStream(original, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
                using (var destination = new FileStream(input, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.None))
                {
                    var baseCopied=copied;
                    var transfer=ContentHashService.Copy(source,destination,true,token,(length,count)=>
                    {
                        var current=baseCopied+length;
                        if (current == total || current % (4 * 1024 * 1024) < count)
                            progress?.Invoke(current, total);
                    });
                    copied+=transfer.Length;
                    // Temporary exchange files are consumed by another local
                    // process; close flushes the managed buffer. The durable
                    // publication path retains its own physical flush.
                    destination.Flush();
                    if (destination.Length != source.Length)
                        throw new IOException("Unvollständige Arbeitskopie.");
                    stagedHashes.Add(Convert.ToHexString(transfer.Fingerprint!));
                }
                File.SetCreationTimeUtc(input, File.GetCreationTimeUtc(original));
                File.SetLastWriteTimeUtc(input, File.GetLastWriteTimeUtc(original));
                staged.Add(input);
            }
            return new PanoramaSession(id, images.Select(x => x.Id).ToArray(),
                images.Select(x => Path.GetFullPath(x.Path)).ToArray(),
                staged.ToArray(), directory, tags, latitude, longitude,
                isPanorama, stagedHashes.ToArray());
        }
        catch
        {
            Cleanup(new PanoramaSession(id, images.Select(x => x.Id).ToArray(),
                images.Select(x => x.Path).ToArray(), staged.ToArray(),
                directory, tags, latitude, longitude, isPanorama));
            throw;
        }
    }

    // A single panorama is a new image, never an in-place edit of a
    // source. Other batch outputs retain their existing review workflow.
    public static bool CanEditSinglePanorama(PanoramaSession session, ExternalBatchOutput[] outputs,
        string? effectivePath = null)
        => session.IsPanorama && outputs.Length == 1 && outputs[0].SourceIndex == 0 &&
           EditableImageFormats.Supports(effectivePath ?? outputs[0].Path);

    // The base and accepted external checkpoints stay private even if the
    // next editor overwrites its flat working image in place. Never use a
    // camera original as the input of a follow-up panorama edit.
    internal static string ResultHistoryDirectory(PanoramaSession session)
        => Path.Combine(session.Directory, ".pcasa-internal", "history");

    internal static string CaptureResultCheckpoint(PanoramaSession session,
        string path, long length, DateTime modified, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!session.IsPanorama || session.Sources.Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid panorama checkpoint.");
        var directory = ResultHistoryDirectory(session);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "result-" + Guid.NewGuid().ToString("N") +
            Path.GetExtension(path).ToLowerInvariant());
        try
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != length || File.GetLastWriteTimeUtc(path) != modified)
                throw new IOException("Panorama result changed during capture.");
            File.Copy(path, target);
            if (new FileInfo(target).Length != length)
                throw new IOException("Unvollständige Arbeitskopie.");
            File.SetLastWriteTimeUtc(target, modified);
            return target;
        }
        catch
        {
            try { if (File.Exists(target)) File.Delete(target); } catch (IOException) { }
            throw;
        }
    }

    // Same logical batch identity, one configured flat exchange root for
    // the current editor. History remains in the original batch's private
    // directory until its existing Save Copy / Cancel decision completes.
    internal static PanoramaSession PrepareFollowup(PanoramaSession session, string basePath,
        IReadOnlyList<PhotoEditStep> steps, string? workspaceRoot, CancellationToken token)
    {
        if (!session.IsPanorama || !FolderExclusionRules.IsAtOrBelow(basePath, ResultHistoryDirectory(session)))
            throw new InvalidDataException("Invalid panorama follow-up source.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            string.IsNullOrWhiteSpace(workspaceRoot) ? SessionRoot : workspaceRoot));
        var same = directory.Equals(Path.TrimEndingDirectorySeparator(session.Directory),
            StringComparison.OrdinalIgnoreCase);
        if (Path.GetPathRoot(directory) == directory ||
            (!same && (FolderExclusionRules.IsAtOrBelow(directory, session.Directory) ||
                       FolderExclusionRules.IsAtOrBelow(session.Directory, directory))) ||
            session.Sources.Any(source => FolderExclusionRules.IsAtOrBelow(source, directory)))
            throw new IOException("Ungültiges Austauschverzeichnis.");
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, BatchMarker);
        var owner = Path.Combine(directory, ".pcasa-exchange-root");
        var custom = !directory.Equals(Path.TrimEndingDirectorySeparator(SessionRoot),
            StringComparison.OrdinalIgnoreCase);
        if (ExternalEditTransaction.FindPending() is not null)
            throw new IOException("Exchange directory is busy.");
        if (same)
        {
            if (!File.Exists(marker) || !File.ReadAllText(marker).Equals(session.Id.ToString("N"),
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("Panorama exchange ownership missing.");
        }
        else
        {
            if (File.Exists(marker) || (custom && !File.Exists(owner) &&
                    Directory.EnumerateFiles(directory).Any()))
                throw new IOException("Exchange directory is busy or contains foreign files.");
            if (custom) File.WriteAllText(owner, "PCasa external exchange");
            File.WriteAllText(marker, session.Id.ToString("N"));
        }
        var followup = session with { Directory = directory, Inputs = [], InputHashes = [] };
        try
        {
            // The private immutable result is outside top-level enumeration.
            // No old camera copies or old exports can become a false result.
            foreach (var stale in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                if (stale.Equals(marker, StringComparison.OrdinalIgnoreCase) ||
                    stale.Equals(owner, StringComparison.OrdinalIgnoreCase)) continue;
                File.Delete(stale);
            }
            var input = JpegCropWriter.MaterializeWorkingImage(basePath, directory, "photo", steps, token);
            using var stream = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.Read);
            return followup with { Inputs = [input],
                InputHashes = [Convert.ToHexString(ContentHashService.Hash(stream,token))] };
        }
        catch
        {
            if (!same) Cleanup(followup);
            throw;
        }
    }

    internal static void CleanupFollowup(PanoramaSession session, PanoramaSession followup)
    {
        if (!Path.TrimEndingDirectorySeparator(session.Directory).Equals(
                Path.TrimEndingDirectorySeparator(followup.Directory), StringComparison.OrdinalIgnoreCase))
            Cleanup(followup);
    }

    // Exactly ONE session-owned exchange directory is authoritative.
    // The output can be a newly exported file OR a staged input overwritten
    // by the external editor. A byte-for-byte unchanged staged copy is NEVER
    // an output; timestamps alone are not evidence of image changes.
    public static string? FindResult(PanoramaSession session) => FindResult(session, verifyInputs: true);

    internal static string? FindResult(PanoramaSession session, bool verifyInputs)
    {
        var results = FindPanoramaResults(session, verifyInputs);
        // A follow-up edits one existing panorama, not a new panorama batch.
        if (results.Length > 1)
            throw new InvalidDataException(
                "Mehrere Panoramaergebnisse gefunden; keine automatische Zuordnung möglich.");
        return results.Length == 1 ? results[0] : null;
    }

    public static string[] FindPanoramaResults(PanoramaSession session, bool verifyInputs = true)
    {
        if (!Directory.Exists(session.Directory)) return [];
        var inputs = session.Inputs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exports = Directory.EnumerateFiles(session.Directory)
            .Where(path => !inputs.Contains(path) &&
                EditableImageFormats.SupportsExternalResult(path) &&
                new FileInfo(path).Length > 0)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (exports.Length > 0) return exports;

        // Only a hash difference makes a same-name overwritten input valid.
        if (!verifyInputs) return [];
        return Enumerable.Range(0, session.Inputs.Length)
            .Where(index =>
                File.Exists(session.Inputs[index]) &&
                EditableImageFormats.SupportsExternalResult(session.Inputs[index]) &&
                InputWasModified(session, index))
            .Select(index => session.Inputs[index]).ToArray();
    }

    // Preserve the external editor's name. Only remove an ordinal when
    // the prefix is demonstrably one of PCasa's staged input names.
    public static string ResultStem(PanoramaSession session, string resultPath, int? sourceCount)
    {
        var stem = Path.GetFileNameWithoutExtension(resultPath);
        var matches = session.Inputs.Select(Path.GetFileNameWithoutExtension)
            .Where(input => input is not null && input.Length > 5 &&
                input[4] == '-' && input.Take(4).All(char.IsDigit) &&
                (stem.Equals(input, StringComparison.OrdinalIgnoreCase) ||
                 new[] { "-", "_", " (", "." }.Any(separator =>
                    stem.StartsWith(input + separator, StringComparison.OrdinalIgnoreCase))))
            .ToArray();
        if (matches.Length == 1) stem = stem[5..];
        if (stem.EndsWith("-Panorama", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^"-Panorama".Length];
        return stem + (sourceCount is int count ? "-" + count + "px" : "") + "-Panorama";
    }

    private static bool InputWasModified(PanoramaSession session, int index)
    {
        var hashes = session.InputHashes;
        if (hashes is null || index < 0 || index >= hashes.Length)
            return false;
        var path = session.Inputs[index];
        using var stream = new FileStream(path, FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return !Convert.ToHexString(ContentHashService.Hash(stream)).Equals(
            hashes[index], StringComparison.OrdinalIgnoreCase);
    }

    // A batch editor may change the working inputs in-place or create new
    // exports. Only outputs that can be unambiguously mapped to a source
    // filename are accepted. The user can choose exports from another folder.
    public static ExternalBatchOutput[] FindMultipleResults(PanoramaSession session)
    {
        if (session.IsPanorama)
            throw new InvalidOperationException("Panorama erwartet genau ein Ergebnis.");
        if (!Directory.Exists(session.Directory)) return [];
        var rawDevelopment = RawDevelopment.IsSession(session);
        var inputs = session.Inputs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exports = Directory.EnumerateFiles(session.Directory)
            .Where(path => !inputs.Contains(path) &&
                (EditableImageFormats.SupportsExternalResult(path) ||
                 (!rawDevelopment && RawImageSource.IsRawPath(path))) &&
                new FileInfo(path).Length > 0)
            .Select(path => new ExternalBatchOutput(
                rawDevelopment ? FindSourceIndex(session, path) : MatchSourceIndex(session, path), path))
            .Where(output => output.SourceIndex >= 0)
            .ToList();

        // Unmapped RAW exports cannot hold up independently attributable
        // results. They remain in the exchange directory; session retirement
        // uses the existing late-output recovery path for unclaimed files.
        if (rawDevelopment) return exports.ToArray(); // Never import altered RAW inputs.
        for (var index = 0; index < session.Inputs.Length; index++)
        {
            if (exports.Any(result => result.SourceIndex == index))
                continue;
            var input = session.Inputs[index];
            if (!File.Exists(input)) continue;
            if (InputWasModified(session, index))
                exports.Add(new ExternalBatchOutput(index, input));
        }
        return exports.ToArray();
    }

    public static int MatchSourceIndex(PanoramaSession session, string result)
    {
        var index = FindSourceIndex(session, result);
        if (index >= 0) return index;
        throw new InvalidDataException(
            "Das externe Ergebnis kann keinem eindeutigen Ausgangsbild zugeordnet werden: " +
            Path.GetFileName(result));
    }

    private static int FindSourceIndex(PanoramaSession session, string result)
    {
        var stem = Path.GetFileNameWithoutExtension(result);
        static bool Match(string name, string expected) =>
            name.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
            new[] { "-", "_", " (", "." }.Any(separator =>
                name.StartsWith(expected + separator, StringComparison.OrdinalIgnoreCase));

        // Local input names include a four-digit ordinal so identical
        // camera filenames from different folders remain distinguishable.
        var exactStaged = Enumerable.Range(0, session.Inputs.Length)
            .Where(i => stem.Equals(Path.GetFileNameWithoutExtension(session.Inputs[i]),
                StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exactStaged.Length == 1) return exactStaged[0];
        var exactOriginal = Enumerable.Range(0, session.Sources.Length)
            .Where(i => stem.Equals(Path.GetFileNameWithoutExtension(session.Sources[i]),
                StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exactOriginal.Length == 1) return exactOriginal[0];
        var staged = Enumerable.Range(0, session.Inputs.Length)
            .Where(i => Match(stem, Path.GetFileNameWithoutExtension(session.Inputs[i])))
            .ToArray();
        if (staged.Length == 1) return staged[0];
        var originals = Enumerable.Range(0, session.Sources.Length)
            .Where(i => Match(stem, Path.GetFileNameWithoutExtension(session.Sources[i])))
            .ToArray();
        if (originals.Length == 1) return originals[0];
        return -1;
    }

    // Autopano Giga and other panorama editors export to a user-selected
    // directory, not necessarily the process working directory. Capture only
    // the ONE result explicitly chosen by the user. Stage it locally so that
    // metadata writing and catalog import never change the external output.
    // We do not scan/watch arbitrary user folders or guess from timestamps.
    public static string StageExternalResult(PanoramaSession session,
        string selectedPath, CancellationToken token = default,
        Action<long, long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var source = Path.GetFullPath(selectedPath);
        if (session.Inputs.Concat(session.Sources).Any(path =>
                Path.GetFullPath(path).Equals(source,
                    StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                "Ein Ausgangsbild darf nicht als Panoramaergebnis übernommen werden.");
        if (!(EditableImageFormats.SupportsExternalResult(source) ||
              !session.IsPanorama && RawImageSource.IsRawPath(source)))
            throw new NotSupportedException(
                "Dieses externe Ausgabeformat kann PCasa nicht übernehmen.");
        if (!File.Exists(source))
            throw new FileNotFoundException("Panoramaergebnis nicht gefunden.", source);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        var destination = Path.Combine(session.Directory,
            "panorama-output-" + Guid.NewGuid().ToString("N") + extension);
        var sourceInfo = new FileInfo(source);
        var originalLength = sourceInfo.Length;
        var originalWriteTicks = sourceInfo.LastWriteTimeUtc.Ticks;
        if (originalLength == 0)
            throw new InvalidDataException("Panoramaergebnis ist leer.");
        try
        {
            using (SourceFileLocks.Enter(source, token))
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 1024 * 1024))
            using (var output = new FileStream(destination, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None, 1024 * 1024,
                       FileOptions.WriteThrough))
            {
                var bytes = new byte[1024 * 1024];
                long copied = 0;
                int count;
                while ((count = input.Read(bytes)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(bytes, 0, count);
                    copied += count;
                    progress?.Invoke(copied, originalLength);
                }
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            sourceInfo.Refresh();
            if (sourceInfo.Length != originalLength ||
                sourceInfo.LastWriteTimeUtc.Ticks != originalWriteTicks)
                throw new IOException(
                    "Das Panoramaprogramm schreibt noch am Ergebnis. Bitte nach Abschluss erneut auswählen.");
            if (new FileInfo(destination).Length != originalLength)
                throw new IOException("Die Panorama-Arbeitskopie ist unvollständig.");
            if (!RawImageSource.IsRawPath(destination))
                EditableImageFormats.ValidateStillImage(destination);
            File.SetLastWriteTimeUtc(destination,
                new DateTime(originalWriteTicks, DateTimeKind.Utc));
            return destination;
        }
        catch
        {
            try { if (File.Exists(destination)) File.Delete(destination); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static string Import(PanoramaSession session, string result,
        CancellationToken token = default, Action<long, long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var fullResult = Path.GetFullPath(result);
        if (!Path.GetDirectoryName(fullResult)!.Equals(session.Directory,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Panoramaergebnis liegt nicht im Sitzungsordner.");
        // A changed input is also a valid output, but an untouched input
        // must never masquerade as a panorama.
        var sourceIndex = Array.FindIndex(session.Inputs, input =>
            input.Equals(fullResult, StringComparison.OrdinalIgnoreCase));
        if (sourceIndex >= 0 && !InputWasModified(session, sourceIndex))
            throw new InvalidOperationException(
                "Unveränderte Arbeitskopie ist kein Panoramaergebnis.");
        EditableImageFormats.ValidateStillImage(fullResult);
        var externalModifiedUtc = File.GetLastWriteTimeUtc(fullResult);
        var originalCreatedUtc = File.GetCreationTimeUtc(session.Sources[0]);
        // Transfer complete capture metadata from the FIRST image. Then use
        // independent first-with-tags and first-with-GPS selections.
        ExternalResultMetadata.CopyAll(session.Sources[0], fullResult, token);
        ExifDateMetadata.Preserve(session.Sources[0], fullResult, token);
        if (session.Tags.Length > 0)
        {
            using var writer = new ExifToolKeywordWriter.Session();
            writer.Write(fullResult, session.Tags, token);
        }
        if (session.Latitude is double latitude && session.Longitude is double longitude)
        {
            using var writer = new ExifToolKeywordWriter.Session();
            writer.WriteGps(fullResult, latitude, longitude, token);
        }

        // Never overwrite an existing panorama or its source. A new output is
        // staged on the destination volume and renamed only when complete.
        var folder = Path.GetDirectoryName(session.Sources[0])!;
        var stem = Path.GetFileNameWithoutExtension(session.Sources[0]) +
            "-" + session.Inputs.Length + "px-Panorama";
        var extension = Path.GetExtension(fullResult).ToLowerInvariant();
        var temp = Path.Combine(folder, ".pcasa-panorama-" +
            Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var source = new FileStream(fullResult, FileMode.Open, FileAccess.Read,
                       FileShare.Read, 1024 * 1024))
            using (var destination = new FileStream(temp, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None, 1024 * 1024,
                       FileOptions.WriteThrough))
            {
                var buffer = new byte[1024 * 1024];
                long copied = 0;
                int count;
                while ((count = source.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    destination.Write(buffer, 0, count);
                    copied += count;
                    progress?.Invoke(copied, source.Length);
                }
                destination.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.SetCreationTimeUtc(temp, originalCreatedUtc);
            File.SetLastWriteTimeUtc(temp, externalModifiedUtc);
            var desired = Path.Combine(folder, stem + extension);
            for (var i = 0; i < 10000; i++)
            {
                var target = ExternalCopyNames.Candidate(desired, i);
                try
                {
                    File.Move(temp, target);
                    return target;
                }
                catch (IOException) when (File.Exists(target)) { }
            }
            throw new IOException("Kein freier Dateiname für das Panorama.");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }


    public static bool CanSaveMultiple(PanoramaSession session,
        IReadOnlyList<ExternalBatchOutput> results)
    {
        if (session.IsPanorama || session.Sources.Any(RawImageSource.IsRawPath) || results.Count == 0)
            return false;
        return results.Select(result => result.SourceIndex).Distinct().Count()
                == results.Count &&
            results.All(result => result.SourceIndex >= 0 &&
                result.SourceIndex < session.Sources.Length &&
                Path.GetExtension(result.Path).Equals(
                    Path.GetExtension(session.Sources[result.SourceIndex]),
                    StringComparison.OrdinalIgnoreCase));
    }

    public static string[] ImportMultiple(PanoramaSession session,
        IReadOnlyList<ExternalBatchOutput> results,
        CancellationToken token = default, Action<long, long>? progress = null,
        bool replaceOriginals = false)
    {
        if (session.IsPanorama)
            throw new InvalidOperationException("Panorama ist keine Mehrfachbearbeitung.");
        if (results.Count == 0)
            throw new InvalidOperationException("Keine Ergebnisse zur Übernahme vorhanden.");
        if (replaceOriginals && !CanSaveMultiple(session, results))
            throw new InvalidOperationException(
                "Speichern erfordert genau ein Ergebnis gleichen Formats pro Original.");

        var planned = new List<(string Temp, string Target)>();
        var published = new List<string>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long copied = 0;
        long total = results.Sum(entry => new FileInfo(entry.Path).Length);
        try
        {
            // Validate and stage every result before publishing even one
            // file. A failed batch does not modify any camera original.
            foreach (var output in results)
            {
                token.ThrowIfCancellationRequested();
                if (output.SourceIndex < 0 || output.SourceIndex >= session.Sources.Length ||
                    !Path.GetDirectoryName(Path.GetFullPath(output.Path))!.Equals(
                        session.Directory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Ungültige Ergebnis-Zuordnung.");
                var source = session.Sources[output.SourceIndex];
                var modifiedUtc = File.GetLastWriteTimeUtc(output.Path);
                var createdUtc = File.GetCreationTimeUtc(source);
                if (RawImageSource.IsRawPath(output.Path))
                    ExternalEditTransaction.ValidateExternalRawResult(output.Path, token);
                else
                    EditableImageFormats.ValidateStillImage(output.Path);
                // RAW result containers may be camera negatives. Their
                // binary payload must not be rewritten by PCasa.
                if (!RawImageSource.IsRawPath(output.Path))
                    ExternalResultMetadata.CopyAll(source, output.Path, token);
                if (!RawImageSource.IsPsdPath(output.Path))
                    ExifDateMetadata.Preserve(source, output.Path, token);

                var desired = Path.Combine(Path.GetDirectoryName(source)!,
                    Path.GetFileNameWithoutExtension(source) + Path.GetExtension(output.Path));
                var destination = replaceOriginals ? source :
                    ExternalCopyNames.NextAvailable(desired, reserved);
                reserved.Add(destination);
                var temp = Path.Combine(Path.GetDirectoryName(destination)!,
                    ".pcasa-multiedit-" + Guid.NewGuid().ToString("N") + ".tmp");
                planned.Add((temp, destination));
                using (var input = new FileStream(output.Path, FileMode.Open,
                           FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var file = new FileStream(temp, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1024 * 1024];
                    int count;
                    while ((count = input.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        file.Write(buffer, 0, count);
                        copied += count;
                        progress?.Invoke(copied, total);
                    }
                    file.Flush(flushToDisk: true);
                    if (file.Length != input.Length)
                        throw new IOException("Ein Mehrfachergebnis wurde unvollständig kopiert.");
                }
                File.SetCreationTimeUtc(temp, createdUtc);
                File.SetLastWriteTimeUtc(temp, modifiedUtc);
            }
            token.ThrowIfCancellationRequested();
            if (replaceOriginals)
            {
                // Verify *all* original bytes are still those staged at the
                // start of this session before writing even the first one.
                // Each replacement then enters the central Undo archive.
                if (session.InputHashes is not { } stamps ||
                    stamps.Length != session.Sources.Length)
                    throw new InvalidDataException("Die ursprüngliche Sitzungsidentität fehlt.");
                for (var i = 0; i < session.Sources.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(session.Sources[i]);
                    var current = Convert.ToHexString(ContentHashService.Hash(stream,token));
                    if (!current.Equals(stamps[i], StringComparison.OrdinalIgnoreCase))
                        throw new IOException(
                            "Ein Original wurde seit Beginn der externen Bearbeitung verändert.");
                }
            }
            foreach (var (temp, target) in planned)
            {
                token.ThrowIfCancellationRequested();
                if (replaceOriginals)
                {
                    using (SourceFileLocks.Enter(target, token))
                    {
                        // A partial multi-file failure never loses the earlier
                        // versions: the existing central Undo archive owns them.
                        new UndoHistoryService(UndoOptions.Load())
                            .CaptureBeforeSave(target, token);
                        File.Move(temp, target, overwrite: true);
                    }
                }
                else
                    // A collision detected after preparation is never
                    // permission to overwrite an unrelated photo.
                    File.Move(temp, target, overwrite: false);
                published.Add(target);
            }
            return published.ToArray();
        }
        catch
        {
            // Copy-only results can be removed on failure. A replaced
            // original must never be deleted here; its earlier state was
            // captured in central Undo before the replacement.
            if (!replaceOriginals)
                foreach (var path in published)
                {
                    try { File.Delete(path); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            throw;
        }
        finally
        {
            foreach (var (temp, _) in planned)
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // Once a result set is accepted, a late export is NOT disposable
    // workspace data. Preserve it outside every normal workspace cleanup.
    // Called by the durable final step, never by the result detector.
    internal static string? CleanupAcceptedBatch(PanoramaSession session,
        IReadOnlyList<RawOutputSnapshot> confirmed,IReadOnlySet<string> accepted,
        CancellationToken token)
    {
        var retained=Path.Combine(Path.GetDirectoryName(ExternalEditTransaction.DirectoryPath)!,
            "ExternalEditRecovery",session.Id.ToString("N"));
        var known=confirmed.ToDictionary(x=>x.Path,StringComparer.OrdinalIgnoreCase);
        var raw=RawDevelopment.IsSession(session);
        CleanupCore(session,file=>
        {
            token.ThrowIfCancellationRequested();
            if(!EditableImageFormats.SupportsExternalResult(file)&&!RawImageSource.IsRawPath(file))
                return true;
            var inputIndex=Array.FindIndex(session.Inputs,input=>
                string.Equals(input,file,StringComparison.OrdinalIgnoreCase));
            if(raw&&inputIndex>=0&&RawImageSource.IsRawPath(file))return true;
            using var lease=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            var info=new FileInfo(file);
            // Accepted paths were moved away. A file newly written there
            // after acceptance is also a late export, even with equal stamps.
            if(!accepted.Contains(file))
            {
                if(known.TryGetValue(file,out var skipped)&&skipped.Size==info.Length&&
                    skipped.ModifiedUtc==info.LastWriteTimeUtc)return true;
                if(inputIndex>=0&&!InputWasModified(session,inputIndex))return true;
            }
            Directory.CreateDirectory(retained);
            var target=ExternalCopyNames.NextAvailable(Path.Combine(retained,info.Name));
            ServerSideFileMover.Move(file,target,cancellationToken:token);
            PCasaDiagnostics.WriteMessage("ExternalBatch.LateOutput",$"Session={session.Id}; Retained={target}");
            return false;
        });
        return Directory.Exists(retained)&&Directory.EnumerateFiles(retained).Any()?retained:null;
    }

    public static void Cleanup(PanoramaSession session)=>CleanupCore(session,null);

    private static void CleanupCore(PanoramaSession session,Func<string,bool>? canDelete)
    {
        // A shared flat exchange root must never be deleted. Its ownership
        // marker gates other sessions until cleanup is attempted.
        if (!Directory.Exists(session.Directory)) return;
        var marker = Path.Combine(session.Directory, BatchMarker);
        if (!File.Exists(marker) ||
            !File.ReadAllText(marker).Equals(session.Id.ToString("N"),
                StringComparison.OrdinalIgnoreCase))
            return;
        foreach (var file in Directory.EnumerateFiles(session.Directory))
        {
            if (file.Equals(marker, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(file).Equals(".pcasa-exchange-root",
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if(canDelete is not null&&!canDelete(file))continue;
            try { File.Delete(file); }
            // A known disposable input may still be held by the editor.
            // Late-output retention above, in contrast, must succeed before
            // the workspace is retired and must never swallow its errors.
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var privateResults = Path.Combine(session.Directory, ".pcasa-internal");
        try { if (Directory.Exists(privateResults)) Directory.Delete(privateResults, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try { File.Delete(marker); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
