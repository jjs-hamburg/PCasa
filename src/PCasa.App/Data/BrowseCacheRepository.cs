using PCasa.App.Services;
using Microsoft.Data.Sqlite;
using PCasa.App.Models;

namespace PCasa.App.Data;

public sealed class BrowseCacheRepository
{
    private readonly LocalDatabase _database;
    private static long _locationSnapshot;

    public BrowseCacheRepository(LocalDatabase database)
    {
        _database = database;
    }

    public void InvalidateImage(long imageId)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM thumbnail_entries WHERE image_id=$id;";
        command.Parameters.AddWithValue("$id", imageId);
        command.ExecuteNonQuery();
    }

    public int CountEntries()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM thumbnail_entries;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public int CountMissing(BrowseThumbnailProfile profile)
    {
        using var connection = _database.OpenConnection();
        using var command = CreateMissingCandidatesCommand(connection, profile, countOnly: true);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public IReadOnlyList<BrowseCacheCandidate> GetMissingCandidates(
        BrowseThumbnailProfile profile,
        long afterImageId,
        int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        using var connection = _database.OpenConnection();
        using var command = CreateMissingCandidatesCommand(connection, profile, countOnly: false);
        command.Parameters.AddWithValue("$afterImageId", afterImageId);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var result = new List<BrowseCacheCandidate>();
        while (reader.Read())
        {
            var existingTiers = ParseTierSet(reader.IsDBNull(7) ? null : reader.GetString(7));
            result.Add(new BrowseCacheCandidate(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                existingTiers));
        }

        return result;
    }

    // Targeted manual thumbnail refresh: one indexed image, never a scan of
    // all 500,000 photos. Uses the SAME BrowseCacheCandidate and pack writer
    // as the regular missing-tier builder.
    public BrowseCacheCandidate? GetImageCandidate(long imageId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,photo_folder_id,local_path,thumbnail_path,
                   modified_utc_ticks,width,height
            FROM images
            WHERE id=$id AND photo_folder_id IS NOT NULL AND import_error IS NULL;
            """;
        command.Parameters.AddWithValue("$id", imageId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new BrowseCacheCandidate(reader.GetInt64(0),reader.GetInt64(1),
                reader.GetString(2),reader.GetString(3),reader.GetInt64(4),
                reader.GetInt32(5),reader.GetInt32(6),new HashSet<int>())
            : null;
    }

    // Only fully valid packed cache entries (used by cache verification/tests).
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetIndex(int tier)
        => ReadIndex(tier, imageId: null, includeMissing: false);

    // The gallery shows ALL committed images. A missing packed tier uses the
    // existing local thumbnail until the ordinary cache builder completes.
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetGalleryIndex(
        int tier, bool orderByPath = true,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
        => ReadIndex(tier, imageId: null, includeMissing: true, orderByPath: orderByPath,
            cancellationToken: cancellationToken, isCurrent: isCurrent);

    // Exact ordering, filter metadata and geometry, but no packed byte
    // locations or legacy path strings for photographs outside the viewport.
    // A prepared packed row has a stable revision across snapshots.
    // Unpacked fallbacks keep the conservative per-snapshot identity.
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetGalleryProjection(
        int tier, CancellationToken cancellationToken = default,
        Func<bool>? isCurrent = null)
        => GetGalleryProjectionCore(tier,null,cancellationToken,isCurrent);

    // Count updates only read folders changed since the published gallery.
    // The compact row reader is also the normal gallery's filter data source.
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetGalleryProjectionForFolders(
        int tier,IReadOnlyCollection<long> folderIds,CancellationToken cancellationToken=default)
        => folderIds.Count==0 ? Array.Empty<BrowseThumbnailIndexEntry>() :
            GetGalleryProjectionCore(tier,folderIds,cancellationToken,null);

    private IReadOnlyList<BrowseThumbnailIndexEntry> GetGalleryProjectionCore(
        int tier,IReadOnlyCollection<long>? folderIds,CancellationToken cancellationToken,
        Func<bool>? isCurrent)
    {
        void CheckCurrent()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isCurrent is not null && !isCurrent())
                throw new OperationCanceledException(cancellationToken);
        }
        CheckCurrent();
        using (var connection = _database.OpenConnection())
        using (var tx = connection.BeginTransaction(deferred: true))
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.Parameters.AddWithValue("$tier", tier);
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM gallery_projection_tiers WHERE tier=$tier);";
            if (Convert.ToInt32(command.ExecuteScalar()) != 0)
            {
                // One sequential read of the sparse provenance table. The
                // full gallery is a pure scan of its compact tier, without
                // a per-image join or folder-role lookup.
                var derivationFlags = new Dictionary<long,int>();
                command.CommandText = "SELECT image_id,flags FROM image_derivation_status;";
                using (var flags = command.ExecuteReader())
                    while (flags.Read())
                    {
                        CheckCurrent();
                        derivationFlags.Add(flags.GetInt64(0),flags.GetInt32(1));
                    }
                var readClock = System.Diagnostics.Stopwatch.StartNew();
                command.CommandText = folderIds is null
                    ? GalleryProjectionStore.ReadSql : GalleryProjectionStore.ReadFoldersSql;
                if(folderIds is not null)
                    command.Parameters.AddWithValue("$folders",System.Text.Json.JsonSerializer.Serialize(folderIds));
                using var reader = command.ExecuteReader();
                var result = ReadCompactProjectionRows(reader,tier,
                    Interlocked.Increment(ref _locationSnapshot),CheckCurrent,derivationFlags);
                if(folderIds is null && !_database.IsReadOnly) PCasaDiagnostics.WriteMessage("Gallery.ProjectionRead",
                    $"Mode=compact; Tier={tier}; Rows={result.Count}; Derivations={derivationFlags.Count}; ReadMs={readClock.ElapsedMilliseconds}");
                return result;
            }
        }
        // An unconfigured tier (e.g. an in-flight old view after a profile
        // change) retains the original exact query, not a partial gallery.
        if(folderIds is not null)
            return folderIds.Distinct().SelectMany(id=>ReadIndex(tier,imageId:null,
                includeMissing:true,photoFolderId:id,orderByPath:false,
                cancellationToken:cancellationToken,isCurrent:isCurrent,deferLocations:true)).ToArray();
        if (!_database.IsReadOnly) PCasaDiagnostics.WriteMessage("Gallery.ProjectionRead", $"Mode=source-fallback; Tier={tier}");
        return ReadIndex(tier, imageId: null, includeMissing: true, orderByPath: false,
            cancellationToken: cancellationToken, isCurrent: isCurrent, deferLocations: true);
    }

    // One local indexed lookup per page/tier, not per photograph. Match the
    // source stamp and dimensions of the immutable gallery row before using
    // current cache data. A confirmed metadata-only stamp transition can
    // reuse the same immutable packed span. No original or network I/O.
    public IReadOnlyDictionary<long, BrowseThumbnailIndexEntry> ResolveThumbnailLocations(
        IReadOnlyList<BrowseThumbnailIndexEntry> entries,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, BrowseThumbnailIndexEntry>();
        foreach (var entry in entries)
            if (entry.DeferredLocationSnapshot == 0) result[entry.ImageId] = entry;
        var deferred = entries.Where(entry => entry.DeferredLocationSnapshot != 0)
            .GroupBy(entry => entry.Tier).ToArray();
        if (deferred.Length == 0) return result;
        using var connection = _database.OpenConnection();
        foreach (var group in deferred)
        foreach (var batch in group.Chunk(200))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requested = batch.ToDictionary(entry => entry.ImageId);
            using var command = connection.CreateCommand();
            var parameters = batch.Select((_, i) => "$id" + i).ToArray();
            for (var i = 0; i < batch.Length; i++)
                command.Parameters.AddWithValue(parameters[i], batch[i].ImageId);
            command.Parameters.AddWithValue("$tier", group.Key);
            command.CommandText = """
                SELECT i.id,i.modified_utc_ticks,i.file_size,
                       COALESCE(te.pack_file,''),COALESCE(te.byte_offset,0),
                       COALESCE(te.byte_length,0),COALESCE(te.pixel_width,i.width),
                       COALESCE(te.pixel_height,i.height),
                       CASE WHEN te.image_id IS NULL AND
                         (LOWER(i.extension) <> '.psd' OR i.import_error IS NOT NULL)
                         THEN i.thumbnail_path ELSE NULL END,
                       EXISTS(SELECT 1 FROM metadata_write_receipts m
                         WHERE m.image_id=i.id AND m.file_size=i.file_size
                           AND m.modified_utc_ticks=i.modified_utc_ticks
                           AND m.created_utc_ticks=i.created_utc_ticks),
                       CASE WHEN te.image_id IS NULL THEN 0
                         WHEN te.cache_revision=0 THEN -te.rowid ELSE te.cache_revision END
                FROM images i LEFT JOIN thumbnail_entries te
                  ON te.image_id=i.id AND te.tier=$tier
                  AND te.source_modified_utc_ticks=i.modified_utc_ticks
                WHERE i.photo_folder_id IS NOT NULL AND i.id IN (
                """ + string.Join(",", parameters) + ");";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = requested[reader.GetInt64(0)];
                var currentTicks=reader.GetInt64(1);
                var confirmedMetadata=reader.GetInt32(9)!=0;
                var packedRevision=reader.GetInt64(10);
                // Only an identical immutable packed-span receipt can bridge
                // a changed source timestamp. The metadata receipt by itself
                // would also match a later edit of different image pixels.
                // Legacy fallback paths and generic page tokens cannot prove
                // that identity and must still match the exact source stamp.
                var samePackedRevision=entry.DeferredLocationSnapshot<0&&
                    entry.DeferredLocationSnapshot==packedRevision;
                if ((entry.ModifiedUtcTicks!=currentTicks&&!(confirmedMetadata&&samePackedRevision)) ||
                    (entry.FileSize!=reader.GetInt64(2)&&!confirmedMetadata) ||
                    entry.PixelWidth!=reader.GetInt32(6) ||
                    entry.PixelHeight!=reader.GetInt32(7) ||
                    (entry.DeferredLocationSnapshot<0&&!samePackedRevision)) continue;
                result[entry.ImageId] = entry with
                {
                    ModifiedUtcTicks=currentTicks,
                    FileSize = reader.GetInt64(2),
                    PackFile = reader.GetString(3),
                    ByteOffset = reader.GetInt64(4),
                    ByteLength = reader.GetInt32(5),
                    LegacyThumbnailPath = reader.IsDBNull(8) ? null : reader.GetString(8),
                    DeferredLocationSnapshot = 0
                };
            }
        }
        return result;
    }

    // Only used when the active preview is missing or unreadable.
    // Old smaller bytes survive until a current active preview commits;
    // never fall back to another source revision or read an original.
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetInactiveFallbacks(
        BrowseThumbnailIndexEntry requested, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT te.tier,te.pack_file,te.byte_offset,te.byte_length,te.pixel_width,te.pixel_height
            FROM thumbnail_entries te JOIN images i ON i.id=te.image_id
            WHERE i.id=$id AND i.modified_utc_ticks=$ticks
              AND te.source_modified_utc_ticks=$ticks AND te.tier<>$tier
              AND te.byte_length>0 AND te.byte_offset>=0
              AND (i.file_size=$bytes OR EXISTS(SELECT 1 FROM metadata_write_receipts m
                WHERE m.image_id=i.id AND m.file_size=i.file_size
                  AND m.modified_utc_ticks=i.modified_utc_ticks
                  AND m.created_utc_ticks=i.created_utc_ticks))
            ORDER BY te.tier DESC;
            """;
        cmd.Parameters.AddWithValue("$id", requested.ImageId);
        cmd.Parameters.AddWithValue("$ticks", requested.ModifiedUtcTicks);
        cmd.Parameters.AddWithValue("$tier", requested.Tier);
        cmd.Parameters.AddWithValue("$bytes", requested.FileSize);
        var result = new List<BrowseThumbnailIndexEntry>();
        using var read = cmd.ExecuteReader();
        while (read.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(requested with
            {
                Tier=read.GetInt32(0), PackFile=read.GetString(1),
                ByteOffset=read.GetInt64(2), ByteLength=read.GetInt32(3),
                PixelWidth=read.GetInt32(4), PixelHeight=read.GetInt32(5),
                LegacyThumbnailPath=null, DeferredLocationSnapshot=0
            });
        }
        return result;
    }

    // A clicked folder that was indexed AFTER the last gallery publication
    // must not await another 500k-image materialization. Read only this
    // folder's locally committed images using idx_images_photo_folder_name.
    // The query shares the EXACT full-gallery projection and cache fallbacks.
    public IReadOnlyList<BrowseThumbnailIndexEntry> GetGalleryFolderIndex(
        int tier, long photoFolderId)
        => ReadIndex(tier, imageId: null, includeMissing: true,
            photoFolderId: photoFolderId);

    // A completed file transfer needs ONE prepared image, not a reload of a
    // half-million-entry gallery. Uses the SAME index SQL and cache validity
    // rules as the normal full projection.
    public BrowseThumbnailIndexEntry? GetIndexEntry(int tier, long imageId)
        => ReadIndex(tier, imageId, includeMissing: false).FirstOrDefault();

    public IReadOnlyList<BrowseThumbnailIndexEntry> GetPresentationEntries(int tier,IReadOnlyCollection<long> ids,CancellationToken token=default,
        bool orderByPath=true)
        =>ids.Count==0?Array.Empty<BrowseThumbnailIndexEntry>():
            ReadIndex(tier,null,includeMissing:true,orderByPath:orderByPath,cancellationToken:token,imageIds:ids);

    private IReadOnlyList<BrowseThumbnailIndexEntry> ReadIndex(
        int tier, long? imageId, bool includeMissing,
        long? photoFolderId = null, bool orderByPath = true,
        CancellationToken cancellationToken = default, Func<bool>? isCurrent = null,
        bool deferLocations = false,IReadOnlyCollection<long>? imageIds=null)
    {
        var locationSnapshot = deferLocations ? Interlocked.Increment(ref _locationSnapshot) : 0;
        void CheckCurrent()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isCurrent is not null && !isCurrent())
                throw new OperationCanceledException(cancellationToken);
        }
        CheckCurrent();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                i.id,
                i.photo_folder_id,
                COALESCE(te.tier, $tier),
                COALESCE(te.pack_file, ''),
                COALESCE(te.byte_offset, 0),
                COALESCE(te.byte_length, 0),
                COALESCE(te.pixel_width, i.width),
                COALESCE(te.pixel_height, i.height),
                i.file_name,
                CASE WHEN x.gps_latitude IS NOT NULL AND x.gps_longitude IS NOT NULL THEN 1 ELSE 0 END,
                CASE WHEN t.keywords IS NOT NULL AND LENGTH(TRIM(t.keywords)) > 0 THEN 1 ELSE 0 END,
                CASE WHEN LOWER(i.extension) IN ('.arw','.nef','.nrw','.cr2','.cr3','.dng',
                   '.raf','.rw2','.orf','.pef','.srw','.crw') THEN 1 ELSE 0 END,
                i.file_size,
                i.modified_utc_ticks,
                i.created_utc_ticks,
                COALESCE(NULLIF(TRIM(x.date_time_original),''), CASE WHEN json_valid(x.exif_json) THEN
                    COALESCE(json_extract(x.exif_json,'$."ExifIFD:DateTimeOriginal"'),
                             json_extract(x.exif_json,'$."EXIF:DateTimeOriginal"'),
                             json_extract(x.exif_json,'$.DateTimeOriginal')) END),
                i.width,
                i.height,
                -- Legacy JPEG fallbacks are unsafe for PSD: they may
                -- represent an embedded crop in the wrong orientation.
                -- Show no fallback until the merged-composite tier is ready.
                CASE WHEN te.image_id IS NULL AND
                    (LOWER(i.extension) <> '.psd' OR i.import_error IS NOT NULL)
                     THEN i.thumbnail_path ELSE NULL END,
                CASE WHEN i.import_error IS NOT NULL THEN 1 ELSE 0 END,
                COALESCE(d.flags,0)
            FROM images i
            """ + (!orderByPath && imageId is null && photoFolderId is null && imageIds is null
                // Walk the images table in row-ID order, rather than following
                // the filename index and jumping between image/EXIF/cache pages.
                ? " NOT INDEXED " : orderByPath ? " INNER JOIN photo_folders pf ON pf.id = i.photo_folder_id " : " ")
                + (includeMissing ? " LEFT JOIN " : " INNER JOIN ") + """
                 thumbnail_entries te ON te.image_id = i.id
                AND te.tier = $tier
                AND te.source_modified_utc_ticks = i.modified_utc_ticks
            LEFT JOIN image_exif x ON x.image_id = i.id
                AND x.source_modified_utc_ticks = i.modified_utc_ticks
                AND x.source_file_size = i.file_size
            LEFT JOIN image_tags t ON t.image_id = i.id
            LEFT JOIN image_derivation_status d ON d.image_id=i.id
            WHERE i.photo_folder_id IS NOT NULL
            """ + (imageId is long ? " AND i.id = $imageId " : " ")
                + (imageIds is not null?" AND i.id IN (SELECT value FROM json_each($imageIds)) ":"")
                + (photoFolderId is long
                    ? " AND i.photo_folder_id = $photoFolderId " : " ")
                + (orderByPath ? """
            ORDER BY
                pf.canonical_path COLLATE NOCASE,
                i.file_name COLLATE NOCASE,
                i.canonical_path COLLATE NOCASE
            """ : "") + ";";
        if (deferLocations)
            command.CommandText = command.CommandText
                .Replace("COALESCE(te.pack_file, '')", "''", StringComparison.Ordinal)
                .Replace("COALESCE(te.byte_offset, 0)", "0", StringComparison.Ordinal)
                .Replace("COALESCE(te.byte_length, 0)", "0", StringComparison.Ordinal)
                .Replace("THEN i.thumbnail_path ELSE NULL END", "THEN NULL ELSE NULL END",
                    StringComparison.Ordinal);
        command.Parameters.AddWithValue("$tier", tier);
        if(imageIds is not null)command.Parameters.AddWithValue("$imageIds",System.Text.Json.JsonSerializer.Serialize(imageIds.Distinct()));
        if (imageId is long requestedId)
            command.Parameters.AddWithValue("$imageId", requestedId);
        if (photoFolderId is long requestedFolderId)
            command.Parameters.AddWithValue("$photoFolderId", requestedFolderId);

        using var reader = command.ExecuteReader();
        return ReadRows(reader, locationSnapshot, CheckCurrent);
    }

    // The full gallery read touches hundreds of thousands of rows. The
    // compact projection omits constant/deferred pack fields and reads its
    // four boolean flags in one native SQLite column access. The ordinary
    // exact-index reader below remains the fallback for unconfigured tiers.
    private static IReadOnlyList<BrowseThumbnailIndexEntry> ReadCompactProjectionRows(
        SqliteDataReader reader,int tier,long locationSnapshot,Action checkCurrent,IReadOnlyDictionary<long,int> derivationFlags)
    {
        var result=new List<BrowseThumbnailIndexEntry>();
        while(reader.Read())
        {
            if((result.Count&255)==0)checkCurrent();
            var flags=reader.GetInt32(5) | derivationFlags.GetValueOrDefault(reader.GetInt64(0));
            var captureDate=!reader.IsDBNull(9);
            var capturePrecision=0;
            long? captureTicks=!reader.IsDBNull(12)?reader.GetInt64(12):
                captureDate?GalleryFolderOrdering.ParseCaptureDateTicks(reader.GetString(9)):null;
            if(captureTicks is null&&captureDate&&PartialPhotoDate.TryParse(reader.GetString(9),out var partial))
            {captureTicks=partial.FirstDay.Ticks;capturePrecision=partial.Precision;}
            var packedRevision=reader.GetInt64(13);
            result.Add(new BrowseThumbnailIndexEntry(
                reader.GetInt64(0),reader.GetInt64(1),tier,"",0,0,
                reader.GetInt32(2),reader.GetInt32(3),reader.GetString(4),
                (flags&1)!=0,(flags&2)!=0,(flags&4)!=0,
                reader.GetInt64(6),reader.GetInt64(7),
                reader.IsDBNull(8)?null:reader.GetInt64(8),
                captureTicks,reader.GetInt32(10),reader.GetInt32(11),null,
                HasImportError:(flags&8)!=0,
                HasInvalidCaptureDate:captureDate&&captureTicks is null,
                DeferredLocationSnapshot:packedRevision!=0?packedRevision:locationSnapshot,
                IsRawDeveloped:(flags&16)!=0, IsPanoramaSource:(flags&32)!=0, IsPanoramaResult:(flags&64)!=0,
                CaptureDatePrecision:capturePrecision));
        }
        checkCurrent();
        return result;
    }

    private static IReadOnlyList<BrowseThumbnailIndexEntry> ReadRows(
        SqliteDataReader reader, long locationSnapshot, Action CheckCurrent)
    {
        var result = new List<BrowseThumbnailIndexEntry>();
        while (reader.Read())
        {
            // Stop obsolete full projections while reading, not only after
            // allocating and sorting every remaining catalog row.
            if ((result.Count & 255) == 0) CheckCurrent();
            var hasCaptureDate = !reader.IsDBNull(15);
            var capturePrecision=0;
            long? captureTicks = hasCaptureDate
                ? GalleryFolderOrdering.ParseCaptureDateTicks(reader.GetString(15)) : null;
            if(captureTicks is null&&hasCaptureDate&&PartialPhotoDate.TryParse(reader.GetString(15),out var partial))
            {captureTicks=partial.FirstDay.Ticks;capturePrecision=partial.Precision;}
            result.Add(new BrowseThumbnailIndexEntry(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetString(8),
                reader.GetInt32(9) != 0,
                reader.GetInt32(10) != 0,
                reader.GetInt32(11) != 0,
                reader.GetInt64(12),
                reader.GetInt64(13),
                reader.IsDBNull(14) ? null : reader.GetInt64(14),
                captureTicks,
                reader.GetInt32(16),
                reader.GetInt32(17),
                reader.IsDBNull(18) ? null : reader.GetString(18),
                HasImportError: reader.GetInt32(19) != 0,
                HasInvalidCaptureDate: hasCaptureDate && captureTicks is null,
                DeferredLocationSnapshot:locationSnapshot,
                IsRawDeveloped:(reader.GetInt32(20)&16)!=0,
                IsPanoramaSource:(reader.GetInt32(20)&32)!=0,
                IsPanoramaResult:(reader.GetInt32(20)&64)!=0,
                CaptureDatePrecision:capturePrecision));
        }

        CheckCurrent();
        return result;
    }

    public BrowseCacheWriteSession CreateWriteSession(CancellationToken token=default)
        => new(_database.OpenConnection(),token);

    private static SqliteCommand CreateMissingCandidatesCommand(
        SqliteConnection connection,
        BrowseThumbnailProfile profile,
        bool countOnly)
    {
        var command = connection.CreateCommand();
        // Detect missing or outdated tiers even when an interrupted operation
        // left no pending job. This is the source of truth for cache completeness.
        var names = profile.Tiers.Select((_, index) => "$requiredTier" + index).ToArray();
        var missingTiers = string.Join(" OR ", names.Select(name =>
            "NOT EXISTS (SELECT 1 FROM thumbnail_entries te WHERE te.image_id = i.id " +
            "AND te.tier = " + name +
            " AND te.source_modified_utc_ticks = i.modified_utc_ticks)"));
        var predicate = "i.import_error IS NULL AND (EXISTS (SELECT 1 FROM browse_cache_jobs j WHERE j.image_id = i.id)" +
            " OR (" + missingTiers + "))";

        command.CommandText = countOnly
            ? $"SELECT COUNT(*) FROM images i WHERE i.photo_folder_id IS NOT NULL AND {predicate};"
            : $"""
              SELECT
                  i.id,
                  i.photo_folder_id,
                  i.local_path,
                  i.thumbnail_path,
                  i.modified_utc_ticks,
                  i.width,
                  i.height,
                  COALESCE((
                      SELECT GROUP_CONCAT(te2.tier, ',')
                      FROM thumbnail_entries te2
                      WHERE te2.image_id = i.id
                        AND te2.source_modified_utc_ticks = i.modified_utc_ticks
                  ), '') AS existing_tiers
              FROM images i
              WHERE i.photo_folder_id IS NOT NULL
                AND i.id > $afterImageId
                AND {predicate}
              ORDER BY i.id
              LIMIT $limit;
              """;

        for (var index = 0; index < names.Length; index++)
            command.Parameters.AddWithValue(names[index], profile.Tiers[index]);
        return command;
    }

    private static IReadOnlySet<int> ParseTierSet(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return new HashSet<int>();
        }

        return csv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => int.TryParse(text, out var tier) ? tier : 0)
            .Where(tier => tier > 0)
            .ToHashSet();
    }
}

public sealed class BrowseCacheWriteSession : IDisposable
{
    private const int BatchSize = 500;

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _upsert;
    private SqliteTransaction? _transaction;
    private IDisposable? _writeAdmission;
    private readonly CancellationToken _token;
    private int _pendingWrites;
    private bool _disposed;

    public BrowseCacheWriteSession(SqliteConnection connection,CancellationToken token=default)
    {
        _connection = connection;
        _token=token;
        _upsert = connection.CreateCommand();
        _upsert.CommandText =
            """
            INSERT INTO thumbnail_entries (
                image_id,
                tier,
                pack_file,
                byte_offset,
                byte_length,
                pixel_width,
                pixel_height,
                source_modified_utc_ticks
            )
            SELECT $imageId, $tier, $packFile, $byteOffset, $byteLength,
                   $pixelWidth, $pixelHeight, $sourceModifiedUtcTicks
            FROM images
            WHERE id = $imageId AND modified_utc_ticks = $sourceModifiedUtcTicks
            ON CONFLICT(image_id, tier) DO UPDATE SET
                pack_file = excluded.pack_file,
                byte_offset = excluded.byte_offset,
                byte_length = excluded.byte_length,
                pixel_width = excluded.pixel_width,
                pixel_height = excluded.pixel_height,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks;
            """;
        _upsert.Parameters.Add("$imageId", SqliteType.Integer);
        _upsert.Parameters.Add("$tier", SqliteType.Integer);
        _upsert.Parameters.Add("$packFile", SqliteType.Text);
        _upsert.Parameters.Add("$byteOffset", SqliteType.Integer);
        _upsert.Parameters.Add("$byteLength", SqliteType.Integer);
        _upsert.Parameters.Add("$pixelWidth", SqliteType.Integer);
        _upsert.Parameters.Add("$pixelHeight", SqliteType.Integer);
        _upsert.Parameters.Add("$sourceModifiedUtcTicks", SqliteType.Integer);
    }

    public void Save(
        long imageId,
        long sourceModifiedUtcTicks,
        PackedThumbnailLocation location)
    {
        ThrowIfDisposed();
        EnsureTransaction();

        _upsert.Parameters["$imageId"].Value = imageId;
        _upsert.Parameters["$tier"].Value = location.Tier;
        _upsert.Parameters["$packFile"].Value = location.PackFile;
        _upsert.Parameters["$byteOffset"].Value = location.ByteOffset;
        _upsert.Parameters["$byteLength"].Value = location.ByteLength;
        _upsert.Parameters["$pixelWidth"].Value = location.PixelWidth;
        _upsert.Parameters["$pixelHeight"].Value = location.PixelHeight;
        _upsert.Parameters["$sourceModifiedUtcTicks"].Value = sourceModifiedUtcTicks;
        _upsert.ExecuteNonQuery();

        _pendingWrites++;
        if (_pendingWrites >= BatchSize)
        {
            Commit();
        }
    }

    public void MarkComplete(long imageId, long sourceModifiedUtcTicks,
        BrowseThumbnailProfile profile)
    {
        ThrowIfDisposed();
        EnsureTransaction();
        using var check = _connection.CreateCommand();
        check.Transaction = _transaction;
        var names = profile.Tiers.Select((_, i) => "$tier" + i).ToArray();
        check.CommandText = $"""
            SELECT COUNT(*) FROM thumbnail_entries
            WHERE image_id = $id AND source_modified_utc_ticks = $ticks
              AND tier IN ({string.Join(",", names)});
            """;
        check.Parameters.AddWithValue("$id", imageId);
        check.Parameters.AddWithValue("$ticks", sourceModifiedUtcTicks);
        for (var i = 0; i < names.Length; i++)
            check.Parameters.AddWithValue(names[i], profile.Tiers[i]);
        if (Convert.ToInt32(check.ExecuteScalar()) != profile.Tiers.Count)
            return;

        using var complete = _connection.CreateCommand();
        complete.Transaction = _transaction;
        // The candidate may have become stale after its bytes were encoded.
        // Never clear a repair job created for a newer source timestamp.
        complete.CommandText = """
            DELETE FROM browse_cache_jobs
            WHERE image_id = $id
              AND EXISTS (
                  SELECT 1 FROM images
                  WHERE id = $id AND modified_utc_ticks = $ticks);
            """;
        complete.Parameters.AddWithValue("$id", imageId);
        complete.Parameters.AddWithValue("$ticks", sourceModifiedUtcTicks);
        complete.ExecuteNonQuery();
        if (profile.Tiers.Count == 1)
            BrowseThumbnailProfileRepository.RetireInactiveTiers(_connection, _transaction,
                imageId, sourceModifiedUtcTicks, profile.LargestTier);
    }

    public void Commit()
    {
        if (_transaction is null)
        {
            return;
        }

        try { _transaction.Commit(); }
        catch
        {
            try { _transaction.Rollback(); } catch { }
            throw;
        }
        finally { ReleaseTransaction(); }
    }

    public void RollbackPending()
    {
        ThrowIfDisposed();
        if (_transaction is null) return;
        try { _transaction.Rollback(); }
        finally { ReleaseTransaction(); }
    }

    private void EnsureTransaction()
    {
        if (_transaction is not null)
        {
            return;
        }

        var admission=LocalDatabase.EnterCatalogWriteForConnection(_connection,token:_token);
        try { _transaction = _connection.BeginTransaction(); }
        catch { admission.Dispose(); throw; }
        _writeAdmission=admission;
        _upsert.Transaction = _transaction;
    }

    private void ReleaseTransaction()
    {
        try { _transaction!.Dispose(); }
        finally
        {
            _transaction=null;
            _upsert.Transaction=null;
            _pendingWrites=0;
            _writeAdmission?.Dispose();
            _writeAdmission=null;
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Commit();
        _upsert.Dispose();
        _connection.Dispose();
        _disposed = true;
    }
}




