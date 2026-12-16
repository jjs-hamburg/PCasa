using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

public enum MediaDerivationKind { Raw = 1, Panorama = 2 }
public sealed record RelatedMedia(long ImageId, string FileName, string LocalPath,
    MediaDerivationKind Kind, bool IsSource);

// Catalog IDs own live relationships. A detached endpoint has no active
// navigation target, but retains its last verified fingerprint so an ordinary
// import can recover a unique identity. No original, sidecar or queue is used.
public sealed class MediaDerivationRepository(LocalDatabase database)
{
    internal static void Initialize(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS derivation_assets(
                id INTEGER PRIMARY KEY,
                image_id INTEGER UNIQUE REFERENCES images(id) ON DELETE SET NULL,
                identity_key TEXT UNIQUE,
                fingerprint BLOB,
                raw_developed INTEGER NOT NULL DEFAULT 0,
                panorama_used INTEGER NOT NULL DEFAULT 0,
                panorama_result INTEGER NOT NULL DEFAULT 0,
                publication_key TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_derivation_fingerprint ON derivation_assets(fingerprint);
            CREATE INDEX IF NOT EXISTS idx_images_derivation_fingerprint
                ON images(content_sha256) WHERE content_sha256 IS NOT NULL;
            CREATE TABLE IF NOT EXISTS media_derivations(
                source_asset_id INTEGER NOT NULL REFERENCES derivation_assets(id) ON DELETE CASCADE,
                output_asset_id INTEGER NOT NULL REFERENCES derivation_assets(id) ON DELETE CASCADE,
                kind INTEGER NOT NULL CHECK(kind IN (1,2)),
                CHECK(source_asset_id<>output_asset_id),
                PRIMARY KEY(source_asset_id,output_asset_id,kind)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_media_derivation_output
                ON media_derivations(output_asset_id,kind,source_asset_id);
            CREATE VIEW IF NOT EXISTS image_derivation_status AS
                SELECT image_id,(raw_developed << 4) | (panorama_used << 5) |
                    (panorama_result << 6) AS flags
                FROM derivation_assets WHERE image_id IS NOT NULL;
            """;
        cmd.ExecuteNonQuery();

        // Never attach an existing copy while its source is still catalogued.
        // Re-import after confirmed removal can attach only one matching
        // detached endpoint to one matching image. Null/unknown hashes do not
        // constitute identity. The normal scanner handles the add-first case.
        const string bind = """
            UPDATE derivation_assets SET image_id=NEW.id
                WHERE image_id IS NULL AND fingerprint=NEW.content_sha256
                AND (SELECT COUNT(*) FROM derivation_assets WHERE fingerprint=NEW.content_sha256)=1
                AND (SELECT COUNT(*) FROM images WHERE content_sha256=NEW.content_sha256)=1
                AND NOT EXISTS(SELECT 1 FROM derivation_assets WHERE image_id=NEW.id);
            """;
        cmd.CommandText = """
            CREATE TRIGGER IF NOT EXISTS derivation_image_insert AFTER INSERT ON images
            WHEN length(NEW.content_sha256)=32 BEGIN
            """ + "\n" + bind + "\nEND;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            CREATE TRIGGER IF NOT EXISTS derivation_image_hash AFTER UPDATE OF content_sha256 ON images
            WHEN length(NEW.content_sha256)=32 AND NEW.content_sha256 IS NOT OLD.content_sha256 BEGIN
            UPDATE derivation_assets SET fingerprint=NEW.content_sha256 WHERE image_id=NEW.id;
            """ + "\n" + bind + "\nEND;";
        cmd.ExecuteNonQuery();
    }

    // Before opening the scan's write transaction, identify only an otherwise
    // unambiguous currently bound predecessor. The caller checks confirmed
    // absence using the existing filesystem truth policy, not File.Exists.
    internal sealed record MoveCandidate(long AssetId, long ImageId, string Path, string Root);
    internal static MoveCandidate? FindMoveCandidate(SqliteConnection connection,
        SqliteTransaction? transaction, byte[] fingerprint)
    {
        using var cmd=connection.CreateCommand();
        cmd.Transaction=transaction;
        cmd.CommandText="""
            SELECT a.id,i.id,i.local_path,f.local_path
            FROM derivation_assets a JOIN images i ON i.id=a.image_id
            JOIN monitored_folders f ON f.id=i.folder_id
            WHERE a.fingerprint=$hash AND i.content_sha256=$hash
              AND (SELECT COUNT(*) FROM derivation_assets WHERE fingerprint=$hash)=1
              AND (SELECT COUNT(*) FROM images WHERE content_sha256=$hash)=1;
            """;
        cmd.Parameters.AddWithValue("$hash",fingerprint);
        using var reader=cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0),reader.GetInt64(1),
            reader.GetString(2),reader.GetString(3)) : null;
    }

