using System.IO;
using System.Text.Json;
using PCasa.App.Services;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record WriteFingerprint(string OriginalHash, string? CandidateHash = null);

    private void PersistWriteRecipe<T>(string key, T recipe)
    {
        DurablePackageJournal.OpenExisting(_database)
            .UpdateActivePayload(key,JsonSerializer.Serialize(recipe));
    }

    private void RequireEarlierImageFileOperations(string key,params string[] paths)
    {
        var blocker=DurablePackageJournal.OpenExisting(_database).EarlierImageFileOperation(key,paths);
        if(blocker is not null)
            throw new DurablePackageRetryException("Warte auf vorherigen Dateiauftrag: "+blocker,fileDependency:true);
    }

    private static string WriteHash(string path)
        => Convert.ToHexString(ContentHashService.HashFile(path));

    // Record the verified candidate BEFORE atomic publication. A crash after
    // publication but before the journal cursor cannot apply a relative edit
    // or restore twice, and an unrelated new file is never overwritten.
    private static void PublishDurableImage(string source, string destination,
        WriteFingerprint? fingerprint, Action<WriteFingerprint> persist,
        Action<Action<string>> publish, CancellationToken token, string? existingCopyHash = null)
    {
        using var guard = SourceFileLocks.EnterPair(source, destination, token);
        bool copy = !string.Equals(source, destination, StringComparison.OrdinalIgnoreCase);
        var state = fingerprint;
        if (state?.CandidateHash is { } candidate &&
            SourceFilePresence.Probe(destination) == FilePresence.Present &&
            WriteHash(destination) == candidate)
            return;
        var sourceHash = WriteHash(source);
        if (state is not null && sourceHash != state.OriginalHash)
            throw new IOException("Image changed since the write was prepared: " + source);
        if (copy && (existingCopyHash is null
                ? SourceFilePresence.Probe(destination) != FilePresence.ConfirmedMissing
                : SourceFilePresence.Probe(destination) != FilePresence.Present || WriteHash(destination) != existingCopyHash))
            throw new IOException("Image copy destination changed: " + destination);
        state ??= new WriteFingerprint(sourceHash);
        persist(state);
        publish(staged =>
        {
            state = state! with { CandidateHash = WriteHash(staged) };
            persist(state);
        });
    }

    private void ReindexDurableImage(long imageId, long folderId, string path, CancellationToken token,bool restoreMetadata=false)
    {
        var root = _folderRepository.GetAll().FirstOrDefault(folder => folder.Id == folderId)
            ?? throw new IOException("Monitored folder unavailable.");
        var result = _folderScanner.ScanFile(root, path, cancellationToken: token,
            publishCatalogChange: false, forceExifRefresh: true, forceContentRefresh: true,
            imageEditPublication: true,restoreMetadata:restoreMetadata);
        if (result.Failed > 0 || result.ImageFilesSeen == 0)
            throw new IOException("Image catalog reconciliation failed: " + path);
    }
}
