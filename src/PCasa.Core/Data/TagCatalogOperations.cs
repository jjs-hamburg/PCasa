using System.IO;
using System.Text.RegularExpressions;
using PCasa.App.Services;
using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

/// <summary>
/// Single SQLite owner of searchable image keywords. Image files are read only
/// when newly imported, changed, or not yet indexed; never during a search.
/// </summary>
public class TagCatalogOperations
{
    private readonly LocalDatabase _database;
    public List<FaceRegionJournal.Recorded> RegionWrites {get;}=new();
    private readonly Func<string, string?>? _readKeywords;
    private readonly Func<string, IReadOnlyList<string>, ExifToolKeywordWriter.Session,
        CancellationToken, bool>? _optimizedWrite;

    // The optional host optimization must return false before touching the
    // original. Only then may the shared ExifTool writer take over.
    public TagCatalogOperations(LocalDatabase database,
        Func<string, string?>? readKeywords = null,
        Func<string, IReadOnlyList<string>, ExifToolKeywordWriter.Session,
            CancellationToken, bool>? optimizedWrite = null)
    {
        _database = database;
        _readKeywords = readKeywords;
        _optimizedWrite = optimizedWrite;
    }

    internal static string? ReadNativeKeywords(string path)
    {
        using var reader = new ExifToolKeywordWriter.Session();
        return ReadNativeKeywords(path,reader,CancellationToken.None);
    }