    internal static void RebindImportedMove(SqliteConnection connection,
        SqliteTransaction transaction, MoveCandidate move, string canonicalPath, byte[] fingerprint)
    {
        using var cmd=connection.CreateCommand();
        cmd.Transaction=transaction;
        cmd.CommandText="""
            UPDATE derivation_assets
            SET image_id=(SELECT id FROM images WHERE canonical_path=$path AND content_sha256=$hash)
            WHERE id=$asset AND image_id=$old AND fingerprint=$hash
              AND EXISTS(SELECT 1 FROM images WHERE canonical_path=$path AND content_sha256=$hash AND id<>$old)
              AND (SELECT COUNT(*) FROM images WHERE content_sha256=$hash)=2
              AND (SELECT COUNT(*) FROM derivation_assets WHERE fingerprint=$hash)=1
              AND NOT EXISTS(SELECT 1 FROM derivation_assets WHERE image_id=
                  (SELECT id FROM images WHERE canonical_path=$path));
            """;
        cmd.Parameters.AddWithValue("$asset",move.AssetId);
        cmd.Parameters.AddWithValue("$old",move.ImageId);
        cmd.Parameters.AddWithValue("$path",canonicalPath);
        cmd.Parameters.AddWithValue("$hash",fingerprint);
        cmd.ExecuteNonQuery();
    }

