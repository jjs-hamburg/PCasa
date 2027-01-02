using System.IO;
using System.Text.Json;

namespace PCasa.App.Services;

public enum ExternalEditDecision { Cancel, SaveCopy, Save }

public sealed record ExternalEditOutputStamp(
    string Path, long Length, DateTime LastWriteUtc);

// One durable transaction for the entire PCasa process, not a folder per edit.
// BackupPath is the single working IMAGE ("photo.jpg", "video.mp4", etc.).
// It is NEVER a copy of a modified PCasa original. The source stays untouched
// until an explicit Save, which uses the existing central Undo archive.
public sealed record ExternalEditSnapshot(
    Guid Id, string OriginalPath, string BackupPath,
    string OriginalSha256, long OriginalLength,
    DateTime OriginalWriteUtc, DateTime StartedUtc,
    ExternalEditOutputStamp[] ExistingOutputs,
    ExternalEditDecision? Finalizing = null, string? FinalTarget = null)
{
    public string DirectoryPath => Path.GetDirectoryName(BackupPath)!;
    // The editor may replace BackupPath in place. This nested local copy
    // never goes to the editor or the result enumerator, and is the exact
    // input state that Before/After must display.
    public string BeforePath => BeforeSnapshotPath ?? Path.Combine(
        DirectoryPath, ".pcasa-before", Path.GetFileName(BackupPath));
    public string? ConfiguredWorkspaceRoot { get; init; }
    public string? BeforeSnapshotPath { get; init; }
    public string? InputSha256 { get; init; }
    // New AI output has no source-photo metadata or catalog derivation.
    public bool GeneratedImage { get; init; }
}

public static class ExternalEditTransaction
{
    private static readonly object Gate = new();
    private static string? _testDirectory;
    private static Guid? _currentProcessSessionId;
    private const string OwnedWorkspaceMarker = ".pcasa-owned-session";
    public static string DirectoryPath => _testDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCasa", "ExternalEdit");

    // Test isolation: never erase or create sessions in the user's real
    // %LocalAppData% when running the Windows smoke regression executable.
    public static IDisposable UseTestDirectory(string directory)
    {
        lock (Gate)
        {
            if (_testDirectory is not null)
                throw new InvalidOperationException("A test directory is already active.");
            _testDirectory = Path.GetFullPath(directory);
            return new TestDirectoryLease();
        }
    }

    private sealed class TestDirectoryLease : IDisposable
    {
        public void Dispose()
        {
            lock (Gate) _testDirectory = null;
        }
    }
    private static string SessionFile => Path.Combine(DirectoryPath, "session.json");

    /// <summary>
    /// Abandon edits from a previous PCasa process. No session archive and
    /// no post-crash recovery: only the original file must remain safe.
    /// </summary>
    public static bool RetirePreviousProcessSession()
    {
        lock (Gate)
        {
            _currentProcessSessionId = null;
            var found = File.Exists(SessionFile);
            ExternalEditSnapshot? previous = null;
            if (found)
            {
                try { previous = ReadPending(); }
                catch (Exception ex) when (ex is InvalidDataException or JsonException
                    or IOException or ArgumentException)
                { PCasaDiagnostics.Write("ExternalEdit.StaleManifest", ex); }
                File.Delete(SessionFile);
            }
            if (previous is not null) CleanupWorkspaceContents(previous.DirectoryPath);
            // Panorama/batch sessions have no durable manifest: after a
            // process restart their exchange marker is stale. Remove the
            // marker before cleaning, never on normal Activate/Save.
            foreach (var root in new[] { DirectoryPath }.Concat(KnownCustomRoots()))
            {
                var marker = Path.Combine(root, PanoramaTransaction.BatchMarker);
                if (File.Exists(marker)) File.Delete(marker);
            }
            CleanupCompletedWorkspaces();
            TryCleanupFolder(HistoryRoot);
            PanoramaTransaction.CleanupLegacySessions();
            // Prior alphas archived inert GUID manifests outside ExternalEdit.
            // These have no purpose once crash recovery is intentionally gone.
            var retired = Path.Combine(Path.GetDirectoryName(DirectoryPath)!,
                "ExternalEditRetired");
            if (Directory.Exists(retired)) TryCleanupFolder(retired);
            return found;
        }
    }

    /// <summary>
    /// The Taskmanager must show only an edit created in THIS process.
    /// A historic session.json on disk is never proof of a live task.
    /// </summary>
    public static ExternalEditSnapshot? FindCurrentProcessSession()
    {
        lock (Gate)
        {
            if (_currentProcessSessionId is not Guid id) return null;
            var pending = ReadPending();
            return pending?.Id == id ? pending : null;
        }
    }

