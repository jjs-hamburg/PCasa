using System.Diagnostics;
using System.IO;
using PCasa.App.Data;
using PCasa.App.Models;

namespace PCasa.App.Services;

public sealed record BrowseCacheBuildProgress(
    int TotalImages,
    int ProcessedImages,
    int FailedImages,
    string? CurrentPath,
    string? CurrentThumbnailPath);

public sealed record BrowseCacheBuildResult(
    int TotalImages,
    int ProcessedImages,
    int FailedImages);

public class BrowseCacheBuildOperations
{
    private const int CandidateBatchSize = 500;
    private const int LegacyThumbnailMaximumTier = 512;
    private const int SystemicFailureThreshold = 20;

    private readonly BrowseCacheRepository _repository;
    private readonly BrowseThumbnailProfileRepository _profileRepository;

    private readonly Func<string, CancellationToken, ResolvedMediaSource> _resolveSource;
    private readonly Func<PackedThumbnailStore> _createStore;
    private readonly Action _resetPacks;

    public BrowseCacheBuildOperations(
        BrowseCacheRepository repository,
        BrowseThumbnailProfileRepository profileRepository,
        Func<string, CancellationToken, ResolvedMediaSource> resolveSource,
        Func<PackedThumbnailStore>? createStore = null,
        Action? resetPacks = null)
    {
        _repository = repository;
        _profileRepository = profileRepository;
        _resolveSource = resolveSource;
        _createStore = createStore ?? (() => new PackedThumbnailStore());
        _resetPacks = resetPacks ?? PackedThumbnailStore.ResetPackFiles;
    }

    public BrowseCacheBuildResult BuildMissing(
        IProgress<BrowseCacheBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var profile = _profileRepository.Get();
        var total = _repository.CountMissing(profile);
        var processed = 0;
        var failed = 0;
        var afterImageId = 0L;
        var progressClock = Stopwatch.StartNew();
        Exception? firstFailure = null;
        string? firstFailurePath = null;

        // A first-run reset is protected by the same lock as pack append and
        // SQLite index commit. Never reset a pack that has live index rows.
        lock (CatalogRemovalService.CacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_repository.CountEntries() == 0)
                _resetPacks();
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = _repository.GetMissingCandidates(
                profile, afterImageId, CandidateBatchSize);
            if (candidates.Count == 0) break;

            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                afterImageId = candidate.ImageId;
                try
                {
                    BuildCandidate(candidate, profile, cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    firstFailure ??= ex;
                    firstFailurePath ??= candidate.LocalPath;
                }
                processed++;
                if (progressClock.ElapsedMilliseconds >= 250)
                {
                    progressClock.Restart();
                    progress?.Report(new BrowseCacheBuildProgress(
                        total, processed, failed, candidate.LocalPath,
                        candidate.ThumbnailPath));
                }
                if (processed >= SystemicFailureThreshold && failed == processed)
                    throw new InvalidOperationException(
                        $"Die ersten {processed:N0} Bilder konnten sämtlich nicht in den Browse-Cache konvertiert werden.\n\n" +
                        $"Erste fehlerhafte Datei:\n{firstFailurePath}\n\n" +
                        $"Ursache:\n{firstFailure?.Message}", firstFailure);
            }
        }
        progress?.Report(new BrowseCacheBuildProgress(
            total, processed, failed, null, null));
        return new BrowseCacheBuildResult(total, processed, failed);
    }

    public void RebuildSingleImage(long imageId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = _repository.GetImageCandidate(imageId)
            ?? throw new FileNotFoundException(
                "Die ausgewählte Datei ist nicht mehr im PCasa-Katalog.");
        // User-requested refresh always decodes the ORIGINAL, even when
        // every tier already exists. No legacy thumbnail is reused.
        // Existing packed entries remain valid until the new tiers commit.
        BuildCandidate(candidate, _profileRepository.Get(), cancellationToken,
            forceOriginal: true);
    }

    private void BuildCandidate(
        BrowseCacheCandidate candidate,
        BrowseThumbnailProfile profile,
        CancellationToken cancellationToken, bool forceOriginal = false)
    {
        var missing = forceOriginal ? profile.Tiers.ToArray() : profile.Tiers
            .Where(tier => !candidate.ExistingTiers.Contains(tier)).ToArray();

        // Open and close a pack writer for THIS candidate only. Holding one
        // handle across hundreds of images would allow a compactor to replace
        // a pack while its old stream is still being appended to.
        using var store = _createStore();
        var preparedLegacy = Array.Empty<PackedThumbnailStore.PreparedThumbnailTier>()
            .AsEnumerable();
        var preparedOriginal = Array.Empty<PackedThumbnailStore.PreparedThumbnailTier>()
            .AsEnumerable();

        if (missing.Length > 0)
        {
            // Video placeholders stored in the legacy JPEG cache must not
            // override a newly regenerated Windows video frame.
            // A PSD's historical JPEG thumbnail can be an embedded
            // preview with the WRONG crop/orientation, even when the PSD's
            // merged composite is correctly portrait. Never bootstrap any
            // packed tier from that legacy JPEG. Decode the same full merged
            // composite that the viewer displays instead.
            var available = !forceOriginal &&
                !VideoFormats.IsVideo(candidate.LocalPath) &&
                !VipsImageSource.IsPsdPath(candidate.LocalPath) &&
                (!string.Equals(Path.GetExtension(candidate.LocalPath),".png",StringComparison.OrdinalIgnoreCase)||
                 string.Equals(Path.GetExtension(candidate.ThumbnailPath),".png",StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(candidate.ThumbnailPath);
            var legacyTiers = available
                ? missing.Where(tier => tier <= LegacyThumbnailMaximumTier).ToArray()
                : Array.Empty<int>();
            var originalTiers = missing
                .Where(tier => !legacyTiers.Contains(tier)).ToArray();
            if (legacyTiers.Length > 0)
                preparedLegacy = store.PrepareTiers(candidate.ThumbnailPath,
                    new BrowseThumbnailProfile(legacyTiers), cancellationToken);
            if (originalTiers.Length > 0)
            {
                if (!File.Exists(candidate.LocalPath))
                    throw new FileNotFoundException(
                        "Original für die benötigte Browse-Thumbnail-Größe ist nicht verfügbar.",
                        candidate.LocalPath);
                using var rendered = _resolveSource(candidate.LocalPath, cancellationToken);
                var displayPath=rendered.Path;
                preparedOriginal = store.PrepareTiers(displayPath,
                    new BrowseThumbnailProfile(originalTiers), cancellationToken,
                    originalSourcePath: candidate.LocalPath);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (CatalogRemovalService.CacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The connection has no open write transaction during slow
            // decoding; every candidate is one short, atomic index commit.
            using var writeSession = _repository.CreateWriteSession(cancellationToken);
            try
            {
                // Both local pack appends precede the SQLite admission.
                // CacheLock protects their index publication; a face
                // decision must not wait behind file writes.
                var locations=store.AppendPrepared(preparedLegacy.ToArray(), cancellationToken)
                    .Concat(store.AppendPrepared(preparedOriginal.ToArray(), cancellationToken)).ToArray();
                foreach (var loc in locations)
                    writeSession.Save(candidate.ImageId, candidate.ModifiedUtcTicks, loc);
                writeSession.MarkComplete(candidate.ImageId, candidate.ModifiedUtcTicks, profile);
                cancellationToken.ThrowIfCancellationRequested();
                writeSession.Commit();
                store.Dispose();
            }
            catch
            {
                writeSession.RollbackPending();
                throw;
            }
        }
    }
}