    // One verified IPTC/XMP reader for all hosts. Null is a failed read,
    // never a statement about the absence of tags.
    internal static string? ReadNativeKeywords(string path,
        ExifToolKeywordWriter.Session reader,CancellationToken token)
    {
        using (SourceFileLocks.Enter(path,token))
        {
            try { return string.Join("\n",reader.Read(path,token)); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Text.Json.JsonException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            catch (NotSupportedException) { return null; }
            catch (TimeoutException) { return null; }
        }
    }

    // The scanner and the initial backfill share one revision-bound tag
    // projection. Ordinary external revisions may only ADD assignments.
    // Backfill never changes an established record. A pending explicit
    // removal wins over native metadata that has not yet been rewritten.
    internal static void PublishImportedTags(SqliteConnection db,SqliteTransaction tx,
        long imageId,long ticks,string words,bool mergeExisting,string? expectedLocalPath=null,bool restoreMetadata=false)
    {
        if(restoreMetadata)
        {
            // This is an explicit user-selected restoration, not an ordinary
            // rescan. Keep newer queued tag decisions authoritative.
            using var restore=db.CreateCommand();
            restore.Transaction=tx;
            restore.CommandText="""
                INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                SELECT id,$words,$ticks FROM images
                WHERE id=$id AND modified_utc_ticks=$ticks
                  AND NOT EXISTS(SELECT 1 FROM pending_tag_edits p WHERE p.image_id=images.id)
                ON CONFLICT(image_id) DO UPDATE SET keywords=excluded.keywords,
                   source_modified_utc_ticks=excluded.source_modified_utc_ticks;
                """;
            restore.Parameters.AddWithValue("$id",imageId);
            restore.Parameters.AddWithValue("$words",words);
            restore.Parameters.AddWithValue("$ticks",ticks);
            restore.ExecuteNonQuery();
            return;
        }
        if(!mergeExisting)
        {
            // The common initial/backfill path remains a single short
            // conditional insert, without any extra per-image queries.
            using var insert=db.CreateCommand();
            insert.Transaction=tx;
            insert.CommandText="""
                INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                SELECT id,$words,$ticks FROM images
                WHERE id=$id AND modified_utc_ticks=$ticks
                  AND ($path IS NULL OR local_path=$path COLLATE NOCASE)
                  AND NOT EXISTS(SELECT 1 FROM pending_tag_edits p WHERE p.image_id=images.id)
                ON CONFLICT(image_id) DO NOTHING;
                """;
            insert.Parameters.AddWithValue("$id",imageId);
            insert.Parameters.AddWithValue("$words",words);
            insert.Parameters.AddWithValue("$ticks",ticks);
            insert.Parameters.AddWithValue("$path",(object?)expectedLocalPath??DBNull.Value);
            insert.ExecuteNonQuery();
            return;
        }
        string? existing;
        long? tagTicks;
        using (var read=db.CreateCommand())
        {
            read.Transaction=tx;
            read.CommandText="""
                SELECT t.keywords,t.source_modified_utc_ticks,i.local_path
                FROM images i LEFT JOIN image_tags t ON t.image_id=i.id
                WHERE i.id=$id AND i.modified_utc_ticks=$ticks;
                """;
            read.Parameters.AddWithValue("$id",imageId);
            read.Parameters.AddWithValue("$ticks",ticks);
            using var row=read.ExecuteReader();
            if(!row.Read()||(expectedLocalPath is not null&&
                !string.Equals(row.GetString(2),expectedLocalPath,StringComparison.OrdinalIgnoreCase)))return;
            existing=row.IsDBNull(0)?null:row.GetString(0);
            tagTicks=row.IsDBNull(1)?null:row.GetInt64(1);
        }
        var pendingRemovals=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pending=db.CreateCommand())
        {
            pending.Transaction=tx;
            pending.CommandText="SELECT tag,desired_present FROM pending_tag_edits WHERE image_id=$id;";
            pending.Parameters.AddWithValue("$id",imageId);
            using var rows=pending.ExecuteReader();
            while(rows.Read())
            {
                if(existing is null)return; // preserve the existing intake/backfill fence
                if(!rows.GetBoolean(1))pendingRemovals.Add(rows.GetString(0));
            }
        }
        // Keep existing spelling and order; case-only differences do not
        // create duplicate assignments. No native absence can remove a tag.
        var tags=(existing??"").Split(['\n','\r'],
            StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .ToList();
        var seen=tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var tag in words.Split(['\n','\r'],
            StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            if(!pendingRemovals.Contains(tag)&&seen.Add(tag))tags.Add(tag);
        var merged=string.Join("\n",tags);
        if(existing==merged&&tagTicks==ticks)return;
        using var write=db.CreateCommand();
        write.Transaction=tx;
        write.CommandText="""
            INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
            VALUES($id,$words,$ticks)
            ON CONFLICT(image_id) DO UPDATE SET
                keywords=excluded.keywords,source_modified_utc_ticks=excluded.source_modified_utc_ticks;
            """;
        write.Parameters.AddWithValue("$id",imageId);
        write.Parameters.AddWithValue("$words",merged);
        write.Parameters.AddWithValue("$ticks",ticks);
        write.ExecuteNonQuery();
    }

    // Suggestions are derived from the existing SQLite keyword index; no
    // original photo, EXIF, thumbnail or NAS path is opened. FTS narrows
    // candidate rows before we split stored full tag phrases in managed code.
    public IReadOnlyList<string> SuggestExistingTags(string prefix,
        int maximum = 8, CancellationToken cancellationToken = default, bool registeredPeopleOnly = false)
    {
        prefix = prefix.Trim();
        if (prefix.Length == 0 && !registeredPeopleOnly) return Array.Empty<string>();
        maximum = Math.Max(1, maximum);
        bool complete = maximum == int.MaxValue;
        HashSet<string>? registered = null;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(string? tag, int weight = 1)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            tag = tag.Trim();
            if (tag.Contains(prefix, StringComparison.OrdinalIgnoreCase) &&
                (registered is null || registered.Contains(tag)))
                counts[tag] = counts.GetValueOrDefault(tag) + weight;
        }

        using var db = _database.OpenConnection();
        // A registered person without a detected or tagged photo is still
        // valid tag vocabulary. Keep the existing ranking of actual tags.
        if (registeredPeopleOnly) registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var people = db.CreateCommand())
        {
            people.CommandText = "SELECT tag FROM face_people WHERE tag_key IS NOT NULL";
            using var rows = people.ExecuteReader();
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = rows.GetString(0);
                if (!name.Contains(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (registered is not null) registered.Add(name);
                else Add(name,0);
            }
        }
        if (registered is not null)
        {
            foreach (var name in registered) counts[name] = 0;
            if (prefix.Length == 0)
                return registered.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).Take(maximum).ToArray();
        }
        // Recent and queued words are already real tag vocabulary.
        using (var recents = db.CreateCommand())
        {
            recents.CommandText = complete
                ? "SELECT tag FROM recent_tags ORDER BY last_used_utc DESC;"
                : "SELECT tag FROM recent_tags ORDER BY last_used_utc DESC LIMIT 9;";
            using var reader = recents.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                Add(reader.GetString(0), 20);
            }
        }
        using (var pending = db.CreateCommand())
        {
            pending.CommandText = complete
                ? "SELECT DISTINCT tag FROM pending_tag_edits;"
                : """
                SELECT tag FROM pending_tag_edits
                WHERE instr(lower(tag),lower($fragment)) > 0
                GROUP BY tag LIMIT 100;
                """;
            if(!complete)pending.Parameters.AddWithValue("$fragment", prefix);
            using var reader = pending.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                Add(reader.GetString(0), 2);
            }
        }
        // FTS uses token prefixes, not SQL '%' wildcard scans over 500k rows.
        // Use the last typed word so multi-word tags also match after spaces.
        var words = Regex.Matches(prefix, @"[\p{L}\p{N}_]+")
            .Select(m => m.Value).ToArray();
        if (words.Length > 0)
        {
            var term = words[^1].Replace("\"", "\"\"");
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT t.keywords FROM image_tags_fts f
                JOIN image_tags t ON t.image_id=f.rowid
                WHERE image_tags_fts MATCH $term
                """ + (complete ? ";" : " LIMIT 1000;");
            cmd.Parameters.AddWithValue("$term", "\"" + term + "\"*");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.IsDBNull(0)) continue;
                foreach (var tag in reader.GetString(0)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries |
                        StringSplitOptions.TrimEntries))
                    Add(tag);
            }
        }
        return counts.OrderByDescending(kv =>
                kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
            .Take(maximum).Select(kv => kv.Key).ToArray();
    }

    public Dictionary<long,HashSet<string>> GetKeywordsForSelection(
        IReadOnlyCollection<long> imageIds,CancellationToken token=default)
    {
        var result=new Dictionary<long,HashSet<string>>(imageIds.Count);
        foreach(var id in imageIds)result[id]=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        foreach(var batch in imageIds.Chunk(400))
        {
            token.ThrowIfCancellationRequested();
            using var cmd=db.CreateCommand();cmd.Transaction=tx;
            var parameters=batch.Select((_,i)=>"$id"+i).ToArray();
            cmd.CommandText="SELECT image_id,keywords FROM image_tags WHERE image_id IN ("+string.Join(",",parameters)+")";
            for(int i=0;i<batch.Length;i++)cmd.Parameters.AddWithValue(parameters[i],batch[i]);
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                result[rows.GetInt64(0)]=(rows.IsDBNull(1)?string.Empty:rows.GetString(1))
                    .Split(new[]{(char)10,(char)13},StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        return result;
    }

    public string? GetKeywords(long imageId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT keywords FROM image_tags WHERE image_id = $id;";
        cmd.Parameters.AddWithValue("$id", imageId);
        return cmd.ExecuteScalar() as string;
    }


    /// <summary>
    /// Update original XMP through the single ExifTool writer. A selection may
    /// pass one reusable process session; single-image callers use the same
    /// writer path. The original file remains authoritative.
    /// </summary>
    public void ChangeKeywords(long imageId, string tag, bool remove,
        ExifToolKeywordWriter.Session? writer = null,
        CancellationToken cancellationToken = default)
    {
        ChangeKeywordsLocked(imageId, tag, remove, writer, cancellationToken);
    }

    private void ChangeKeywordsLocked(long imageId, string tag, bool remove,
        ExifToolKeywordWriter.Session? writer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException("Tag fehlt.");
        cancellationToken.ThrowIfCancellationRequested();
        using var db = _database.OpenConnection();
        string path;
        long indexedSize;
        long indexedTicks;
        using (var pathCommand = db.CreateCommand())
        {
            pathCommand.CommandText =
                "SELECT local_path, file_size, modified_utc_ticks FROM images WHERE id = $id";
            pathCommand.Parameters.AddWithValue("$id", imageId);
            using var reader = pathCommand.ExecuteReader();
            if (!reader.Read())
                throw new IOException("Bild ist nicht mehr im Katalog.");
            path = reader.GetString(0);
            indexedSize = reader.GetInt64(1);
            indexedTicks = reader.GetInt64(2);
        }
        // A scheduler yield or source transfer must not race a metadata write.
        // The lock covers write + verification; never hold a global cache
        // lock across slow SMB I/O.
        using (SourceFileLocks.Enter(path, cancellationToken))
        {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!SupportsOriginalTagWrite(ext))
            throw new NotSupportedException($"Schreiben von Tags in {ext} wird nicht unterstützt.");
        // A tag edit must not invalidate pixels, EXIF or packed thumbnails.
        // Retain their cache identity only when the original file matched
        // the catalog BEFORE the edit and ExifTool preserved its mtime.
        var before = new FileInfo(path);
        var oldSize = before.Length;
        var oldTicks = before.LastWriteTimeUtc.Ticks;
        // Read the native tags using the same session that performs the
        // write, without treating missing native metadata as tag removal.
        using var ownedWriter = writer is null ? new ExifToolKeywordWriter.Session() : null;
        var session = writer ?? ownedWriter!;
        var native = session.Read(path, cancellationToken)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catalogTags = (GetKeywords(imageId) ?? "").Split(['\n','\r'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = native.Concat(catalogTags)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (remove)
            original.RemoveAll(value => value.Equals(tag, StringComparison.OrdinalIgnoreCase));
        else if (!original.Contains(tag, StringComparer.OrdinalIgnoreCase))
            original.Add(tag);
        if (native.SetEquals(original) && catalogTags.SetEquals(original)) return;
        cancellationToken.ThrowIfCancellationRequested();
        using var ownMutation = OriginalFileMutationReceipts.Begin(path);
        session.CaptureMetadataHash=true;
        var optimized=_optimizedWrite?.Invoke(path, original,session,cancellationToken)==true;
        if(!optimized)session.Write(path,original,cancellationToken);
        var hashProof=optimized?null:session.LastMetadataHash;
        // Even ExifTool -P may round a subsecond file timestamp on Windows.
        // Restore the EXACT source timestamp under the per-image write lock.
        // Otherwise the existing file scanner needlessly decodes the same
        // pixels again and rebuilds all thumbnail tiers after a tag edit.
        if (File.GetLastWriteTimeUtc(path).Ticks != oldTicks)
            File.SetLastWriteTimeUtc(path, new DateTime(oldTicks, DateTimeKind.Utc));
        // A successful ExifTool acknowledgment confirms the write. Do not
        // perform a second NAS read merely to verify the same metadata.
        var confirmed = string.Join("\n", original);

        var after = new FileInfo(path);
        var newSize = after.Length;
        var newTicks = after.LastWriteTimeUtc.Ticks;
        var metadataOnly = oldSize == indexedSize && oldTicks == indexedTicks &&
                           newTicks == oldTicks;
        // One SQLite transaction publishes the verified keywords and, only
        // for a known metadata-only edit, the changed byte size. This keeps
        // the EXISTING EXIF and thumbnail cache valid without starting a
        // redundant NAS decode/pack rebuild on a watcher notification.
        // The native edit has completed; never cancel its catalog receipt.
        using var admission=_database.EnterCatalogWrite();
        using var transaction = db.BeginTransaction();
        if (metadataOnly)
        {
            metadataOnly=MetadataCatalogRevision.TryAdvanceStamp(db,transaction,imageId,path,oldSize,oldTicks,after);
            if(metadataOnly)
                MetadataCatalogRevision.AdvanceExistingExifStamp(db,transaction,imageId,oldSize,oldTicks,newSize);
        }
        using (var update = db.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                INSERT INTO image_tags (image_id, keywords, source_modified_utc_ticks)
                SELECT id, $words, modified_utc_ticks FROM images WHERE id = $id
                ON CONFLICT(image_id) DO UPDATE SET
                    keywords = excluded.keywords,
                    source_modified_utc_ticks = excluded.source_modified_utc_ticks;
                """;
            update.Parameters.AddWithValue("$id", imageId);
            update.Parameters.AddWithValue("$words", confirmed);
            update.ExecuteNonQuery();
        }
        if (metadataOnly)
        {
            MetadataCatalogRevision.RecordVerifiedWrite(db,transaction,imageId,after,hashProof);
        }
        transaction.Commit();
        if (metadataOnly) ownMutation.Confirm(newSize, newTicks);
        }
    }

    // Immediate, durable user intent. No remote file I/O and no separate work queue.
    // Existing index and pending intent are committed atomically.
    public int QueueTagEdit(IReadOnlyList<long> imageIds, string tag, bool remove)
        => QueueTagEdits(imageIds, new[] { (Tag: tag, Remove: remove) });

    public int QueueTagEdits(IReadOnlyList<long> imageIds,
        IReadOnlyList<(string Tag, bool Remove)> edits)
        => QueueTagEdits(imageIds.Select(id =>
            (ImageId: id, Edits: edits)).ToArray());

    // All per-image edits of one OK action share ONE SQLite transaction.
    // This is the existing authoritative pending_tag_edits write path,
    // not another job queue or an additional metadata writer.
    public int QueueTagEdits(IReadOnlyList<(
        long ImageId, IReadOnlyList<(string Tag, bool Remove)> Edits)> editsByImage,
        string? ownerKey = null, IReadOnlyCollection<string>? personTags = null,bool recordFaceRegions=false)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var affected=new HashSet<long>();
        var regionCapture=recordFaceRegions?FaceRegionJournal.Images(db,tx,editsByImage.Where(x=>x.Edits.Any(e=>e.Remove)).Select(x=>x.ImageId)):null;
        var count = QueueTagEdits(db,tx,editsByImage,ownerKey,personTags,manualFaces:affected);
        if(affected.Count>0)FaceRegrouping.InvalidateSuggestions(db,tx);
        var changedFolders=count>0?CatalogChanges.AffectedPhotoFolders(db,tx,editsByImage.Select(x=>x.ImageId)):[];
        var regions=regionCapture?.Record(db,tx);
        tx.Commit();
        if(regions is not null)RegionWrites.Add(regions);
        admission.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
        if(affected.Count>0)_database.NotifyFaceMembershipCommitted(affected.ToArray());
        return count;
    }

    public static bool SupportsOriginalTagWrite(string extension)
        =>extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".arw" or ".png" or ".gif";

    internal static int QueueTagEdits(SqliteConnection db,SqliteTransaction tx,
        IReadOnlyList<(long ImageId,IReadOnlyList<(string Tag,bool Remove)> Edits)> editsByImage,
        string? ownerKey=null,IReadOnlyCollection<string>? personTags=null,HashSet<long>? manualFaces=null)
    {
        var count = 0;
        foreach (var (id, edits) in editsByImage)
        {
            foreach (var (originalTag, remove) in edits)
            {
            var tag = originalTag.Trim();
            if (tag.Length == 0) throw new ArgumentException("Tag fehlt.");
            using var read = db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = """
                SELECT i.modified_utc_ticks, COALESCE(t.keywords, ''),i.extension
                FROM images i LEFT JOIN image_tags t ON t.image_id=i.id
                WHERE i.id=$id;
                """;
            read.Parameters.AddWithValue("$id", id);
            long ticks;
            string words;
            using (var reader = read.ExecuteReader())
            {
                if (!reader.Read()||!SupportsOriginalTagWrite(reader.GetString(2))) continue;
                ticks = reader.GetInt64(0);
                words = reader.GetString(1);
            }
            var tags = words.Split(new[] { '\n', '\r' },
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if(manualFaces is not null)
            {
                // Both an explicit manual add and a remove supersede exclusive
                // face provenance. Only a remove revokes observations.
                using var provenance=db.CreateCommand();provenance.Transaction=tx;
                provenance.CommandText="DELETE FROM face_generated_tags WHERE image_id=$id AND tag_key=$key";
                provenance.Parameters.AddWithValue("$id",id);
                provenance.Parameters.AddWithValue("$key",tag.ToUpperInvariant());
                provenance.ExecuteNonQuery();
                provenance.CommandText=remove
                    ?"DELETE FROM face_manual_tags WHERE image_id=$id AND tag_key=$key"
                    :"INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key) VALUES($id,$key)";
                provenance.ExecuteNonQuery();
                if(remove)FacePersonOperations.RemoveTagAssignments(db,tx,id,tag,manualFaces);
            }
            var changed = remove
                ? tags.RemoveAll(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)) > 0
                : !tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
            if (!changed)
            {
                // A manual face confirmation may refer to a keyword already
                // projected in SQLite, but not yet written into its original.
                // Transfer only a matching outstanding intent, not provenance
                // or an unrelated pending deletion.
                if(ownerKey?.StartsWith("tags:face:",StringComparison.Ordinal)==true)
                {
                    using var promote=db.CreateCommand();promote.Transaction=tx;
                    promote.CommandText="""
                        UPDATE pending_tag_edits SET owner_key=$owner,revision=revision+1,updated_utc=$now
                        WHERE image_id=$id AND tag=$tag COLLATE NOCASE AND desired_present=$present
                          AND (owner_key IS NULL OR owner_key<>$owner);
                        """;
                    promote.Parameters.AddWithValue("$id",id);
                    promote.Parameters.AddWithValue("$tag",tag);
                    promote.Parameters.AddWithValue("$owner",ownerKey);
                    promote.Parameters.AddWithValue("$present",remove?0:1);
                    promote.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
                    promote.ExecuteNonQuery();
                }
                continue;
            }
            if (!remove) tags.Add(tag);
            using var upsert = db.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                VALUES($id,$words,$ticks)
                ON CONFLICT(image_id) DO UPDATE SET keywords=excluded.keywords,
                    source_modified_utc_ticks=excluded.source_modified_utc_ticks;
                """;
            upsert.Parameters.AddWithValue("$id", id);
            upsert.Parameters.AddWithValue("$words", string.Join("\n", tags));
            upsert.Parameters.AddWithValue("$ticks", ticks);
            upsert.ExecuteNonQuery();
            using var pending = db.CreateCommand();
            pending.Transaction = tx;
            pending.CommandText = """
                INSERT INTO pending_tag_edits(image_id,tag,desired_present,updated_utc,owner_key,base_present)
                VALUES($id,$tag,$desired,$now,$owner,$base)
                ON CONFLICT(image_id,tag) DO UPDATE SET
                    desired_present=excluded.desired_present,
                    revision=pending_tag_edits.revision+1,
                    updated_utc=excluded.updated_utc,
                    owner_key=excluded.owner_key;
                """;
            pending.Parameters.AddWithValue("$id", id);
            pending.Parameters.AddWithValue("$tag", tag);
            pending.Parameters.AddWithValue("$desired", remove ? 0 : 1);
            pending.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            pending.Parameters.AddWithValue("$owner", (object?)ownerKey ?? DBNull.Value);
            // A changed projection had the opposite membership before
            // this first pending edit. On conflict keep the original base:
            // the superseded optimistic state was not a confirmed write.
            pending.Parameters.AddWithValue("$base", remove ? 1 : 0);
            pending.ExecuteNonQuery();
            // This committed newer tag intent supersedes any previously
            // parked failure for the image. The current pending revisions
            // still own the actual original-file write.
            using (var clearFailure = db.CreateCommand())
            {
                clearFailure.Transaction = tx;
                clearFailure.CommandText = """
                    DELETE FROM original_write_failures
                     WHERE kind='tags' AND image_id=$id;
                    """;
                clearFailure.Parameters.AddWithValue("$id", id);
                clearFailure.ExecuteNonQuery();
            }
            count++;
            }
        }
        if(personTags is not null)
        {
            // Only classify an accepted add intent from this very package.
            // Retrying the first durable step is idempotent.
            var adds=editsByImage.SelectMany(x=>x.Edits)
                .Where(x=>!x.Remove).Select(x=>x.Tag.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var tag in personTags.Distinct(StringComparer.OrdinalIgnoreCase))
                if(adds.Contains(tag.Trim()))PersonTagOperations.Set(db,tx,tag,true);
        }
        return count;
    }

    // Cancellation and shutdown review can inspect the exact still-pending
    // revisions owned by this job. A later edit of the same keyword replaces
    // its owner in the same transaction as the new desired state.
    public IReadOnlyList<long> PendingImageIdsOwnedBy(string ownerKey)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT image_id FROM pending_tag_edits
             WHERE owner_key=$owner ORDER BY image_id;
            """;
        cmd.Parameters.AddWithValue("$owner", ownerKey);
        using var rows = cmd.ExecuteReader();
        var ids = new List<long>();
        while (rows.Read()) ids.Add(rows.GetInt64(0));
        return ids;
    }

    // The persisted intent table is the only source for pending-write dots.
    public IReadOnlyList<string> PendingTagPaths()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT i.local_path FROM pending_tag_edits p
            JOIN images i ON i.id=p.image_id;
            """;
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }

    public IReadOnlyList<(long Id, long ImageId, string Tag, bool Present, long Revision)>
        PendingEdits(int maximum = 512)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT rowid,image_id,tag,desired_present,revision
            FROM pending_tag_edits ORDER BY updated_utc LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", maximum);
        using var reader = cmd.ExecuteReader();
        var result = new List<(long,long,string,bool,long)>();
        while (reader.Read())
            result.Add((reader.GetInt64(0),reader.GetInt64(1),reader.GetString(2),
                reader.GetInt64(3)!=0,reader.GetInt64(4)));
        return result;
    }

    // The single SQLite intent table determines recovery, not a stale
    // immutable list from an earlier software version. Include source paths
    // so one offline volume can be skipped for this attempt while reachable
    // images on other volumes continue to be written.
    public IReadOnlyList<(long ImageId, string Path)> PendingImagePaths(
        string? ownerKey=null,bool excludeActiveFaceWrites=false)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.image_id,i.local_path
            FROM pending_tag_edits p
            JOIN images i ON i.id=p.image_id
            WHERE ($owner IS NULL OR p.owner_key=$owner)
            """;
        cmd.Parameters.AddWithValue("$owner",(object?)ownerKey??DBNull.Value);
        if(excludeActiveFaceWrites)
            cmd.CommandText+="""
                
                AND NOT EXISTS(SELECT 1 FROM scheduler_packages j
                    WHERE j.package_key=p.owner_key AND j.package_type='face-tag-write-v1'
                      AND j.state IN ('queued','running','paused','deferred'))
                """;
        cmd.CommandText+="""
            
            GROUP BY p.image_id
            ORDER BY MIN(p.updated_utc),p.image_id;
            """;
        using var reader = cmd.ExecuteReader();
        var results = new List<(long, string)>();
        while (reader.Read())
            results.Add((reader.GetInt64(0), reader.GetString(1)));
        return results;
    }

    public IReadOnlyList<(long Id, long ImageId, string Tag, bool Present, long Revision)>
        PendingEditsForImage(long imageId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT rowid,image_id,tag,desired_present,revision
              FROM pending_tag_edits WHERE image_id=$image
             ORDER BY updated_utc;
            """;
        cmd.Parameters.AddWithValue("$image", imageId);
        using var reader = cmd.ExecuteReader();
        var result = new List<(long,long,string,bool,long)>();
        while (reader.Read())
            result.Add((reader.GetInt64(0),reader.GetInt64(1),reader.GetString(2),
                reader.GetInt64(3)!=0,reader.GetInt64(4)));
        return result;
    }

    // Execute one source read and at most one write per image, regardless of
    // the number of pending tag changes. The SQLite intent table remains the
    // sole durable backlog; it is never copied into another persistent queue.
    public void ApplyPendingImageEdits(long imageId,
        IReadOnlyList<(long Id, long ImageId, string Tag, bool Present, long Revision)> edits,
        ExifToolKeywordWriter.Session writer, CancellationToken token,
        Action<string>? onFileStarting = null)
    {
        if (edits.Count == 0) return;
        token.ThrowIfCancellationRequested();
        using var db = _database.OpenConnection();
        using var pathCommand = db.CreateCommand();
        pathCommand.CommandText =
            "SELECT local_path,file_size,modified_utc_ticks FROM images WHERE id=$id";
        pathCommand.Parameters.AddWithValue("$id", imageId);
        string path;
        long indexedSize, indexedTicks;
        using (var reader = pathCommand.ExecuteReader())
        {
            if (!reader.Read()) return; // Deleted images cascade their pending work.
            path = reader.GetString(0);
            indexedSize = reader.GetInt64(1);
            indexedTicks = reader.GetInt64(2);
        }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!SupportsOriginalTagWrite(ext))
            throw new NotSupportedException($"Schreiben von Tags in {ext} wird nicht unterstützt.");
        // This reports the REAL file path before a possibly slow NAS/source
        // lock. The scheduler still owns all progress and job state.
        onFileStarting?.Invoke(path);
        using (SourceFileLocks.Enter(path, token))
        {
            // Refresh latest revisions under this image's source lock.
            // An older package's snapshot can be stale after a newer manual
            // tag edit. Silent return used to advance its durable cursor
            // while pending_tag_edits (and the folder dot) remained.
            // Coalesce all current tags for this image into ONE native write.
            var currentEdits =
                new List<(long Id, long ImageId, string Tag, bool Present, long Revision)>();
            string? catalogKeywords;
            using (var readTx = db.BeginTransaction(deferred:true))
            {
                using var check = db.CreateCommand();
                check.Transaction = readTx;
                check.CommandText = """
                    SELECT rowid,image_id,tag,desired_present,revision
                    FROM pending_tag_edits WHERE image_id=$id
                    ORDER BY updated_utc;
                    """;
                check.Parameters.AddWithValue("$id", imageId);
                using (var row = check.ExecuteReader())
                    while (row.Read())
                        currentEdits.Add((row.GetInt64(0), row.GetInt64(1),
                            row.GetString(2), row.GetInt64(3) != 0, row.GetInt64(4)));
                check.CommandText = "SELECT keywords FROM image_tags WHERE image_id=$id;";
                catalogKeywords = check.ExecuteScalar() as string;
                readTx.Commit();
            }
            if (currentEdits.Count == 0) return;
            token.ThrowIfCancellationRequested();
            var before = new FileInfo(path);
            var oldSize = before.Length;
            var oldTicks = before.LastWriteTimeUtc.Ticks;
            var sourceKeywords = writer.ReadSnapshot(path, token);
            // An earlier image edit may have removed native metadata without
            // removing the catalog assignment. A later tag write must not
            // discard those unrelated tags. Keep native additions as well,
            // then apply the explicit current removals/additions.
            var tags = sourceKeywords.Combined.Concat(
                    (catalogKeywords ?? "").Split(['\n','\r'],
                        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var changed = !sourceKeywords.Combined.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(tags);
            foreach (var edit in currentEdits)
            {
                if (edit.Present)
                {
                    if (!tags.Contains(edit.Tag, StringComparer.OrdinalIgnoreCase))
                    {
                        tags.Add(edit.Tag);
                        changed = true;
                    }
                }
                else if (tags.RemoveAll(t =>
                    t.Equals(edit.Tag, StringComparison.OrdinalIgnoreCase)) > 0)
                    changed = true;
            }
            // Also repair a previously divergent IPTC/XMP pair, even when
            // the requested keyword was already present in one of them.
            var target = tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var xmp = sourceKeywords.Xmp.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var iptc = sourceKeywords.Iptc.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fieldsDiffer = !xmp.SetEquals(target) ||
                (ext is not (".arw" or ".png" or ".gif") && !iptc.SetEquals(target)) ||
                ((ext is ".png" or ".gif") && iptc.Count>0);
            using var ownMutation = changed || fieldsDiffer
                ? OriginalFileMutationReceipts.Begin(path) : null;
            OriginalFileMutationReceipts.MetadataHashProof? hashProof=null;
            if (changed || fieldsDiffer)
            {
                token.ThrowIfCancellationRequested();
                // A native write can change the original before an error
                // or interruption is reported. Until its receipt commits,
                // do not claim a known pre-write baseline for cancellation.
                using (var uncertaintyAdmission=_database.EnterCatalogWrite(token:token))
                using (var uncertain = db.CreateCommand())
                {
                    uncertain.CommandText =
                        "UPDATE pending_tag_edits SET base_present=NULL WHERE image_id=$id;";
                    uncertain.Parameters.AddWithValue("$id", imageId);
                    uncertain.ExecuteNonQuery();
                }
                writer.CaptureMetadataHash=true;
                var optimized=_optimizedWrite?.Invoke(path,tags,writer,token)==true;
                if(!optimized)
                {
                    writer.Write(path,tags,token,knownSourceLengthBytes:oldSize);
                    hashProof=writer.LastMetadataHash;
                }
                if (File.GetLastWriteTimeUtc(path).Ticks != oldTicks)
                    File.SetLastWriteTimeUtc(path,
                        new DateTime(oldTicks, DateTimeKind.Utc));
            }
            // The physical ExifTool write is now complete. Even if a
            // higher-priority task requested a yield during those bytes,
            // checkpoint this result in SQLite before surrendering the
            // scheduler step. Otherwise the intent would be needlessly
            // replayed while an orphaned native temp might block progress.
            var after = new FileInfo(path);
            var newSize = after.Length;
            var newTicks = after.LastWriteTimeUtc.Ticks;
            using var admission=_database.EnterCatalogWrite();
            using var tx = db.BeginTransaction();
            // Preserve the optimistic projection: newer edits may have landed
            // while the source write was in progress.
            using (var done = db.CreateCommand())
            {
                done.Transaction = tx;
                done.CommandText = """
                    DELETE FROM pending_tag_edits
                    WHERE image_id=$id AND tag=$tag AND revision=$revision;
                    """;
                done.Parameters.AddWithValue("$id", imageId);
                var tagParam = done.Parameters.Add("$tag", SqliteType.Text);
                var revisionParam = done.Parameters.Add("$revision", SqliteType.Integer);
                foreach (var edit in currentEdits)
                {
                    tagParam.Value = edit.Tag;
                    revisionParam.Value = edit.Revision;
                    done.ExecuteNonQuery();
                }
            }
            // The native receipt establishes the actual original keywords.
            // Rebase newer revisions on that receipt and overlay their
            // optimistic state without losing external keyword changes.
            var projected = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
            var remaining = new List<(string Tag, bool Present)>();
            using (var pending = db.CreateCommand())
            {
                pending.Transaction = tx;
                pending.CommandText =
                    "SELECT tag,desired_present FROM pending_tag_edits WHERE image_id=$id;";
                pending.Parameters.AddWithValue("$id", imageId);
                using var rows = pending.ExecuteReader();
                while (rows.Read()) remaining.Add((rows.GetString(0), rows.GetBoolean(1)));
            }
            using (var baseline = db.CreateCommand())
            {
                baseline.Transaction = tx;
                baseline.CommandText =
                    "UPDATE pending_tag_edits SET base_present=$base WHERE image_id=$id AND tag=$tag;";
                baseline.Parameters.AddWithValue("$id", imageId);
                var tagParam = baseline.Parameters.Add("$tag", SqliteType.Text);
                var baseParam = baseline.Parameters.Add("$base", SqliteType.Integer);
                foreach (var edit in remaining)
                {
                    tagParam.Value = edit.Tag;
                    baseParam.Value = target.Contains(edit.Tag) ? 1 : 0;
                    baseline.ExecuteNonQuery();
                    if (edit.Present) projected.Add(edit.Tag);
                    else projected.Remove(edit.Tag);
                }
            }
            using (var projection = db.CreateCommand())
            {
                projection.Transaction = tx;
                projection.CommandText = """
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    VALUES($id,$words,$ticks)
                    ON CONFLICT(image_id) DO UPDATE SET
                        keywords=excluded.keywords,
                        source_modified_utc_ticks=excluded.source_modified_utc_ticks;
                    """;
                projection.Parameters.AddWithValue("$id", imageId);
                projection.Parameters.AddWithValue("$words", string.Join("\n", projected));
                projection.Parameters.AddWithValue("$ticks", newTicks);
                projection.ExecuteNonQuery();
            }
            // A keyword-only edit preserves the original timestamp. Update
            // the cached byte length so scans do not rebuild pixel caches.
            var metadataOnly=oldSize==indexedSize&&oldTicks==indexedTicks&&newTicks==oldTicks;
            if(metadataOnly)
            {
                metadataOnly=MetadataCatalogRevision.TryAdvanceStamp(db,tx,imageId,path,oldSize,oldTicks,after);
                if(metadataOnly)
                    MetadataCatalogRevision.AdvanceExistingExifStamp(db,tx,imageId,oldSize,oldTicks,newSize);
            }
            if(ownMutation is not null&&metadataOnly)
                MetadataCatalogRevision.RecordVerifiedWrite(db,tx,imageId,after,hashProof);
            tx.Commit();
            if (metadataOnly) ownMutation?.Confirm(newSize, newTicks);
        }
    }

    // Shared rollback rule for the two cancellation scopes. A recorded
    // catalog baseline is authoritative for a known, unconfirmed intent.
    // Only an uncertain native write may fall back to a read of the source.
    // A job cancellation does not read originals and must refuse uncertainty.
    internal static string RestoreTagProjection(string? catalogWords,
        IEnumerable<(string Tag, bool? BasePresent)> edits,
        IReadOnlySet<string>? nativeKeywords = null)
    {
        var tags = (catalogWords ?? "").Split(['\n','\r'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (nativeKeywords is not null) tags.UnionWith(nativeKeywords);
        foreach (var (tag, baseline) in edits)
        {
            var present = baseline ?? (nativeKeywords is not null
                ? nativeKeywords.Contains(tag)
                : throw new InvalidOperationException(
                    "Dieser Tag-Auftrag enthält bereits vorgemerkte Änderungen. " +
                    "Er darf erst nach deren sicherem Abgleich oder Verwerfen gelöscht werden."));
            if (present) tags.Add(tag);
            else tags.Remove(tag);
        }
        return string.Join("\n", tags);
    }

    /// <summary>
    /// Explicitly abandon all pending tag writes for one image. Preserve
    /// recorded catalog baselines; reconcile uncertain native writes from
    /// a read-only source snapshot. Keep unrelated catalog/native tags.
    /// If the source cannot be read or a newer revision appears, retain
    /// the pending intents and the error for review.
    /// </summary>
    public bool DiscardPendingImageEdits(long imageId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = _database.OpenConnection();
        string path;
        long indexedTicks;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT local_path,modified_utc_ticks FROM images WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", imageId);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return false;
            path = row.GetString(0);
            indexedTicks = row.GetInt64(1);
        }
        using (SourceFileLocks.Enter(path, token))
        {
            var prior = PendingEditsForImage(imageId);
            if (prior.Count == 0) return true;
            token.ThrowIfCancellationRequested();
            using var writer = new ExifToolKeywordWriter.Session();
            var snapshot = writer.ReadSnapshot(path, token);
            var nativeKeywords = snapshot.Combined.ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var admission=_database.EnterCatalogWrite(manual:true,token:token);
            using var tx = db.BeginTransaction();
            var current = new List<(string Tag,long Revision,bool? BasePresent)>();
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "SELECT tag,revision,base_present FROM pending_tag_edits WHERE image_id=$id ORDER BY updated_utc;";
                cmd.Parameters.AddWithValue("$id", imageId);
                using var rows = cmd.ExecuteReader();
                while (rows.Read()) current.Add((rows.GetString(0),rows.GetInt64(1),
                    rows.IsDBNull(2) ? null : rows.GetBoolean(2)));
            }
            var priorRevisions = prior.ToDictionary(edit => edit.Tag, edit => edit.Revision,
                StringComparer.Ordinal);
            if (current.Count != prior.Count ||
                current.Any(edit => !priorRevisions.TryGetValue(edit.Tag, out var revision) ||
                    revision != edit.Revision))
                throw new IOException("Neuere Tag-Änderungen sind eingetroffen; Verwerfen erneut bestätigen.");
            string? catalogWords;
            using (var read = db.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = """
                    SELECT t.keywords FROM images i LEFT JOIN image_tags t ON t.image_id=i.id
                    WHERE i.id=$id AND i.local_path=$path AND i.modified_utc_ticks=$ticks;
                    """;
                read.Parameters.AddWithValue("$id", imageId);
                read.Parameters.AddWithValue("$path", path);
                read.Parameters.AddWithValue("$ticks", indexedTicks);
                using var row = read.ExecuteReader();
                if (!row.Read())
                    throw new IOException("Neuere Tag-Änderungen sind eingetroffen; Verwerfen erneut bestätigen.");
                catalogWords = row.IsDBNull(0) ? null : row.GetString(0);
            }
            var originalKeywords = RestoreTagProjection(catalogWords,
                current.Select(edit => (edit.Tag, edit.BasePresent)), nativeKeywords);
            using (var update = db.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    VALUES ($id,$tags,$ticks)
                    ON CONFLICT(image_id) DO UPDATE SET
                        keywords=excluded.keywords,
                        source_modified_utc_ticks=excluded.source_modified_utc_ticks;
                    """;
                update.Parameters.AddWithValue("$id", imageId);
                update.Parameters.AddWithValue("$tags", originalKeywords);
                update.Parameters.AddWithValue("$ticks", indexedTicks);
                update.ExecuteNonQuery();
            }
            using (var delete = db.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM pending_tag_edits WHERE image_id=$id;";
                delete.Parameters.AddWithValue("$id", imageId);
                delete.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return true;
    }

    // Each comma/semicolon-separated requirement must occur as a literal
    // contiguous substring of a distinct stored tag. Token-prefix FTS
    // cannot supply complete candidates for arbitrary infixes, accents
    // or punctuation. Read only the local keyword projection, never files.
    public HashSet<string> GetFaceAssignedTagsForSelection(IReadOnlyCollection<long> ids,CancellationToken token=default)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT DISTINCT p.tag FROM face_observations f JOIN face_people p ON p.id=f.person_id
            WHERE f.image_id IN (SELECT value FROM json_each($ids)) AND f.assignment_state IN(1,2)
              AND p.tag IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var rows=cmd.ExecuteReader();
        while(rows.Read()){token.ThrowIfCancellationRequested();result.Add(rows.GetString(0));}
        rows.Close();
        // After catalog reconstruction an embedded named region is still a
        // person tag in the single-image sidebar, without inventing vectors.
        if(ids.Count==1)
        {
            cmd.Parameters.Clear();
            cmd.CommandText="""
                SELECT e.exif_json FROM image_exif e JOIN images i ON i.id=e.image_id
                WHERE e.image_id=$id AND e.source_file_size=i.file_size AND e.source_modified_utc_ticks=i.modified_utc_ticks
                """;
            cmd.Parameters.AddWithValue("$id",ids.Single());
            foreach(var region in XmpFaceRegions.Read(cmd.ExecuteScalar() as string))result.Add(region.Name);
        }
        return result;
    }

    private readonly record struct TagQueryTerm(string Text, bool Exact)
    {
        public bool Matches(string tag) => Exact
            ? string.Equals(tag, Text, StringComparison.OrdinalIgnoreCase)
            : tag.Contains(Text, StringComparison.OrdinalIgnoreCase);
    }

    private static TagQueryTerm[] ParseTagQuery(string text)
    {
        var result = new List<TagQueryTerm>();
        int position = 0;
        while (position < text.Length)
        {
            while (position < text.Length &&
                (char.IsWhiteSpace(text[position]) || text[position] is ',' or ';'))
                position++;
            if (position == text.Length) break;

            bool exact = text[position] == '"';
            string value;
            if (exact)
            {
                position++;
                var quoted = new System.Text.StringBuilder();
                bool closed = false;
                while (position < text.Length)
                {
                    char ch = text[position++];
                    if (ch != '"') { quoted.Append(ch); continue; }
                    if (position < text.Length && text[position] == '"')
                    {
                        quoted.Append('"');
                        position++;
                        continue;
                    }
                    closed = true;
                    break;
                }
                // During live typing an unfinished quote is not a broad
                // substring query. Never return unintended matches.
                if (!closed) return [];
                value = quoted.ToString().Trim();
                while (position < text.Length && char.IsWhiteSpace(text[position]))
                    position++;
                if (position < text.Length && text[position] is not (',' or ';'))
                    return [];
                if (value.Length == 0) return [];
            }
            else
            {
                int start = position;
                while (position < text.Length && text[position] is not (',' or ';'))
                    position++;
                value = text[start..position].Trim();
            }
            if (value.Length > 0 && !result.Any(term => term.Exact == exact &&
                    string.Equals(term.Text, value, StringComparison.OrdinalIgnoreCase)))
                result.Add(new TagQueryTerm(value, exact));
        }
        return result.ToArray();
    }

    public HashSet<long> SearchImageIds(string text)
        => SearchImageIdsCancelable(text, CancellationToken.None);

    public HashSet<long> SearchImageIdsCancelable(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!BooleanTextSearch.TryCompile(text,out var expression))return [];
        if(expression is not null)
        {
            var result=new HashSet<long>();
            using var connection=_database.OpenConnection();
            using var command=connection.CreateCommand();
            // The complement of a tag term includes untagged catalogue images.
            command.CommandText="SELECT i.id,COALESCE(t.keywords,'') FROM images i LEFT JOIN image_tags t ON t.image_id=i.id;";
            using var registration=token.Register(()=>command.Cancel());
            using var rows=command.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var stored=rows.GetString(1).Split(['\n','\r'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                if(expression.Matches((word,quoted)=>stored.Any(new TagQueryTerm(word,quoted).Matches)))
                    result.Add(rows.GetInt64(0));
            }
            return result;
        }
        var parts = ParseTagQuery(text);
        var matches = new HashSet<long>();
        if (parts.Length == 0) return matches;
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT image_id,keywords FROM image_tags WHERE keywords<>'';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var stored = reader.GetString(1).Split(['\n','\r'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 1)
            {
                if (stored.Any(parts[0].Matches))
                    matches.Add(reader.GetInt64(0));
                continue;
            }
            if (stored.Length < parts.Length) continue;
            // Bipartite matching preserves distinct-keyword AND semantics
            // without exponential backtracking for overlapping requirements.
            var assigned = Enumerable.Repeat(-1, stored.Length).ToArray();
            bool Assign(int part, bool[] visited)
            {
                for (int i = 0; i < stored.Length; i++)
                {
                    if (visited[i] || !parts[part].Matches(stored[i]))
                        continue;
                    visited[i] = true;
                    if (assigned[i] >= 0 && !Assign(assigned[i], visited)) continue;
                    assigned[i] = part;
                    return true;
                }
                return false;
            }
            bool all = true;
            for (int i = 0; i < parts.Length; i++)
                if (!Assign(i, new bool[stored.Length])) { all = false; break; }
            if (all) matches.Add(reader.GetInt64(0));
        }
        return matches;
    }

    /// <summary>
    /// Backfill only missing tag records, resumable by the database itself.
    /// Existing catalog assignments are independent of file revisions.
    /// No thumbnail or browse pack is rebuilt.
    /// </summary>
    public void IndexMissing(CancellationToken cancellationToken,
        Action<int>? onProgress = null)
    {
        long afterId = 0;
        var processed = 0;
        using var nativeReader=new ExifToolKeywordWriter.Session();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = new List<(long Id, string Path, long Ticks)>();
            using (var db = _database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT i.id, i.local_path, i.modified_utc_ticks
                    FROM images i
                    LEFT JOIN image_tags t ON t.image_id = i.id
                    WHERE i.id > $after
                      AND NOT EXISTS (SELECT 1 FROM pending_tag_edits p WHERE p.image_id=i.id)
                      AND t.image_id IS NULL
                    ORDER BY i.id LIMIT 32;
                    """;
                cmd.Parameters.AddWithValue("$after", afterId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    batch.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
            }
            if (batch.Count == 0) return;
            afterId = batch[^1].Id;

            var found = new List<(long Id, string Path, string Keywords, long Ticks)>();
            foreach (var image in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var words = _readKeywords is null
                    ? ReadNativeKeywords(image.Path,nativeReader,cancellationToken)
                    : _readKeywords(image.Path);
                if (words is not null)
                    found.Add((image.Id, image.Path, words, image.Ticks));
            }

            // Any network file verification belongs outside the mutation
            // lock: an unavailable share must not block catalog operations.
            var verified = new List<(long Id, string Path, string Keywords, long Ticks)>();
            foreach (var image in found)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(image.Path) &&
                        File.GetLastWriteTimeUtc(image.Path).Ticks == image.Ticks)
                        verified.Add(image);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (verified.Count > 0)
            {
                // Always acquire the catalogue mutation lock BEFORE starting
                // a SQLite write transaction. A tag write may have replaced
                // an image since the earlier metadata read.
                lock (CatalogRemovalService.CacheLock)
                {
                using var admission=_database.EnterCatalogWrite(token:cancellationToken);
                using var db = _database.OpenConnection();
                using var tx = db.BeginTransaction();
                foreach (var image in verified)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PublishImportedTags(db,tx,image.Id,image.Ticks,image.Keywords,
                        mergeExisting:false,expectedLocalPath:image.Path);
                }
                tx.Commit();
                }
            }
            processed += batch.Count;
            onProgress?.Invoke(processed);
            // Priority preemption is handled by PCasaScheduler: no artificial
            // per-batch sleep delays for a large photo library.
        }
    }
}