    public void RecordPublication(string publicationKey, IReadOnlyList<long> sourceIds,
        IReadOnlyList<string?> sourceHashes, long? outputId, string outputHash,
        MediaDerivationKind kind, CancellationToken token=default)
    {
        using var gate=database.EnterCatalogWrite(manual:true,token:token);
        using var connection=database.OpenConnection();
        using var tx=connection.BeginTransaction();
        using var cmd=connection.CreateCommand();
        cmd.Transaction=tx;
        object? Scalar(string sql, params (string Name,object? Value)[] values)
        {
            cmd.Parameters.Clear(); cmd.CommandText=sql;
            foreach(var (name,value) in values)cmd.Parameters.AddWithValue(name,value??DBNull.Value);
            return cmd.ExecuteScalar();
        }
        void Execute(string sql, params (string Name,object? Value)[] values)
        {
            cmd.Parameters.Clear(); cmd.CommandText=sql;
            foreach(var (name,value) in values)cmd.Parameters.AddWithValue(name,value??DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        long Asset(long? imageId,string key,byte[]? hash,bool recoverSource)
        {
            // Validate catalog existence; a source can disappear during the
            // external session. A unique current match can restore its identity.
            if(imageId is long id)
            {
                if(Scalar("SELECT id FROM derivation_assets WHERE image_id=$id;",("$id",id)) is long existing)
                    return existing;
                var stored=Scalar("SELECT content_sha256 FROM images WHERE id=$id;",("$id",id));
                if(stored is null)imageId=null;
                else if(stored is byte[] valid && valid.Length==32)hash=valid;
            }
            if(Scalar("SELECT id FROM derivation_assets WHERE identity_key=$key;",("$key",key)) is long prior)
                return prior;
            if(recoverSource && imageId is null && hash is {Length:32})
            {
                if(Scalar("SELECT id FROM derivation_assets WHERE fingerprint=$hash AND (SELECT COUNT(*) FROM derivation_assets WHERE fingerprint=$hash)=1 AND (SELECT COUNT(*) FROM images WHERE content_sha256=$hash)<=1;",
                    ("$hash",hash)) is long known)
                    return known;
                if(Scalar("SELECT id FROM images WHERE content_sha256=$hash AND (SELECT COUNT(*) FROM images WHERE content_sha256=$hash)=1;",
                    ("$hash",hash)) is long found)imageId=found;
                if(imageId is long matched && Scalar("SELECT id FROM derivation_assets WHERE image_id=$id;",("$id",matched)) is long bound)
                    return bound;
            }
            return Convert.ToInt64(Scalar("""
                INSERT INTO derivation_assets(image_id,identity_key,fingerprint)
                VALUES($id,$key,$hash) RETURNING id;
                """,("$id",imageId),("$key",key),("$hash",hash)));
        }
        token.ThrowIfCancellationRequested();
        var output=Asset(outputId,"output:"+publicationKey,Convert.FromHexString(outputHash),false);
        var affectedAssets=new HashSet<long>{output};
        if(!string.Equals(Scalar("SELECT publication_key FROM derivation_assets WHERE id=$id;",("$id",output)) as string,
            publicationKey,StringComparison.Ordinal))
        {
            // Replacing a result changes its inbound relationships but not
            // the historical development/use status of the previous sources.
            Execute("DELETE FROM media_derivations WHERE output_asset_id=$id;",("$id",output));
            Execute("""
                UPDATE derivation_assets SET publication_key=$key,fingerprint=$hash,
                    panorama_result=$pan WHERE id=$id;
                """,("$key",publicationKey),("$hash",Convert.FromHexString(outputHash)),
                ("$pan",kind==MediaDerivationKind.Panorama?1:0),("$id",output));
        }
        for(var i=0;i<sourceIds.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var hash=i<sourceHashes.Count && sourceHashes[i] is {Length:64} value
                ? Convert.FromHexString(value) : null;
            var source=Asset(sourceIds[i],"source:"+sourceIds[i],hash,true);
            if(source==output)continue;
            affectedAssets.Add(source);
            Execute("""
                INSERT INTO media_derivations(source_asset_id,output_asset_id,kind)
                VALUES($source,$output,$kind) ON CONFLICT DO NOTHING;
                """,("$source",source),("$output",output),("$kind",(int)kind));
            Execute("""
                UPDATE derivation_assets SET
                    raw_developed=CASE WHEN $kind=1 THEN 1 ELSE raw_developed END,
                    panorama_used=CASE WHEN $kind=2 THEN 1 ELSE panorama_used END
                WHERE id=$source;
                """,("$source",source),("$kind",(int)kind));
        }
        token.ThrowIfCancellationRequested();
        cmd.Parameters.Clear();
        cmd.CommandText="""
            SELECT DISTINCT i.photo_folder_id FROM derivation_assets a
            JOIN images i ON i.id=a.image_id
            WHERE a.id IN (SELECT value FROM json_each($assets)) AND i.photo_folder_id IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("$assets",System.Text.Json.JsonSerializer.Serialize(affectedAssets));
        var changedFolders=new List<long>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read())changedFolders.Add(rows.GetInt64(0));
        tx.Commit();
        gate.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
    }

    public IReadOnlyList<RelatedMedia> Related(long imageId)
    {
        using var connection=database.OpenConnection();
        using var cmd=connection.CreateCommand();
        cmd.CommandText="""
            SELECT i.id,i.file_name,i.local_path,r.kind,0 AS is_source
            FROM derivation_assets a JOIN media_derivations r ON r.source_asset_id=a.id
            JOIN derivation_assets b ON b.id=r.output_asset_id JOIN images i ON i.id=b.image_id
            WHERE a.image_id=$id
            UNION ALL
            SELECT i.id,i.file_name,i.local_path,r.kind,1 AS is_source
            FROM derivation_assets a JOIN media_derivations r ON r.output_asset_id=a.id
            JOIN derivation_assets b ON b.id=r.source_asset_id JOIN images i ON i.id=b.image_id
            WHERE a.image_id=$id
            ORDER BY kind,is_source,file_name COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        using var reader=cmd.ExecuteReader();
        var result=new List<RelatedMedia>();
        while(reader.Read())result.Add(new(reader.GetInt64(0),reader.GetString(1),
            reader.GetString(2),(MediaDerivationKind)reader.GetInt32(3),reader.GetInt32(4)!=0));
        return result;
    }
}
