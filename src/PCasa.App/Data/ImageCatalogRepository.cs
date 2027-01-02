using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App.Data;

public sealed class ImageCatalogRepository
{
    private readonly LocalDatabase _database;
    public LocalDatabase Database => _database;

    public ImageCatalogRepository(LocalDatabase database)
    {
        _database = database;
    }

    // Catalog relocation is a path-only change. Rebase provenance only
    // when the EXIF row proves it belonged to the old path and revision.
    // Unverified legacy rows are deliberately left for the integrity audit.
    internal static void RebaseExifSource(SqliteConnection db, SqliteTransaction tx,
        string source, string destination, long? imageId = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE image_exif AS x
            SET exif_json = json_set(x.exif_json, '$.SourceFile',
                (SELECT CASE WHEN $id IS NULL
                    THEN $destination || substr(i.local_path,length($source)+1)
                    ELSE $destination END FROM images i WHERE i.id=x.image_id))
            WHERE x.image_id IN (
                SELECT i.id FROM images i JOIN image_exif e ON e.image_id=i.id
                WHERE (($id IS NOT NULL AND i.id=$id AND i.local_path=$source COLLATE NOCASE)
                    OR ($id IS NULL AND substr(i.local_path,1,length($prefix))=$prefix COLLATE NOCASE))
                  AND e.source_file_size=i.file_size
                  AND e.source_modified_utc_ticks=i.modified_utc_ticks
                  AND CASE WHEN json_valid(e.exif_json)=1 THEN
                    replace(json_extract(e.exif_json,'$.SourceFile'),char(92),'/')
                       = replace(i.local_path,char(92),'/') COLLATE NOCASE
                    ELSE 0 END
            );
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$destination", destination);
        command.Parameters.AddWithValue("$prefix", source + Path.DirectorySeparatorChar);
        command.Parameters.AddWithValue("$id", (object?)imageId ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    // Count committed catalog rows, not the current scan's visited filenames.
    // Directory-boundary comparisons must not match similarly named siblings.
    public int CountIndexedImages(long rootId, string directory, bool recursive)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM images i JOIN photo_folders f ON f.id=i.photo_folder_id
            WHERE i.folder_id=$id AND i.import_error IS NULL
              AND (f.local_path=$path COLLATE NOCASE
                OR ($recursive=1 AND substr(f.local_path,1,length($prefix))=$prefix COLLATE NOCASE));
            """;
        cmd.Parameters.AddWithValue("$id", rootId);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.Parameters.AddWithValue("$recursive", recursive ? 1 : 0);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public CatalogScanSession CreateScanSession(string? sourcePath = null,
        long? folderId = null, long? generation = null,
        CancellationToken cancellationToken = default)
        => new(_database.OpenConnection(), sourcePath, folderId, generation, cancellationToken);

    // Relocating an unchanged image is NOT importing it a second time.
    // The same catalog scan session updates folder identity atomically,
    // retaining the image ID, EXIF, tags and every existing thumbnail tier.
    public bool RelocateImage(long imageId, string sourcePath,
        string destinationPath, MonitoredFolder targetRoot,
        CancellationToken cancellationToken = default,
        string? relocationIntentId = null,long? replaceCatalogImageId = null)
    {
        using var session = CreateScanSession(cancellationToken: cancellationToken);
        return session.RelocateImage(imageId, sourcePath, destinationPath,
            targetRoot, relocationIntentId,replaceCatalogImageId);
    }

    // Before touching an original, check the same local AND canonical
    // identity the final catalog transaction will enforce.
    public bool HasRelocationTargetConflict(long imageId,string destinationPath,MonitoredFolder targetRoot)
    {
        using var connection=_database.OpenConnection();
        return RelocationConflicts(connection,null,imageId,destinationPath,
            CatalogPathPolicy.ResolveCanonicalFullPath(targetRoot,destinationPath)).Count!=0;
    }

    internal static IReadOnlyList<long> RelocationConflicts(SqliteConnection connection,
        SqliteTransaction? transaction,long imageId,string destinationPath,string canonicalDestination)
    {
        using var query=connection.CreateCommand();
        query.Transaction=transaction;
        query.CommandText="""
            SELECT id FROM images WHERE id<>$imageId
                AND (canonical_path=$canonical COLLATE NOCASE OR local_path=$destination COLLATE NOCASE);
            """;
        query.Parameters.AddWithValue("$imageId",imageId);
        query.Parameters.AddWithValue("$canonical",canonicalDestination);
        query.Parameters.AddWithValue("$destination",destinationPath);
        using var reader=query.ExecuteReader();
        var ids=new List<long>();
        while(reader.Read())ids.Add(reader.GetInt64(0));
        return ids;
    }

    public void BeginRelocationIntent(string operationId, long imageId,
        string sourcePath, string destinationPath, long targetRootId)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO file_transfer_intents
                (operation_id, image_id, source_path, destination_path,
                 target_root_id, created_utc)
            VALUES ($id, $image, $source, $destination, $root, $now);
            """;
        command.Parameters.AddWithValue("$id", operationId);
        command.Parameters.AddWithValue("$image", imageId);
        command.Parameters.AddWithValue("$source", sourcePath);
        command.Parameters.AddWithValue("$destination", destinationPath);
        command.Parameters.AddWithValue("$root", targetRootId);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<string> PendingRelocationIds()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id FROM file_transfer_intents
            ORDER BY created_utc, operation_id;
            """;
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    // Diagnostic-only projection for orphaned legacy move intents. Reading
    // this information never probes the source drive or changes a file.
    // Durable gallery-transfer packages retain their own staged receipts.
    public sealed record PendingRelocationDetail(
        string OperationId, string SourcePath, string DestinationPath);

    public IReadOnlyList<PendingRelocationDetail> PendingRelocationDetails()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id,source_path,destination_path
              FROM file_transfer_intents
             ORDER BY created_utc,operation_id;
            """;
        using var reader = command.ExecuteReader();
        var records = new List<PendingRelocationDetail>();
        while (reader.Read())
            records.Add(new PendingRelocationDetail(
                reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return records;
    }

    // Reconciliation is conservative: an unreachable NAS or both names
    // existing is NEVER treated as permission to delete an original.
    // Only a confirmed, completed move is adopted into the same catalog.
    public (int Recovered, int Unresolved) RecoverRelocations(
        IReadOnlyList<MonitoredFolder> monitored,
        CancellationToken cancellationToken = default,
        string? onlyOperationId = null)
    {
        var intents = new List<(string Id, long ImageId, string Source,
            string Destination, long RootId)>();
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT operation_id, image_id, source_path, destination_path,
                       target_root_id FROM file_transfer_intents
                WHERE $only IS NULL OR operation_id = $only
                ORDER BY created_utc;
                """;
            command.Parameters.AddWithValue("$only", (object?)onlyOperationId ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                intents.Add((reader.GetString(0), reader.GetInt64(1),
                    reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));
        }

        var recovered = 0;
        var unresolved = 0;
        foreach (var intent in intents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = monitored.FirstOrDefault(item =>
                item.Id == intent.RootId &&
                FolderExclusionRules.IsAtOrBelow(
                    intent.Destination, item.LocalPath));
            if (root is null)
            {
                unresolved++;
                continue;
            }
            try
            {
                lock (SourceFileLocks.ForPath(intent.Source))
                {
                    var sourcePresence = SourceFilePresence.Probe(intent.Source);
                    var destinationPresence =
                        SourceFilePresence.Probe(intent.Destination);
                    if (sourcePresence == FilePresence.ConfirmedMissing &&
                        destinationPresence == FilePresence.Present)
                    {
                        if (RelocateImage(intent.ImageId, intent.Source,
                            intent.Destination, root, cancellationToken,
                            intent.Id) ||
                            ConfirmRelocationAlreadyApplied(intent.Id,
                                intent.ImageId, intent.Destination))
                            recovered++;
                        else unresolved++;
                    }
                    else if (sourcePresence == FilePresence.Present &&
                             destinationPresence == FilePresence.ConfirmedMissing)
                    {
                        // The operation never reached its physical move.
                        ClearRelocationIntent(intent.Id);
                    }
                    else unresolved++;
                }
            }
            catch (Exception ex) when (ex is IOException or
                UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                unresolved++;
            }
        }
        return (recovered, unresolved);
    }

    private bool ConfirmRelocationAlreadyApplied(string operationId,
        long imageId, string destinationPath)
    {
        using var connection = _database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText =
            "SELECT 1 FROM images WHERE id=$id AND local_path=$path COLLATE NOCASE";
        query.Parameters.AddWithValue("$id", imageId);
        query.Parameters.AddWithValue("$path", destinationPath);
        if (query.ExecuteScalar() is null) return false;
        ClearRelocationIntent(operationId);
        return true;
    }

    private void ClearRelocationIntent(string operationId)
    {
        using var admission=_database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM file_transfer_intents WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", operationId);
        command.ExecuteNonQuery();
    }

    public int CountAll()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM images;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>
    /// Validate an existing selection against the catalog, not the thumbnail
    /// cache: a missing thumbnail tier must never deselect a valid source photo.
    /// A bounded IN query avoids one database round trip per selected image.
    /// </summary>
    public HashSet<long> GetExistingImageIds(IReadOnlyCollection<long> imageIds)
    {
        ArgumentNullException.ThrowIfNull(imageIds);
        var found = new HashSet<long>();
        if (imageIds.Count == 0) return found;

        using var connection = _database.OpenConnection();
        foreach (var batch in imageIds.Distinct().Chunk(400))
        {
            using var command = connection.CreateCommand();
            var parameters = new List<string>(batch.Length);
            for (var i = 0; i < batch.Length; i++)
            {
                var name = "$id" + i;
                parameters.Add(name);
                command.Parameters.AddWithValue(name, batch[i]);
            }
            command.CommandText = "SELECT id FROM images WHERE id IN (" +
                string.Join(", ", parameters) + ");";
            using var reader = command.ExecuteReader();
            while (reader.Read()) found.Add(reader.GetInt64(0));
        }
        return found;
    }

    public long? GetImageId(string canonicalPath)
    {
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM images WHERE canonical_path = $path;";
        cmd.Parameters.AddWithValue("$path", canonicalPath);
        return cmd.ExecuteScalar() is { } id ? Convert.ToInt64(id) : null;
    }

    public long? GetImagePhotoFolderId(long imageId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT photo_folder_id FROM images WHERE id = $imageId;";
        command.Parameters.AddWithValue("$imageId", imageId);
        var result = command.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }

    // One source/target folder counter after a committed transfer step. This
    // intentionally shares the COUNT/HAVING semantics of GetPhotoFolders;
    // an emptied folder disappears from the gallery, never from the disk.
    private static readonly string RawFolderExtensions = System.Text.Json.JsonSerializer.Serialize(
        CatalogMediaFormats.KnownExtensions.Where(ext => CatalogMediaFormats.IsRawPath("image"+ext)));

    public PhotoFolderSummary? GetPhotoFolderSummary(long photoFolderId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                pf.id, pf.monitored_folder_id, pf.local_path,
                pf.canonical_path, pf.display_name, COUNT(i.id) AS image_count,
                (pf.is_raw_original OR MAX(CASE WHEN i.extension COLLATE NOCASE IN (SELECT value FROM json_each($raw)) THEN 1 ELSE 0 END))
            FROM photo_folders pf
            LEFT JOIN images i ON i.photo_folder_id = pf.id
            WHERE pf.id = $photoFolderId
            GROUP BY pf.id, pf.monitored_folder_id, pf.local_path,
                     pf.canonical_path, pf.display_name
            HAVING image_count > 0;
            """;
        command.Parameters.AddWithValue("$photoFolderId", photoFolderId);
        command.Parameters.AddWithValue("$raw", RawFolderExtensions);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new PhotoFolderSummary(reader.GetInt64(0), reader.GetInt64(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt32(5), reader.GetInt64(6)!=0)
            : null;
    }

    public IReadOnlyList<PhotoFolderSummary> GetPhotoFolders()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                pf.id,
                pf.monitored_folder_id,
                pf.local_path,
                pf.canonical_path,
                pf.display_name,
                counts.image_count, (pf.is_raw_original OR counts.has_raw)
            FROM (
                SELECT photo_folder_id, COUNT(*) AS image_count,
                    MAX(CASE WHEN extension COLLATE NOCASE IN (SELECT value FROM json_each($raw)) THEN 1 ELSE 0 END) AS has_raw
                FROM images
                WHERE photo_folder_id IS NOT NULL
                GROUP BY photo_folder_id
            ) counts
            JOIN photo_folders pf ON pf.id = counts.photo_folder_id
            ORDER BY pf.canonical_path COLLATE NOCASE;
            """;

        command.Parameters.AddWithValue("$raw", RawFolderExtensions);
        using var reader = command.ExecuteReader();
        var result = new List<PhotoFolderSummary>();

        while (reader.Read())
        {
            result.Add(new PhotoFolderSummary(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5), reader.GetInt64(6)!=0));
        }

        return result;
    }

    public IReadOnlyList<GalleryImage> GetImagesPage(
        long photoFolderId,
        int offset,
        int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                photo_folder_id,
                local_path,
                canonical_path,
                file_name,
                width,
                height,
                thumbnail_path
            FROM images
            WHERE photo_folder_id = $photoFolderId
            ORDER BY file_name COLLATE NOCASE, canonical_path COLLATE NOCASE
            LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$photoFolderId", photoFolderId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);

        using var reader = command.ExecuteReader();
        var result = new List<GalleryImage>();

        while (reader.Read())
        {
            result.Add(new GalleryImage(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetString(7)));
        }

        return result;
    }
}

public sealed class CatalogScanSession : IDisposable
{
    private const int BatchSize = 250;

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _selectState;
    private readonly SqliteCommand _selectPhotoFolder;
    private readonly SqliteCommand _upsertPhotoFolder;
    private readonly SqliteCommand _updateLocation;
    private readonly SqliteCommand _updateCreatedUtc;
    private readonly SqliteCommand _upsert;
    private SqliteTransaction? _transaction;
    private IDisposable? _writeAdmission;
    private int _pendingWrites;
    private readonly HashSet<long> _pendingDerivations=[];
    private bool _disposed;
    private readonly string? _sourcePath;
    private readonly long? _folderId;
    private readonly long? _generation;
    private readonly CancellationToken _cancellationToken;

    public CatalogScanSession(SqliteConnection connection,
        string? sourcePath = null, long? folderId = null, long? generation = null,
        CancellationToken cancellationToken = default)
    {
        if ((sourcePath is null) != (folderId is null) ||
            (sourcePath is null) != (generation is null))
            throw new ArgumentException("Source fence requires source, folder ID and generation.");
        _connection = connection;
        _sourcePath = sourcePath;
        _folderId = folderId;
        _generation = generation;
        _cancellationToken = cancellationToken;

        _selectState = connection.CreateCommand();
        _selectState.CommandText =
            """
            SELECT i.file_size, i.modified_utc_ticks, i.thumbnail_path,
                   i.photo_folder_id, i.local_path,
                   EXISTS(SELECT 1 FROM image_exif x WHERE x.image_id = i.id
                       AND x.source_modified_utc_ticks = i.modified_utc_ticks
                       AND x.source_file_size = i.file_size),
                   i.created_utc_ticks,
                   (SELECT json_extract(x.exif_json, '$.SourceFile')
                      FROM image_exif x WHERE x.image_id = i.id
                        AND x.source_modified_utc_ticks = i.modified_utc_ticks
                        AND x.source_file_size = i.file_size),
                   i.import_error,
                   EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id),
                   i.content_sha256
            FROM images i WHERE i.canonical_path = $canonicalPath;
            """;
        _selectState.Parameters.Add("$canonicalPath", SqliteType.Text);

        _selectPhotoFolder = connection.CreateCommand();
        _selectPhotoFolder.CommandText = """
            SELECT id, monitored_folder_id, local_path, display_name
            FROM photo_folders WHERE canonical_path = $canonicalPath;
            """;
        _selectPhotoFolder.Parameters.Add("$canonicalPath", SqliteType.Text);

        _upsertPhotoFolder = connection.CreateCommand();
        _upsertPhotoFolder.CommandText =
            """
            INSERT INTO photo_folders (
                monitored_folder_id,
                local_path,
                canonical_path,
                display_name,
                indexed_utc
            )
            VALUES (
                $monitoredFolderId,
                $localPath,
                $canonicalPath,
                $displayName,
                $indexedUtc
            )
            ON CONFLICT(canonical_path) DO UPDATE SET
                monitored_folder_id = excluded.monitored_folder_id,
                local_path = excluded.local_path,
                display_name = excluded.display_name,
                indexed_utc = excluded.indexed_utc
            RETURNING id;
            """;
        _upsertPhotoFolder.Parameters.Add("$monitoredFolderId", SqliteType.Integer);
        _upsertPhotoFolder.Parameters.Add("$localPath", SqliteType.Text);
        _upsertPhotoFolder.Parameters.Add("$canonicalPath", SqliteType.Text);
        _upsertPhotoFolder.Parameters.Add("$displayName", SqliteType.Text);
        _upsertPhotoFolder.Parameters.Add("$indexedUtc", SqliteType.Text);

        _updateLocation = connection.CreateCommand();
        _updateLocation.CommandText =
            """
            UPDATE images
            SET
                folder_id = $folderId,
                photo_folder_id = $photoFolderId,
                local_path = $localPath
            WHERE canonical_path = $canonicalPath;
            """;
        _updateLocation.Parameters.Add("$folderId", SqliteType.Integer);
        _updateLocation.Parameters.Add("$photoFolderId", SqliteType.Integer);
        _updateLocation.Parameters.Add("$localPath", SqliteType.Text);
        _updateLocation.Parameters.Add("$canonicalPath", SqliteType.Text);

        _updateCreatedUtc = connection.CreateCommand();
        _updateCreatedUtc.CommandText = """
            UPDATE images SET created_utc_ticks = $created
            WHERE canonical_path = $path
              AND (created_utc_ticks IS NULL OR created_utc_ticks != $created);
            """;
        _updateCreatedUtc.Parameters.Add("$created", SqliteType.Integer);
        _updateCreatedUtc.Parameters.Add("$path", SqliteType.Text);

        _upsert = connection.CreateCommand();
        _upsert.CommandText =
            """
            INSERT INTO images (
                folder_id,
                photo_folder_id,
                local_path,
                canonical_path,
                file_name,
                extension,
                file_size,
                modified_utc_ticks,
                created_utc_ticks,
                width,
                height,
                thumbnail_path,
                indexed_utc, import_error, import_attempt_utc, content_sha256,import_decoder_revision
            )
            VALUES (
                $folderId,
                $photoFolderId,
                $localPath,
                $canonicalPath,
                $fileName,
                $extension,
                $fileSize,
                $modifiedUtcTicks,
                $createdUtcTicks,
                $width,
                $height,
                $thumbnailPath,
                $indexedUtc, $importError, $indexedUtc, $contentSha256,1
            )
            ON CONFLICT(canonical_path) DO UPDATE SET
                folder_id = excluded.folder_id,
                photo_folder_id = excluded.photo_folder_id,
                local_path = excluded.local_path,
                file_name = excluded.file_name,
                extension = excluded.extension,
                file_size = excluded.file_size,
                modified_utc_ticks = excluded.modified_utc_ticks,
                created_utc_ticks = excluded.created_utc_ticks,
                width = excluded.width,
                height = excluded.height,
                thumbnail_path = excluded.thumbnail_path,
                indexed_utc = excluded.indexed_utc,
                import_error = excluded.import_error,
                import_attempt_utc = excluded.import_attempt_utc,
                content_sha256 = excluded.content_sha256,
                import_decoder_revision=excluded.import_decoder_revision;
            """;

        _upsert.Parameters.Add("$folderId", SqliteType.Integer);
        _upsert.Parameters.Add("$photoFolderId", SqliteType.Integer);
        _upsert.Parameters.Add("$localPath", SqliteType.Text);
        _upsert.Parameters.Add("$canonicalPath", SqliteType.Text);
        _upsert.Parameters.Add("$fileName", SqliteType.Text);
        _upsert.Parameters.Add("$extension", SqliteType.Text);
        _upsert.Parameters.Add("$fileSize", SqliteType.Integer);
        _upsert.Parameters.Add("$modifiedUtcTicks", SqliteType.Integer);
        _upsert.Parameters.Add("$createdUtcTicks", SqliteType.Integer);
        _upsert.Parameters.Add("$width", SqliteType.Integer);
        _upsert.Parameters.Add("$height", SqliteType.Integer);
        _upsert.Parameters.Add("$thumbnailPath", SqliteType.Text);
        _upsert.Parameters.Add("$indexedUtc", SqliteType.Text);
        _upsert.Parameters.Add("$importError", SqliteType.Text);
        _upsert.Parameters.Add("$contentSha256", SqliteType.Blob);
    }

    public CatalogImageState? GetState(string canonicalPath)
    {
        ThrowIfDisposed();

        _selectState.Parameters["$canonicalPath"].Value = canonicalPath;
        using var reader = _selectState.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new CatalogImageState(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5) != 0 && (reader.IsDBNull(7) ||
                ImageExifReader.IsSameSourcePath(reader.GetString(7),
                    reader.GetString(4))),
            reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(8) ? null : reader.GetString(8))
        {
            NeedsHashVerification=reader.GetBoolean(9),
            VerificationReferenceHash=reader.GetBoolean(9)&&!reader.IsDBNull(10)?(byte[])reader.GetValue(10):null,
            ContentSha256=reader.IsDBNull(10)?null:(byte[])reader.GetValue(10)
        };
    }

    public long GetOrCreatePhotoFolder(
        long monitoredFolderId,
        string localPath,
        string canonicalPath,
        string displayName)
    {
        ThrowIfDisposed();
        _selectPhotoFolder.Parameters["$canonicalPath"].Value = canonicalPath;
        using (var existing = _selectPhotoFolder.ExecuteReader())
        {
            if (existing.Read() &&
                existing.GetInt64(1) == monitoredFolderId &&
                string.Equals(existing.GetString(2), localPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.GetString(3), displayName, StringComparison.Ordinal))
                return existing.GetInt64(0);
        }

        // An unchanged folder is a read-only lookup. Do not update indexed_utc
        // or create a SQLite write transaction for every directory on a rescan.
        EnsureTransaction();
        _upsertPhotoFolder.Parameters["$monitoredFolderId"].Value = monitoredFolderId;
        _upsertPhotoFolder.Parameters["$localPath"].Value = localPath;
        _upsertPhotoFolder.Parameters["$canonicalPath"].Value = canonicalPath;
        _upsertPhotoFolder.Parameters["$displayName"].Value = displayName;
        _upsertPhotoFolder.Parameters["$indexedUtc"].Value = DateTime.UtcNow.ToString("O");

        var id = Convert.ToInt64(_upsertPhotoFolder.ExecuteScalar());
        RegisterWrite();
        return id;
    }

    // A physical rename/move does not change picture bytes. Reassign only
    // the path/folder identity and leave thumbnail_entries/image_exif/
    // image_tags attached to the stable image ID. Runs inside ONE SQLite
    // transaction, including a replaced target's stale catalog row.
    // Auto inventory must never create a second catalog identity between the
    // file publication and the durable relocation commit. The path lock is
    // held by the caller so an intent cannot be created after this test.
    internal bool IsPendingRelocationEndpoint(string path)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = """
            SELECT 1 FROM file_transfer_intents
             WHERE source_path=$path COLLATE NOCASE OR destination_path=$path COLLATE NOCASE
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$path",path);
        return command.ExecuteScalar() is not null;
    }

    public bool RelocateImage(long imageId, string sourcePath,
        string destinationPath, MonitoredFolder targetRoot,
        string? relocationIntentId = null,long? replaceCatalogImageId = null)
    {
        ThrowIfDisposed();
        _cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException("Destination has no parent directory.",
                nameof(destinationPath));
        var canonicalDirectory =
            CatalogPathPolicy.ResolveCanonicalFullPath(targetRoot, directory);
        var canonicalDestination =
            CatalogPathPolicy.ResolveCanonicalFullPath(targetRoot, destinationPath);
        // Check the source before creating any target directory catalog row.
        long? oldPhotoFolderId;
        using (var source = _connection.CreateCommand())
        {
            source.CommandText = """
                SELECT photo_folder_id FROM images
                WHERE id = $imageId AND local_path = $source COLLATE NOCASE;
                """;
            source.Parameters.AddWithValue("$imageId", imageId);
            source.Parameters.AddWithValue("$source", sourcePath);
            var sourceFolder = source.ExecuteScalar();
            if (sourceFolder is null) return false;
            oldPhotoFolderId = sourceFolder is DBNull
                ? null : Convert.ToInt64(sourceFolder);
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (string.IsNullOrEmpty(name)) name = directory;
        var targetFolderId = GetOrCreatePhotoFolder(
            targetRoot.Id, directory, canonicalDirectory, name);
        EnsureTransaction();

        // Renames and ordinary moves may never remove another image ID.
        // Only a transfer that explicitly authorized replacement of this
        // exact catalog identity can retire it. Check again in the same
        // transaction: a conflict appearing after physical move is unresolved,
        // not permission to discard someone else's metadata.
        var conflicts=ImageCatalogRepository.RelocationConflicts(_connection,_transaction,
            imageId,destinationPath,canonicalDestination);
        if(conflicts.Any(id=>id!=replaceCatalogImageId))
        {
            RollbackPending();
            return false;
        }
        var replaced=0;
        if(conflicts.Count!=0&&replaceCatalogImageId is long approved)
        {
            using var conflict=_connection.CreateCommand();
            conflict.Transaction=_transaction;
            conflict.CommandText="DELETE FROM images WHERE id=$approved;";
            conflict.Parameters.AddWithValue("$approved",approved);
            replaced=conflict.ExecuteNonQuery();
        }

        ImageCatalogRepository.RebaseExifSource(_connection,_transaction!,sourcePath,destinationPath,imageId);

        using (var relocate = _connection.CreateCommand())
        {
            relocate.Transaction = _transaction;
            relocate.CommandText = """
                UPDATE images
                SET folder_id = $rootId,
                    photo_folder_id = $photoFolderId,
                    canonical_path = $canonical,
                    local_path = $destination,
                    file_name = $name,
                    extension = $extension,
                    indexed_utc = $now
                WHERE id = $imageId AND local_path = $source COLLATE NOCASE;
                """;
            relocate.Parameters.AddWithValue("$rootId", targetRoot.Id);
            relocate.Parameters.AddWithValue("$photoFolderId", targetFolderId);
            relocate.Parameters.AddWithValue("$canonical", canonicalDestination);
            relocate.Parameters.AddWithValue("$destination", destinationPath);
            relocate.Parameters.AddWithValue("$name", Path.GetFileName(destinationPath));
            relocate.Parameters.AddWithValue("$extension",Path.GetExtension(destinationPath).ToLowerInvariant());
            relocate.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            relocate.Parameters.AddWithValue("$imageId", imageId);
            relocate.Parameters.AddWithValue("$source", sourcePath);
            if (relocate.ExecuteNonQuery() != 1)
            {
                RollbackPending();
                return false;
            }
        }

        FaceCatalogRepository.ImageLocationChanged(_connection,_transaction!,imageId,destinationPath);

        using (var empty = _connection.CreateCommand())
        {
            empty.Transaction = _transaction;
            empty.CommandText = """
                DELETE FROM photo_folders
                WHERE id = $oldFolder AND id <> $keep
                  AND NOT EXISTS (SELECT 1 FROM images
                                  WHERE photo_folder_id = photo_folders.id);
                """;
            empty.Parameters.AddWithValue("$oldFolder",
                (object?)oldPhotoFolderId ?? DBNull.Value);
            empty.Parameters.AddWithValue("$keep", targetFolderId);
            empty.ExecuteNonQuery();
        }

        if (replaced > 0)
        {
            // Replaced target thumbnail packs are collected by the existing
            // idle maintenance, never while the user is moving files.
            using var maintenance = _connection.CreateCommand();
            maintenance.Transaction = _transaction;
            maintenance.CommandText = """
                UPDATE cache_maintenance
                SET cleanup_pending = 1,
                    request_generation = request_generation + 1
                WHERE id = 1;
                """;
            maintenance.ExecuteNonQuery();
        }
        if (relocationIntentId is not null)
        {
            using var completedIntent = _connection.CreateCommand();
            completedIntent.Transaction = _transaction;
            completedIntent.CommandText =
                "DELETE FROM file_transfer_intents WHERE operation_id=$id AND image_id=$imageId;";
            completedIntent.Parameters.AddWithValue("$id", relocationIntentId);
            completedIntent.Parameters.AddWithValue("$imageId", imageId);
            if (completedIntent.ExecuteNonQuery() != 1)
            {
                RollbackPending();
                throw new InvalidOperationException(
                    "Relocation intent is missing or has changed.");
            }
        }
        FlushPending();
        if(oldPhotoFolderId is long oldId && oldId!=targetFolderId)
            CatalogChanges.PublishPhotoFolderChanged(oldId);
        CatalogChanges.PublishPhotoFolderChanged(targetFolderId);
        return true;
    }

    public void UpdateLocation(
        string canonicalPath,
        long folderId,
        long photoFolderId,
        string localPath)
    {
        ThrowIfDisposed();
        EnsureTransaction();

        _updateLocation.Parameters["$folderId"].Value = folderId;
        _updateLocation.Parameters["$photoFolderId"].Value = photoFolderId;
        _updateLocation.Parameters["$localPath"].Value = localPath;
        _updateLocation.Parameters["$canonicalPath"].Value = canonicalPath;
        _updateLocation.ExecuteNonQuery();
        RegisterWrite();
    }

    // Old databases get their missing creation dates during ordinary scans,
    // without image decoding, EXIF reads or thumbnail re-generation.
    public void UpdateCreatedUtc(string canonicalPath, long? ticks)
    {
        if (ticks is not long created || created <= 0) return;
        ThrowIfDisposed();
        EnsureTransaction();
        _updateCreatedUtc.Parameters["$created"].Value = created;
        _updateCreatedUtc.Parameters["$path"].Value = canonicalPath;
        _updateCreatedUtc.ExecuteNonQuery();
        RegisterWrite();
    }

    // Historical catalogs may have no whole-file fingerprint. Fill only a
    // missing value for the same unchanged source revision, never overwrite
    // an existing reference or acknowledge a pending metadata transition.
    public bool TryBackfillMissingHash(string canonicalPath,byte[] fingerprint,long size,long ticks)
    {
        if(fingerprint.Length!=32)return false;
        ThrowIfDisposed();
        EnsureTransaction();
        using var cmd=_connection.CreateCommand();
        cmd.Transaction=_transaction;
        cmd.CommandText="""
            UPDATE images SET content_sha256=$hash
            WHERE canonical_path=$path AND file_size=$size AND modified_utc_ticks=$ticks
            AND import_error IS NULL AND COALESCE(length(content_sha256),0)<>32
            AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=images.id);
            """;
        cmd.Parameters.AddWithValue("$path",canonicalPath);
        cmd.Parameters.AddWithValue("$hash",fingerprint);
        cmd.Parameters.AddWithValue("$size",size);
        cmd.Parameters.AddWithValue("$ticks",ticks);
        int updated=cmd.ExecuteNonQuery();
        FlushPending();
        return updated==1;
    }

    // An old verification marker does not itself justify decoding pixels.
    // Only the exact indexed whole-file hash and revision may retire it.
    public bool TryConfirmExistingHash(string canonicalPath,byte[] fingerprint,long size,long ticks)
    {
        if(fingerprint.Length!=32)return false;
        ThrowIfDisposed();
        EnsureTransaction();
        int removed;
        using(var cmd=_connection.CreateCommand())
        {
            cmd.Transaction=_transaction;
            cmd.CommandText="""
                DELETE FROM metadata_hash_verification WHERE image_id IN
                    (SELECT id FROM images WHERE canonical_path=$path AND content_sha256=$hash
                        AND file_size=$size AND modified_utc_ticks=$ticks AND import_error IS NULL);
                """;
            cmd.Parameters.AddWithValue("$path",canonicalPath);
            cmd.Parameters.AddWithValue("$hash",fingerprint);
            cmd.Parameters.AddWithValue("$size",size);
            cmd.Parameters.AddWithValue("$ticks",ticks);
            removed=cmd.ExecuteNonQuery();
        }
        // Confirm under the same source-generation guard as ordinary import;
        // never keep this transaction open across a fallback image decode.
        FlushPending();
        return removed==1;
    }

    internal MediaDerivationRepository.MoveCandidate? FindDerivationMoveCandidate(byte[] fingerprint)
    {
        // No physical probe may run while holding the catalog write gate.
        FlushPending();
        return MediaDerivationRepository.FindMoveCandidate(_connection,_transaction,fingerprint);
    }

    internal bool HasPixelHash(byte[] source)
    {
        FlushPending();
        return PixelHashCatalog.Read(_connection,source) is not null;
    }

    internal void SavePixelHash(byte[] source,byte[] pixels)
    {
        EnsureTransaction();
        PixelHashCatalog.Record(_connection,_transaction,source,pixels);
        RegisterWrite();
    }

    public void Upsert(CatalogImageData image, byte[]? fingerprint = null)
        => Upsert(image,fingerprint,null);

    internal void Upsert(CatalogImageData image, byte[]? fingerprint,
        MediaDerivationRepository.MoveCandidate? derivationMove)
    {
        ThrowIfDisposed();
        EnsureTransaction();

        _upsert.Parameters["$folderId"].Value = image.FolderId;
        _upsert.Parameters["$photoFolderId"].Value = image.PhotoFolderId;
        _upsert.Parameters["$localPath"].Value = image.LocalPath;
        _upsert.Parameters["$canonicalPath"].Value = image.CanonicalPath;
        _upsert.Parameters["$fileName"].Value = image.FileName;
        _upsert.Parameters["$extension"].Value = image.Extension;
        _upsert.Parameters["$fileSize"].Value = image.FileSize;
        _upsert.Parameters["$modifiedUtcTicks"].Value = image.ModifiedUtcTicks;
        _upsert.Parameters["$createdUtcTicks"].Value =
            image.CreatedUtcTicks is long created && created > 0
                ? created : DBNull.Value;
        _upsert.Parameters["$width"].Value = image.Width;
        _upsert.Parameters["$height"].Value = image.Height;
        _upsert.Parameters["$thumbnailPath"].Value = image.ThumbnailPath;
        _upsert.Parameters["$indexedUtc"].Value = DateTime.UtcNow.ToString("O");
        _upsert.Parameters["$importError"].Value =
            (object?)image.ImportError ?? DBNull.Value;
        _upsert.Parameters["$contentSha256"].Value = (object?)fingerprint ?? DBNull.Value;
        _upsert.ExecuteNonQuery();
        if (derivationMove is not null && fingerprint is {Length:32})
            MediaDerivationRepository.RebindImportedMove(_connection,_transaction!,derivationMove,
                image.CanonicalPath,fingerprint);
        RegisterWrite();
    }

    public void SaveExif(string canonicalPath, long ticks, long size, ImageExifData exif)
    {
        ThrowIfDisposed();
        EnsureTransaction();
        _pendingDerivations.UnionWith(MetadataCatalogRevision.PublishImportedExif(_connection,_transaction,canonicalPath,ticks,size,exif));
        RegisterWrite();
    }

    internal bool HasTagRecord(string canonicalPath)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM images i JOIN image_tags t ON t.image_id=i.id
              WHERE i.canonical_path=$path);
            """;
        command.Parameters.AddWithValue("$path", canonicalPath);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public void SaveTags(string canonicalPath,long modifiedUtcTicks,string keywords,
        bool mergeExisting=false,bool restoreMetadata=false)
    {
        ThrowIfDisposed();
        EnsureTransaction();
        using var command=_connection.CreateCommand();
        command.Transaction=_transaction;
        command.CommandText="SELECT id FROM images WHERE canonical_path=$path AND modified_utc_ticks=$ticks;";
        command.Parameters.AddWithValue("$path",canonicalPath);
        command.Parameters.AddWithValue("$ticks",modifiedUtcTicks);
        if(command.ExecuteScalar() is long imageId)
            TagCatalogOperations.PublishImportedTags(_connection,_transaction!,imageId,
                modifiedUtcTicks,keywords,mergeExisting,restoreMetadata:restoreMetadata);
        RegisterWrite();
    }

    public void SaveBrowseLocations(
        string canonicalPath,
        long modifiedUtcTicks,
        IReadOnlyList<PackedThumbnailLocation> locations,
        int requiredTierCount)
    {
        ThrowIfDisposed();
        EnsureTransaction();
        using var image = _connection.CreateCommand();
        image.Transaction = _transaction;
        image.CommandText = "SELECT id FROM images WHERE canonical_path = $path;";
        image.Parameters.AddWithValue("$path", canonicalPath);
        var imageId = Convert.ToInt64(image.ExecuteScalar()
            ?? throw new InvalidOperationException("Bild fehlt im Katalog."));
        using var insert = _connection.CreateCommand();
        insert.Transaction = _transaction;
        insert.CommandText = @"INSERT INTO thumbnail_entries
            (image_id, tier, pack_file, byte_offset, byte_length, pixel_width,
             pixel_height, source_modified_utc_ticks)
            VALUES ($id, $tier, $pack, $offset, $length, $width, $height, $ticks)
            ON CONFLICT(image_id, tier) DO UPDATE SET
                pack_file = excluded.pack_file,
                byte_offset = excluded.byte_offset,
                byte_length = excluded.byte_length,
                pixel_width = excluded.pixel_width,
                pixel_height = excluded.pixel_height,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks;";
        foreach (var location in locations)
        {
            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("$id", imageId);
            insert.Parameters.AddWithValue("$tier", location.Tier);
            insert.Parameters.AddWithValue("$pack", location.PackFile);
            insert.Parameters.AddWithValue("$offset", location.ByteOffset);
            insert.Parameters.AddWithValue("$length", location.ByteLength);
            insert.Parameters.AddWithValue("$width", location.PixelWidth);
            insert.Parameters.AddWithValue("$height", location.PixelHeight);
            insert.Parameters.AddWithValue("$ticks", modifiedUtcTicks);
            insert.ExecuteNonQuery();
        }
        // Scanner creates every configured tier for imported/modified images.
        // Clear the persistent job within the same transaction as the entries.
        if (locations.Select(location => location.Tier).Distinct().Count() == requiredTierCount)
        {
            using var complete = _connection.CreateCommand();
            complete.Transaction = _transaction;
            complete.CommandText = "DELETE FROM browse_cache_jobs WHERE image_id = $id;";
            complete.Parameters.AddWithValue("$id", imageId);
            complete.ExecuteNonQuery();
            if (requiredTierCount == 1)
                BrowseThumbnailProfileRepository.RetireInactiveTiers(_connection, _transaction,
                    imageId, modifiedUtcTicks, locations[0].Tier);
        }
        RegisterWrite();
    }

    public void RollbackPending()
    {
        ThrowIfDisposed();

        if (_transaction is null)
        {
            return;
        }

        try { _transaction.Rollback(); }
        finally
        {
            try { _transaction.Dispose(); }
            finally { ClearTransactionState(); }
        }
    }

    private void EnsureTransaction()
    {
        if (_transaction is not null)
        {
            return;
        }

        // A session owns only the current transaction's lease; read-only
        // directory lookups and original decoding never acquire it.
        var admission=LocalDatabase.EnterCatalogWriteForConnection(_connection,token:_cancellationToken);
        try { _transaction = _connection.BeginTransaction(); }
        catch { admission.Dispose(); throw; }
        _writeAdmission=admission;
        _selectState.Transaction = _transaction;
        _selectPhotoFolder.Transaction = _transaction;
        _upsertPhotoFolder.Transaction = _transaction;
        _updateLocation.Transaction = _transaction;
        _updateCreatedUtc.Transaction = _transaction;
        _upsert.Transaction = _transaction;
        _pendingWrites = 0;
    }

    private void RegisterWrite()
    {
        _pendingWrites++;
        if (_pendingWrites >= BatchSize)
        {
            CommitBatch();
        }
    }

    // Never keep an earlier write transaction open across slow image/SMB decoding.
    public void FlushPending()
    {
        ThrowIfDisposed();
        CommitBatch();
    }

    private void CommitBatch()
    {
        if (_transaction is null) return;
        long[] changed=[];
        try
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_sourcePath is not null)
            {
                // Check in the SAME SQLite transaction as catalog mutations.
                using var guard = _connection.CreateCommand();
                guard.Transaction = _transaction;
                guard.CommandText = """
                    SELECT EXISTS(
                        SELECT 1 FROM scheduler_sources s
                        JOIN monitored_folders m ON m.canonical_path = s.canonical_path
                        WHERE s.canonical_path = $path AND s.generation = $generation
                          AND s.desired_present = 1 AND m.id = $folderId);
                    """;
                guard.Parameters.AddWithValue("$path", _sourcePath);
                guard.Parameters.AddWithValue("$generation", _generation!.Value);
                guard.Parameters.AddWithValue("$folderId", _folderId!.Value);
                if (Convert.ToInt32(guard.ExecuteScalar()) != 1)
                    throw new OperationCanceledException("Scan source generation is obsolete.");
            }
            _cancellationToken.ThrowIfCancellationRequested();
            _transaction.Commit();
            changed=_pendingDerivations.ToArray();
        }
        catch
        {
            try { _transaction.Rollback(); } catch { /* Already completed. */ }
            throw;
        }
        finally
        {
            try { _transaction.Dispose(); }
            finally { ClearTransactionState(); }
        }
        CatalogChanges.PublishDerivationsChanged(changed);
    }

    private void ClearTransactionState()
    {
        _transaction = null;
        _selectState.Transaction = null;
        _selectPhotoFolder.Transaction = null;
        _upsertPhotoFolder.Transaction = null;
        _updateLocation.Transaction = null;
        _updateCreatedUtc.Transaction = null;
        _upsert.Transaction = null;
        _pendingWrites = 0;
        _pendingDerivations.Clear();
        _writeAdmission?.Dispose();
        _writeAdmission=null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CommitBatch();
        _upsert.Dispose();
        _updateCreatedUtc.Dispose();
        _updateLocation.Dispose();
        _upsertPhotoFolder.Dispose();
        _selectPhotoFolder.Dispose();
        _selectState.Dispose();
        _connection.Dispose();
        _disposed = true;
    }
}