    private static string Hash(string path)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(ContentHashService.Hash(input));
    }

    private static ExternalEditSnapshot? ReadPending()
    {
        if (!File.Exists(SessionFile)) return null;
        var pending = JsonSerializer.Deserialize<ExternalEditSnapshot>(
            File.ReadAllText(SessionFile))
            ?? throw new InvalidDataException("ExternalEdit: session.json ist ungültig.");
        // Accept legacy nested manifests solely for stale-file cleanup.
        // New sessions always use their configured root directly.
        var root = pending.ConfiguredWorkspaceRoot is { Length: > 0 } chosen
            ? Path.GetFullPath(chosen) : Path.GetFullPath(DirectoryPath);
        var flat = Path.GetFullPath(pending.DirectoryPath).Equals(root,
            StringComparison.OrdinalIgnoreCase);
        var isolated = Path.GetFullPath(
                Path.GetDirectoryName(pending.DirectoryPath) ?? string.Empty).Equals(
                root, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(pending.DirectoryPath).Equals(
                "session-" + pending.Id.ToString("N"), StringComparison.OrdinalIgnoreCase);
        if (pending.Id == Guid.Empty || !(flat || isolated) ||
            !Path.GetFileName(pending.BackupPath).StartsWith(
                VideoFormats.IsVideo(pending.OriginalPath) ? "video." : "photo.",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ExternalEdit: ungültiger Sitzungsstatus.");
        return pending;
    }

    public static ExternalEditSnapshot? FindPending(string? original = null)
    {
        lock (Gate)
        {
            var session = ReadPending();
            return session is not null &&
                (original is null || Path.GetFullPath(original).Equals(
                    session.OriginalPath, StringComparison.OrdinalIgnoreCase))
                ? session : null;
        }
    }

    private static void WritePending(ExternalEditSnapshot session)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporary = SessionFile + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(session));
            File.Move(temporary, SessionFile, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }


    // A configured custom exchange directory may also contain unrelated
    // subdirectories; remove only top-level exports and PCasa-owned folders.
    // An unmarked custom directory with existing loose files is rejected
    // rather than silently deleting user data.
    private const string FlatExchangeMarker = ".pcasa-exchange-root";

    private static bool IsCustomRoot(string root)
        => !Path.GetFullPath(root).Equals(
            Path.GetFullPath(DirectoryPath), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> KnownCustomRoots()
        => ExternalEditorSettings.Load().Programs
            .Select(p => p.ExchangeDirectory)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(root => File.Exists(Path.Combine(root, FlatExchangeMarker)));

    private static void CleanupWorkspaceContents(string root)
    {
        if (!Directory.Exists(root) ||
            File.Exists(Path.Combine(root, PanoramaTransaction.BatchMarker)))
            return;
        var defaultRoot = !IsCustomRoot(root);
        foreach (var file in Directory.EnumerateFiles(root))
        {
            var name = Path.GetFileName(file);
            if (defaultRoot && name.Equals("session.json",
                    StringComparison.OrdinalIgnoreCase) && File.Exists(SessionFile))
                continue;
            if (name.Equals(FlatExchangeMarker, StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { PCasaDiagnostics.Write("ExternalEdit.CleanupFile", ex); }
        }
        var before = Path.Combine(root, ".pcasa-before");
        if (Directory.Exists(before)) TryCleanupFolder(before);
        var internalCopy = Path.Combine(root, ".pcasa-internal");
        if (Directory.Exists(internalCopy)) TryCleanupFolder(internalCopy);
        foreach (var folder in Directory.EnumerateDirectories(root, "session-*"))
        {
            var name = Path.GetFileName(folder);
            if (!Guid.TryParseExact(name["session-".Length..], "N", out _))
                continue;
            if (defaultRoot || File.Exists(Path.Combine(folder, OwnedWorkspaceMarker)))
                TryCleanupFolder(folder);
        }
    }

    private static int RemainingFiles(string root)
    {
        if (!Directory.Exists(root)) return 0;
        var files = Directory.EnumerateFiles(root).Count(file =>
            Path.GetFileName(file) is not
                ("session.json" or FlatExchangeMarker));
        var before = Directory.Exists(Path.Combine(root, ".pcasa-before")) ? 1 : 0;
        if (Directory.Exists(Path.Combine(root, ".pcasa-internal"))) before++;
        var sessions = Directory.EnumerateDirectories(root, "session-*")
            .Count(dir => Guid.TryParseExact(
                Path.GetFileName(dir)["session-".Length..], "N", out _));
        return files + before + sessions;
    }

    public static int PendingCleanupCount()
    {
        lock (Gate)
        {
            var active = ReadPending();
            return new[] { DirectoryPath }.Concat(KnownCustomRoots())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(root => active is null || !root.Equals(
                    active.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                .Sum(RemainingFiles);
        }
    }

    public static int CleanupCompletedWorkspaces()
    {
        lock (Gate)
        {
            var active = ReadPending();
            foreach (var root in new[] { DirectoryPath }.Concat(KnownCustomRoots())
                .Distinct(StringComparer.OrdinalIgnoreCase))
                if ((active is null || !root.Equals(
                    active.DirectoryPath, StringComparison.OrdinalIgnoreCase)) &&
                    !File.Exists(Path.Combine(root, PanoramaTransaction.BatchMarker)))
                    CleanupWorkspaceContents(root);
            return PendingCleanupCount();
        }
    }

    private static void TryCleanupFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PCasaDiagnostics.Write("ExternalEdit.CleanupPending", ex); }
    }

    // Only a journaled accepted job calls this after verifying its published
    // candidate hash. Never clean another active editor's workspace.
    internal static void FinishPublished(ExternalEditSnapshot requested)
    {
        lock (Gate)
        {
            var active = ReadPending();
            if (active is not null && active.Id == requested.Id)
                Finish(active);
        }
    }

    private static void Finish(ExternalEditSnapshot session)
    {
        File.Delete(SessionFile);
        if (_currentProcessSessionId == session.Id) _currentProcessSessionId = null;
        CleanupWorkspaceContents(session.DirectoryPath);
        TryCleanupFolder(HistoryDirectory(session));
        CleanupCompletedWorkspaces();
    }

    public static ExternalEditSnapshot Begin(string original, CancellationToken token = default,
        Action<long, long>? progress = null, string? workspaceRoot = null,
        IReadOnlyList<PhotoEditStep>? initialSteps = null)
    {
        var path = Path.GetFullPath(original);
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(SessionFile) ||
                File.Exists(Path.Combine(DirectoryPath,
                    PanoramaTransaction.BatchMarker)))
                throw new InvalidOperationException(
                    UiLanguage.T("Bitte die laufende externe Bearbeitung zuerst abschließen."));
            Directory.CreateDirectory(DirectoryPath);
            var root = string.IsNullOrWhiteSpace(workspaceRoot)
                ? DirectoryPath : Path.GetFullPath(workspaceRoot);
            if (root.Length == 0 || Path.GetPathRoot(root) == root)
                throw new ArgumentException("Ein Laufwerksstamm ist kein Austauschverzeichnis.");
            if (path.StartsWith(Path.GetFullPath(root).TrimEnd(
                    Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Das Original liegt im Austauschverzeichnis.");
            Directory.CreateDirectory(root);
            if (File.Exists(Path.Combine(root, PanoramaTransaction.BatchMarker)))
                throw new InvalidOperationException(
                    UiLanguage.T("Bitte die laufende externe Bearbeitung zuerst abschließen."));
            var marker = Path.Combine(root, FlatExchangeMarker);
            if (IsCustomRoot(root) && !File.Exists(marker) &&
                Directory.EnumerateFiles(root).Any())
                throw new IOException(
                    "Das Austauschverzeichnis enthält fremde Dateien; bitte einen eigenen Ordner wählen.");
            // Before every launch purge all old outputs; locked stale files
            // prevent reuse of photo.jpg rather than corrupting an edit.
            CleanupWorkspaceContents(root);
            if (RemainingFiles(root) != 0)
                throw new InvalidOperationException(
                    "Alte Austauschdateien sind gesperrt. Bitte das externe Programm schließen.");
            if (IsCustomRoot(root)) File.WriteAllText(marker, "PCasa external exchange");
            var id = Guid.NewGuid();
            var inputName = (VideoFormats.IsVideo(path) ? "video" : "photo") +
                Path.GetExtension(path).ToLowerInvariant();
            var work = Path.Combine(root, inputName);
            var beforePath = Path.Combine(root, ".pcasa-before", inputName);
            try
            {
                using (SourceFileLocks.Enter(path, token))
                {
                    var before = new FileInfo(path);
                    if (!before.Exists)
                        throw new FileNotFoundException(
                            UiLanguage.T("Originalbild nicht gefunden."), path);
                    var originalLength = before.Length;
                    var originalWrite = before.LastWriteTimeUtc;
                    string checksum;
                    using (var reader = new FileStream(path, FileMode.Open,
                               FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
                    using (var output = new FileStream(work, FileMode.CreateNew,
                               FileAccess.Write, FileShare.None, 1024 * 1024,
                               FileOptions.None))
                    {
                        var transfer=ContentHashService.Copy(reader,output,true,token,(copied,count)=>
                        {
                            if (copied == originalLength || copied % (4 * 1024 * 1024) < count)
                                progress?.Invoke(copied, originalLength);
                        });
                        // This is a disposable exchange copy, not publication
                        // of a user original or an accepted durable result.
                        output.Flush();
                        if (transfer.Length != originalLength)
                            throw new IOException(UiLanguage.T(
                                "Das Original wurde während der Sicherung verändert."));
                        checksum = Convert.ToHexString(transfer.Fingerprint!);
                    }
                    if (new FileInfo(path).LastWriteTimeUtc != originalWrite ||
                        new FileInfo(path).Length != originalLength)
                        throw new IOException(UiLanguage.T(
                            "Das Original wurde während der Sicherung verändert."));
                    // Preserve the exact handed-off bytes before the external
                    // editor can overwrite photo.jpg IN PLACE. Keep this
                    // immutable reference below a nested folder, never among
                    // top-level export candidates. The NAS original is read
                    // only once; this duplicate is entirely local.
                    // The video editor has its own review window and no
                    // still-image before/after control. Do NOT duplicate huge
                    // multi-gigabyte video files for a comparison they cannot
                    // display.
                    if (!VideoFormats.IsVideo(work))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(beforePath)!);
                        File.Copy(work, beforePath);
                        // File.Copy reports I/O failures. The source is our private local
                        // working file, not a second read of the NAS original.
                        if (new FileInfo(beforePath).Length != originalLength)
                            throw new IOException(
                                "Die Vergleichssicherung stimmt nicht mit der Übergabedatei überein.");
                    }
                    // A broken source is rejected before launching an editor.
                    if (!VideoFormats.IsVideo(work) &&
                        !RawImageSource.IsRawPath(work))
                        EditableImageFormats.ValidateStillImage(work);
                    // RAW is staged byte-for-byte; no pixel converter may
                    // process or rewrite the original or working input.
                    // Materialize only on the isolated working file, never the gallery original.
                    // BeforePath remains the exact original for later Undo and comparison.
                    string? inputHash = null;
                    if (initialSteps is { Count: > 0 })
                    {
                        var prepared = JpegCropWriter.MaterializeWorkingImage(beforePath,
                            Path.GetDirectoryName(beforePath)!, "prepared", initialSteps, token);
                        File.Move(prepared, work, overwrite: true);
                        inputHash = Hash(work);
                    }
                    var session = new ExternalEditSnapshot(id, path,
                        work, checksum, originalLength, originalWrite,
                        DateTime.UtcNow, [])
                    {
                        ConfiguredWorkspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot)
                            ? null : root,
                        InputSha256 = inputHash
                    };
                    WritePending(session);
                    _currentProcessSessionId = session.Id;
                    return session;
                }
            }
            catch
            {
                // A published manifest means recovery must be possible.
                if (!File.Exists(SessionFile))
                    CleanupWorkspaceContents(root);
                throw;
            }
        }
    }

    private static string HistoryRoot => Path.Combine(DirectoryPath, ".pcasa-history");
    private static string HistoryDirectory(ExternalEditSnapshot session)
        => Path.Combine(HistoryRoot, session.Id.ToString("N"));

    internal static void TryRemoveHistoryFile(string path)
    {
        if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(HistoryRoot) +
                Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { PCasaDiagnostics.Write("ExternalEdit.HistoryCleanup", ex); }
    }

    internal static string CaptureHistoryResult(ExternalEditSnapshot session, string result,
        long length, DateTime modified, CancellationToken token = default)
    {
        lock (Gate)
        {
            CheckIdentity(session);
            var directory = HistoryDirectory(session);
            Directory.CreateDirectory(directory);
            var snapshot = Path.Combine(directory, "edit-" + Guid.NewGuid().ToString("N") +
                Path.GetExtension(result).ToLowerInvariant());
            try
            {
                using var source = File.Open(result, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (source.Length != length || File.GetLastWriteTimeUtc(result) != modified)
                    throw new IOException("External result changed during capture.");
                CopyAtomic(result, snapshot, false, token, modifiedUtc: modified);
                if (new FileInfo(snapshot).Length != length || File.GetLastWriteTimeUtc(result) != modified)
                    throw new IOException("External result changed during capture.");
                return snapshot;
            }
            catch { TryRemoveHistoryFile(snapshot); throw; }
        }
    }

    // One original identity throughout the session. Keep immutable history in
    // PCasa-owned local storage, independent of each configured exchange root.
    // A new external launch never commits or archives the original.
    internal static ExternalEditSnapshot PrepareNextInput(ExternalEditSnapshot requested,
        IReadOnlyList<PhotoEditStep> steps, string? workspaceRoot, CancellationToken token)
    {
        lock (Gate)
        {
            CheckIdentity(requested);
            var session = ReadPending()!;
            if (session.Finalizing is not null) throw new InvalidOperationException("External save already accepted.");
            var history = HistoryDirectory(session);
            Directory.CreateDirectory(history);
            var original = Path.Combine(history, "original" + Path.GetExtension(session.OriginalPath));
            if (!File.Exists(original)) File.Copy(session.BeforePath, original);
            if (new FileInfo(original).Length != session.OriginalLength)
                throw new IOException("External original snapshot changed.");
            var prepared = JpegCropWriter.MaterializeWorkingImage(original, history,
                "input-" + Guid.NewGuid().ToString("N"), steps, token);
            try
            {
                var root = string.IsNullOrWhiteSpace(workspaceRoot) ? DirectoryPath : Path.GetFullPath(workspaceRoot);
                if (Path.GetPathRoot(root) == root || session.OriginalPath.StartsWith(
                    root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Invalid exchange root.");
                Directory.CreateDirectory(root);
                var marker = Path.Combine(root, FlatExchangeMarker);
                if (File.Exists(Path.Combine(root, PanoramaTransaction.BatchMarker)) ||
                    (IsCustomRoot(root) && !File.Exists(marker) && Directory.EnumerateFiles(root).Any()))
                    throw new IOException("Exchange directory is not available.");
                // Persist the stable original path BEFORE deleting an earlier
                // exchange directory. The full history is safe even if an
                // external process still locks its old input or output.
                session = session with { BeforeSnapshotPath = original };
                WritePending(session);
                CleanupWorkspaceContents(root);
                if (RemainingFiles(root) != 0) throw new IOException("Exchange files are locked.");
                if (IsCustomRoot(root)) File.WriteAllText(marker, "PCasa external exchange");
                var work = Path.Combine(root, "photo" + Path.GetExtension(prepared));
                // A prepared image is private and disposable. Move it into
                // the chosen exchange folder instead of copying it again.
                token.ThrowIfCancellationRequested();
                File.Move(prepared, work);
                var next = session with { BackupPath = work,
                    InputSha256 = Hash(work), ConfiguredWorkspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : root };
                WritePending(next);
                if (!string.Equals(root, session.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                    CleanupWorkspaceContents(session.DirectoryPath);
                return next;
            }
            finally { TryRemoveHistoryFile(prepared); }
        }
    }

    public static bool OriginalChanged(ExternalEditSnapshot session)
        => !File.Exists(session.OriginalPath) ||
           new FileInfo(session.OriginalPath).Length != session.OriginalLength ||
           Hash(session.OriginalPath) != session.OriginalSha256;

    public static string? DetectResult(ExternalEditSnapshot session)
    {
        lock (Gate)
        {
            CheckIdentity(session);
            var candidates = Directory.EnumerateFiles(session.DirectoryPath)
                .Where(path => !path.Equals(SessionFile,
                    StringComparison.OrdinalIgnoreCase) &&
                    !path.Equals(session.BackupPath,
                        StringComparison.OrdinalIgnoreCase) &&
                    (VideoFormats.IsVideo(session.OriginalPath)
                        ? VideoFormats.IsVideo(path)
                        : EditableImageFormats.SupportsExternalResult(path) ||
                          RawImageSource.IsRawPath(path)))
                .Where(path => new FileInfo(path).Length > 0)
                .ToArray();
            if (candidates.Length > 1)
                throw new InvalidDataException(UiLanguage.T(
                    "Mehrere externe Ergebnisse gefunden; keine automatische Zuordnung möglich."));
            if (candidates.Length == 1) return candidates[0];
            if (!File.Exists(session.BackupPath))
                throw new FileNotFoundException("ExternalEdit: Arbeitsdatei fehlt.",
                    session.BackupPath);
            return Hash(session.BackupPath) == (session.InputSha256 ?? session.OriginalSha256)
                ? null : session.BackupPath;
        }
    }

    private static void CheckIdentity(ExternalEditSnapshot session)
    {
        var active = ReadPending();
        if (active is null || active.Id != session.Id ||
            !active.OriginalPath.Equals(session.OriginalPath,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Die externe Sitzung stimmt nicht mit dem gespeicherten Status überein.");
    }

    // Never trust a RAW filename alone. ExifTool reads the container bytes,
    // not the suffix; this rejects a JPEG renamed to .ARW before an atomic
    // replacement could destroy the original camera negative.
    internal static void ValidateExternalRawResult(string path,
        CancellationToken token)
    {
        using var reader = new ImageExifReader();
        var exif = reader.Read(path, token);
        using var json = JsonDocument.Parse(exif.Json);
        var entry = json.RootElement;
        if (entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() == 1)
            entry = entry[0];
        if (entry.ValueKind != JsonValueKind.Object ||
            !(entry.TryGetProperty("File:FileType", out var type) ||
              entry.TryGetProperty("FileType", out type)) ||
            type.ValueKind != JsonValueKind.String ||
            type.GetString() is not { } actual ||
            !SupportedRawFileTypes.Contains(actual))
            throw new InvalidDataException(
                "Das externe RAW-Ergebnis ist kein erkanntes RAW-Format.");
    }

    private static readonly HashSet<string> SupportedRawFileTypes =
        new(StringComparer.OrdinalIgnoreCase)
        { "ARW", "NEF", "NRW", "CR2", "CR3", "DNG",
          "RAF", "RW2", "ORF", "PEF", "SRW", "CRW" };

    public static bool FormatDiffers(string original,string result)
        => !Path.GetExtension(original).Equals(Path.GetExtension(result),StringComparison.OrdinalIgnoreCase);

    // Ordinary still images can be rendered into the original container.
    // RAW, video and layered PSD must never be flattened by conversion.
    public static bool RequiresNewFile(string original, string result)
        => FormatDiffers(original,result) &&
            !(EditableImageFormats.Supports(original)&&EditableImageFormats.Supports(result));

    internal static string PrepareSaveFormat(ExternalEditSnapshot session,string source,
        ExternalEditDecision decision,CancellationToken token,bool sourceFormatCopy=false)
    {
        if((decision!=ExternalEditDecision.Save&&!sourceFormatCopy)||session.GeneratedImage||!FormatDiffers(session.OriginalPath,source))return source;
        if(RequiresNewFile(session.OriginalPath,source))
            throw new NotSupportedException(UiLanguage.T("Anderes Ausgabeformat: bitte 'Als Kopie speichern' wählen."));
        EditableImageFormats.ValidateStillImage(session.OriginalPath);
        EditableImageFormats.ValidateStillImage(source);
        var directory=Path.Combine(session.DirectoryPath,".pcasa-internal");
        Directory.CreateDirectory(directory);
        var target=Path.Combine(directory,"result"+Path.GetExtension(session.OriginalPath).ToLowerInvariant());
        if(session.Finalizing is not null)
        {
            if(!File.Exists(target))throw new IOException("Accepted converted result is missing.");
            return target;
        }
        if(File.Exists(target))File.Delete(target);
        var modified=File.GetLastWriteTimeUtc(source);
        try
        {
            token.ThrowIfCancellationRequested();
            // The decoder applies the result orientation, then the encoder
            // writes actual bytes of the source container (never just a suffix).
            EditableImageFormats.Encode(EditableImageFormats.DecodeForEdit(source),target);
            token.ThrowIfCancellationRequested();
            File.SetLastWriteTimeUtc(target,modified);
            return target;
        }
        catch{if(File.Exists(target))File.Delete(target);throw;}
    }

    private static string UniqueCopyDestination(string source, string original)
    {
        var desired = Path.Combine(Path.GetDirectoryName(original)!,
            Path.GetFileNameWithoutExtension(original) + Path.GetExtension(source));
        return ExternalCopyNames.NextAvailable(desired, requireCopySuffix: true);
    }

    internal static void CopyAtomic(string source, string target,
        bool replace, CancellationToken token,
        Action<long, long>? progress = null,
        DateTime? creationUtc = null, DateTime? modifiedUtc = null)
    {
        // Stage on the TARGET volume, then rename. A crashed copy never
        // writes half an image directly over a photo (also over SMB).
        var temp = Path.Combine(Path.GetDirectoryName(target)!,
            ".pcasa-external-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var input = File.Open(source, FileMode.Open,
                       FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(temp, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                var size = input.Length;
                var bytes = new byte[1024 * 1024];
                long copied = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var count = input.Read(bytes, 0, bytes.Length);
                    if (count == 0) break;
                    output.Write(bytes, 0, count);
                    copied += count;
                    if (copied == size || copied % (4 * 1024 * 1024) < count)
                        progress?.Invoke(copied, size);
                }
                output.Flush(true);
                if (output.Length != input.Length)
                    throw new IOException(UiLanguage.T("Kopie ist unvollständig."));
            }
            token.ThrowIfCancellationRequested();
            // Apply dates to the staged file BEFORE the atomic publication.
            // The result's editing timestamp was captured before ExifTool
            // touched its metadata, and Windows creation follows the source.
            if (creationUtc is DateTime created)
                File.SetCreationTimeUtc(temp, created);
            if (modifiedUtc is DateTime modified)
                File.SetLastWriteTimeUtc(temp, modified);
            try { File.Move(temp, target, overwrite: replace); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FileLockDiagnostics.ReportFailure(replace
                    ? "ExternalEdit.Replace" : "ExternalEdit.SaveCopy",
                    ex, source, target, temp);
                throw;
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Copy the exact accepted result to a private, durable job directory
    // before relinquishing the interactive exchange. No NAS write is done here.
    internal static ExternalEditSnapshot ClaimAcceptedResult(ExternalEditSnapshot session,
        string result,long length,DateTime modified,string key)
    {
        lock(Gate)
        {
            CheckIdentity(session);
            return ClaimIndependentResult(session,result,length,modified,key);
        }
    }

    internal static ExternalEditSnapshot ClaimIndependentResult(ExternalEditSnapshot session,
        string result,long length,DateTime modified,string key)
    {
            var id=key[(key.LastIndexOf(':')+1)..];
            if(!Guid.TryParseExact(id,"N",out _))throw new InvalidDataException("Invalid external write identity.");
            var directory=Path.Combine(Path.GetDirectoryName(DirectoryPath)!,"ExternalEditRecovery","single-job-"+id);
            if(Directory.Exists(directory))throw new IOException("External write directory already exists.");
            Directory.CreateDirectory(directory);
            var claimed=Path.Combine(directory,"result"+Path.GetExtension(result).ToLowerInvariant());
            try
            {
                using var input=File.Open(result,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(input.Length!=length||File.GetLastWriteTimeUtc(result)!=modified)
                    throw new IOException("External result changed before admission.");
                FolderTreeCopyService.CopyVerifiedFile(result,claimed,key,CancellationToken.None);
                return session with {BackupPath=claimed,BeforeSnapshotPath=null,ConfiguredWorkspaceRoot=null};
            }
            catch
            {
                TryCleanupFolder(directory);
                throw;
            }
    }

    internal static void CleanupAcceptedResult(ExternalEditSnapshot session)
    {
        var parent=Path.Combine(Path.GetDirectoryName(DirectoryPath)!,"ExternalEditRecovery");
        var directory=Path.GetFullPath(session.DirectoryPath);
        var name=Path.GetFileName(directory);
        const string prefix="single-job-";
        if(!string.Equals(Path.GetDirectoryName(directory),parent,StringComparison.OrdinalIgnoreCase)||
            !name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)||
            !Guid.TryParseExact(name[prefix.Length..],"N",out _))
            throw new InvalidDataException("Invalid independent external write directory.");
        TryCleanupFolder(directory);
    }

    internal static string? CommitAcceptedResult(ExternalEditSnapshot session,string result,
        ExternalEditDecision decision,CancellationToken token,Action<long,long>? progress,
        Action<string,string> beforePublish,string? chosenTarget,string? existingTargetHash)
        => CommitCore(session,result,decision,token,progress,null,beforePublish,chosenTarget,
            existingTargetHash,_=>{},CleanupAcceptedResult);

    public static string? Commit(ExternalEditSnapshot requested, string? result,
        ExternalEditDecision decision, CancellationToken token = default,
        Action<long, long>? progress = null, UndoOptions? undoOptions = null,
        Action<string, string>? beforePublish = null, string? chosenTarget = null,
        string? existingTargetHash = null)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            CheckIdentity(requested);
            return CommitCore(ReadPending()!,result,decision,token,progress,undoOptions,
                beforePublish,chosenTarget,existingTargetHash,WritePending,Finish);
        }
    }

    // The publication logic is shared by the legacy interactive transaction
    // and independently admitted jobs. The latter never take the global
    // exchange Gate during original-file I/O.
    private static string? CommitCore(ExternalEditSnapshot session,string? result,
        ExternalEditDecision decision,CancellationToken token,Action<long,long>? progress,
        UndoOptions? undoOptions,Action<string,string>? beforePublish,string? chosenTarget,
        string? existingTargetHash,Action<ExternalEditSnapshot> persistFinalizing,
        Action<ExternalEditSnapshot> finish)
    {
            token.ThrowIfCancellationRequested();
            // Cancel retires the workspace, not an original-file transaction.
            // The caller must first stop any accepted writer at its safe
            // boundary. Never restore, remove or hash a published original
            // merely to decide whether the local workspace may be discarded.
            if (decision == ExternalEditDecision.Cancel)
            {
                finish(session);
                return null;
            }
            if (session.Finalizing is { } choice && choice != decision &&
                !(choice == ExternalEditDecision.SaveCopy &&
                  decision == ExternalEditDecision.Save))
                throw new InvalidOperationException(
                    "Die externe Bearbeitung wird bereits abgeschlossen.");

            var source = session.FinalTarget is null
                ? result : result ?? DetectResult(session);
            if (source is null || !File.Exists(source))
                throw new FileNotFoundException(UiLanguage.T(
                    "Das externe Programm hat kein Ergebnis gespeichert."), source);
            source = Path.GetFullPath(source);
            var originalCreatedUtc = session.GeneratedImage ? DateTime.UtcNow : File.GetCreationTimeUtc(session.OriginalPath);
            if(session.GeneratedImage && (decision != ExternalEditDecision.SaveCopy || string.IsNullOrWhiteSpace(chosenTarget)))
                throw new InvalidOperationException("Neues Bild benötigt einen eigenen Dateinamen.");
            // A layered PSD exported from a JPEG is always a NEW photo. Never
            // replace the JPEG, even if the user clicked ordinary Save.
            if (decision == ExternalEditDecision.Save &&
                RequiresNewFile(session.OriginalPath, source))
                throw new NotSupportedException(UiLanguage.T(
                    "Anderes Ausgabeformat: bitte 'Als Kopie speichern' wählen."));
            var resultDirectory = Path.GetDirectoryName(source)!;
            var ownedInternalCopy = Path.Combine(session.DirectoryPath,
                ".pcasa-internal");
            var privateResult = resultDirectory.Equals(ownedInternalCopy,
                    StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileNameWithoutExtension(source).Equals(
                    "result", StringComparison.OrdinalIgnoreCase);
            if (!resultDirectory.Equals(session.DirectoryPath,
                    StringComparison.OrdinalIgnoreCase) && !privateResult)
                throw new InvalidOperationException(
                    "ExternalEdit: Ergebnis liegt nicht im Arbeitsverzeichnis.");
            if (!session.GeneratedImage && VideoFormats.IsVideo(session.OriginalPath)
                    ? !VideoFormats.IsVideo(source)
                    : !EditableImageFormats.SupportsExternalResult(source) &&
                      !(RawImageSource.IsRawPath(session.OriginalPath) &&
                        RawImageSource.IsRawPath(source)))
                throw new NotSupportedException(UiLanguage.T(
                    "Dieses Format kann nicht bearbeitet werden. RAW und Videos bleiben unverändert."));
            if (new FileInfo(source).Length == 0)
                throw new InvalidDataException(UiLanguage.T("Das externe Ergebnis ist leer."));
            if (RawImageSource.IsRawPath(source))
            {
                // A native RAW may be replaced ONLY by an externally
                // produced, readable RAW; never accept a renamed JPG.
                ValidateExternalRawResult(source, token);
            }
            else if (!VideoFormats.IsVideo(source))
                EditableImageFormats.ValidateStillImage(source);

            using (session.GeneratedImage ? null : SourceFileLocks.Enter(session.OriginalPath, token))
            {
                source=PrepareSaveFormat(session,source,decision,token);

                if (!session.GeneratedImage && !VideoFormats.IsVideo(source))
                {
                    // Only an unaccepted private candidate may be repaired.
                    // Keep the accepted candidate unchanged on durable replay.
                    if (session.Finalizing is null)
                    {
                        if (!RawImageSource.IsRawPath(source))
                            ExternalResultMetadata.CopyAll(session.OriginalPath, source, token,
                                preserveProtectedDates: !RawImageSource.IsPsdPath(source));
                        else
                        {
                            ExifDateMetadata.Preserve(session.OriginalPath, source, token);
                            ExifToolKeywordWriter.PreserveImageKeywords(session.OriginalPath, source, token);
                        }
                    }
                    else
                    {
                        ExifToolKeywordWriter.PreserveImageKeywords(session.OriginalPath, source, token,
                            verifyOnly: true);
                    }
                }
                if (decision == ExternalEditDecision.Save)
                {
                    if (RequiresNewFile(session.OriginalPath, source))
                        throw new NotSupportedException(UiLanguage.T(
                            "Anderes Ausgabeformat: bitte 'Als Kopie speichern' wählen."));
                    var finalizing = session with
                    {
                        Finalizing = decision, FinalTarget = session.OriginalPath
                    };
                    if (session.Finalizing is null) persistFinalizing(finalizing);
                    // A crash after the replace but before cleanup must NOT
                    // produce a second Undo copy of the edited file.
                    beforePublish?.Invoke(session.OriginalPath, Hash(source));
                    using var ownWrite=OriginalFileMutationReceipts.Begin(session.OriginalPath);
                    if (Hash(session.OriginalPath) != Hash(source))
                    {
                        if (OriginalChanged(session))
                            throw new IOException(
                                "Das Original wurde außerhalb von PCasa verändert.");
                        // Save uses exactly the central undo/recycle mechanism.
                        new UndoHistoryService(undoOptions ?? UndoOptions.Load())
                            .CaptureBeforeSave(session.OriginalPath, token);
                        CopyAtomic(source, session.OriginalPath, replace: true, token,
                            progress, originalCreatedUtc, SourceRevisionPolicy.NextWriteTime(File.GetLastWriteTimeUtc(session.OriginalPath)));
                    }
                    if (Hash(session.OriginalPath) != Hash(source))
                        throw new IOException("ExternalEdit: Speichern nicht überprüfbar.");
                    var confirmed=new FileInfo(session.OriginalPath);
                    ownWrite.Confirm(confirmed.Length,confirmed.LastWriteTimeUtc.Ticks);
                    finish(session);
                    return session.OriginalPath;
                }

                var destination = session.FinalTarget ?? chosenTarget ??
                    UniqueCopyDestination(source, session.OriginalPath);
                if (chosenTarget is not null && (!destination.Equals(chosenTarget, StringComparison.OrdinalIgnoreCase) ||
                    destination.Equals(session.OriginalPath, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Invalid confirmed copy destination.");
                var copying = session with
                {
                    Finalizing = decision, FinalTarget = destination
                };
                if (session.Finalizing is null) persistFinalizing(copying);
                beforePublish?.Invoke(destination, Hash(source));
                using var ownCopy=OriginalFileMutationReceipts.Begin(destination);
                using (SourceFileLocks.Enter(destination, token))
                {
                    var presence = SourceFilePresence.Probe(destination);
                    if (presence == FilePresence.ConfirmedMissing && existingTargetHash is null)
                        CopyAtomic(source, destination, replace: false, token,
                            progress, originalCreatedUtc, DateTime.UtcNow);
                    else if (presence == FilePresence.Present && Hash(destination) == Hash(source)) { }
                    else if (presence == FilePresence.Present && existingTargetHash is not null &&
                        Hash(destination) == existingTargetHash)
                    {
                        new UndoHistoryService(undoOptions ?? UndoOptions.Load()).CaptureBeforeSave(destination, token);
                        CopyAtomic(source, destination, replace: true, token,
                            progress, File.GetCreationTimeUtc(destination), SourceRevisionPolicy.NextWriteTime(File.GetLastWriteTimeUtc(destination)));
                    }
                    else throw new IOException("ExternalEdit: Kopie besitzt einen anderen Inhalt.");
                }
                var confirmedCopy=new FileInfo(destination);
                ownCopy.Confirm(confirmedCopy.Length,confirmedCopy.LastWriteTimeUtc.Ticks);
                finish(session);
                return destination;
            }
    }
}
