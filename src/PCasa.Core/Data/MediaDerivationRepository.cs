using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

public enum MediaDerivationKind { Raw = 1, Panorama = 2 }
public sealed record RelatedMedia(long ImageId, string FileName, string LocalPath,
    MediaDerivationKind Kind, bool IsSource);

// The catalog is only the navigation projection of portable XMP provenance.
// Detached endpoints retain their verified identity for later re-import.
public sealed class MediaDerivationRepository(LocalDatabase database)
{
    internal static void Initialize(SqliteConnection connection)
    {
        using var tx=connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS derivation_assets(
                id INTEGER PRIMARY KEY,
                image_id INTEGER UNIQUE REFERENCES images(id) ON DELETE SET NULL,
                identity_key TEXT UNIQUE,
                fingerprint BLOB,
                panorama_result INTEGER NOT NULL DEFAULT 0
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
            DROP VIEW IF EXISTS image_derivation_status;
            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText="PRAGMA table_info(derivation_assets);";
        var columns=new HashSet<string>();
        using(var rows=cmd.ExecuteReader())while(rows.Read())columns.Add(rows.GetString(1));
        var portable=new List<(long Id,string Json)>();
        // Re-project already stored XMP on the schema transition. This does
        // not create or convert relationships in the original files.
        if(columns.Contains("publication_key"))
        {
            cmd.CommandText="""
                SELECT a.image_id,x.exif_json FROM derivation_assets a
                JOIN image_exif x ON x.image_id=a.image_id
                JOIN images i ON i.id=x.image_id
                WHERE x.source_modified_utc_ticks=i.modified_utc_ticks
                  AND x.source_file_size=i.file_size AND instr(x.exif_json,'urn:pcasa:')>0;
                """;
            using(var rows=cmd.ExecuteReader())while(rows.Read())portable.Add((rows.GetInt64(0),rows.GetString(1)));
        }
        // Schema invariant: only identities represented in portable metadata
        // are admissible. Old catalog-local keys and their cascading edges
        // cannot survive initialization (including initialization of backups).
        cmd.CommandText="DELETE FROM derivation_assets WHERE NOT ("+ValidIdentitySql("identity_key")+");";
        cmd.ExecuteNonQuery();
        foreach(var obsolete in new[]{"raw_developed","panorama_used","publication_key"})
        {
            if(!columns.Contains(obsolete))continue;
            cmd.CommandText="ALTER TABLE derivation_assets DROP COLUMN "+obsolete+";";
            cmd.ExecuteNonQuery();
        }
        foreach(var item in portable)ObservePortable(connection,tx,item.Id,item.Json);
        cmd.CommandText="""
            CREATE VIEW image_derivation_status AS
                SELECT a.image_id,
                    (EXISTS(SELECT 1 FROM media_derivations r JOIN derivation_assets b ON b.id=r.output_asset_id
                        WHERE r.source_asset_id=a.id AND r.kind=1 AND b.image_id IS NOT NULL) << 4) |
                    (EXISTS(SELECT 1 FROM media_derivations r JOIN derivation_assets b ON b.id=r.output_asset_id
                        WHERE r.source_asset_id=a.id AND r.kind=2 AND b.image_id IS NOT NULL) << 5) |
                    (a.panorama_result << 6) AS flags
                FROM derivation_assets a WHERE a.image_id IS NOT NULL;
            DROP TRIGGER IF EXISTS derivation_portable_identity_insert;
            DROP TRIGGER IF EXISTS derivation_portable_identity_update;
            """;
        cmd.ExecuteNonQuery();
        foreach(var (name,operation) in new[]{("insert","INSERT"),("update","UPDATE OF identity_key")})
        {
            cmd.CommandText=$"""
                CREATE TRIGGER derivation_portable_identity_{name} BEFORE {operation} ON derivation_assets
                WHEN NOT ({ValidIdentitySql("NEW.identity_key")})
                BEGIN SELECT RAISE(ABORT,'Invalid portable derivation identity'); END;
                """;
            cmd.ExecuteNonQuery();
        }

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
        tx.Commit();
    }

    private static string ValidIdentitySql(string key)=>$"""
        {key} IS NOT NULL AND (
            (length({key})=43 AND substr({key},1,11)='pcasa:uuid:' AND substr({key},12) NOT GLOB '*[^0-9a-f]*')
            OR (length({key})=77 AND substr({key},1,13)='pcasa:sha256:' AND substr({key},14) NOT GLOB '*[^0-9A-F]*'))
        """;

    internal static bool SchemaReady(SqliteConnection connection)
    {
        using var cmd=connection.CreateCommand();
        cmd.CommandText="""
            SELECT (SELECT COUNT(*) FROM pragma_table_info('derivation_assets'))=5
                AND (SELECT COUNT(*) FROM pragma_table_info('derivation_assets') WHERE name IN
                    ('id','image_id','identity_key','fingerprint','panorama_result'))=5
                AND (SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name IN
                    ('derivation_portable_identity_insert','derivation_portable_identity_update','derivation_image_insert','derivation_image_hash'))=4
                AND (SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN
                    ('idx_derivation_fingerprint','idx_images_derivation_fingerprint','idx_media_derivation_output'))=3
                AND EXISTS(SELECT 1 FROM sqlite_master WHERE type='view' AND name='image_derivation_status'
                    AND instr(sql,'a.raw_developed')=0 AND instr(sql,'r.kind=1')>0);
            """;
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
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

    // Called only for a successfully published, current EXIF revision.
    // Portable identities share the existing assets/edges, not a second catalog.
    internal static long[] ObservePortable(SqliteConnection db,SqliteTransaction? tx,long imageId,string json)
    {
        var values=PortableMediaRelations.Values(json);
        var identity=PortableMediaRelations.Identity(values);
        if(identity is null)return [];
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        object? Scalar(string sql,params (string Name,object? Value)[] args)
        {
            cmd.Parameters.Clear();cmd.CommandText=sql;
            foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value??DBNull.Value);
            return cmd.ExecuteScalar();
        }
        void Execute(string sql,params (string Name,object? Value)[] args)
        {
            cmd.Parameters.Clear();cmd.CommandText=sql;
            foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value??DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        long? Bound(long id)=>Scalar("SELECT id FROM derivation_assets WHERE image_id=$id;",("$id",id)) as long?;
        long? Named(string key)=>Scalar("SELECT id FROM derivation_assets WHERE identity_key=$key;",("$key","pcasa:"+key)) as long?;
        long Create(long? id,string key,byte[]? hash)=>Convert.ToInt64(Scalar("""
            INSERT INTO derivation_assets(image_id,identity_key,fingerprint)
            VALUES($id,$key,COALESCE((SELECT content_sha256 FROM images WHERE id=$id),$hash)) RETURNING id;
            """,("$id",id),("$key","pcasa:"+key),("$hash",hash)));
        long? Attach(long id,string key)
        {
            var named=Named(key);var bound=Bound(id);
            if(named is long occupied && Scalar("SELECT image_id FROM derivation_assets WHERE id=$id;",("$id",occupied)) is long other && other!=id)
                return null; // copied UUID: never steal or detach the currently bound identity
            // A new UUID at the same catalog path is a different file
            // identity. Never transfer the former UUID's relationships.
            if(bound is long prior && bound!=named &&
                Scalar("SELECT identity_key FROM derivation_assets WHERE id=$id;",("$id",prior)) is string oldKey &&
                oldKey.StartsWith("pcasa:uuid:",StringComparison.Ordinal))
            {
                Execute("UPDATE derivation_assets SET image_id=NULL WHERE id=$id;",("$id",prior));
                bound=null;
            }
            if(named is long n)
            {
                if(bound is long b && b!=n)
                {
                    Execute("""
                        INSERT OR IGNORE INTO media_derivations(source_asset_id,output_asset_id,kind)
                        SELECT $b,output_asset_id,kind FROM media_derivations
                        WHERE source_asset_id=$n AND output_asset_id<>$b;
                        INSERT OR IGNORE INTO media_derivations(source_asset_id,output_asset_id,kind)
                        SELECT source_asset_id,$b,kind FROM media_derivations
                        WHERE output_asset_id=$n AND source_asset_id<>$b;
                        UPDATE derivation_assets SET panorama_result=MAX(panorama_result,(SELECT panorama_result FROM derivation_assets WHERE id=$n))
                        WHERE id=$b;
                        DELETE FROM derivation_assets WHERE id=$n;
                        """,("$n",n),("$b",b));
                    named=b;
                }
                else bound=n;
            }
            var asset=bound??named;
            if(asset is null)return Create(id,key,null);
            Execute("""
                UPDATE derivation_assets SET image_id=$image,identity_key=$key,
                    fingerprint=(SELECT content_sha256 FROM images WHERE id=$image) WHERE id=$asset;
                """,("$image",id),("$key","pcasa:"+key),("$asset",asset));
            return asset;
        }
        // Preserve old and new endpoints: the developed JPG may refer to a
        // RAW original in another directory.
        long[] SourceImages(long? outputId)
        {
            if(outputId is null)return [];
            cmd.Parameters.Clear();
            cmd.CommandText="""
                SELECT DISTINCT a.image_id FROM media_derivations r
                JOIN derivation_assets a ON a.id=r.source_asset_id
                WHERE r.output_asset_id=$output AND a.image_id IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$output",outputId.Value);
            using var rows=cmd.ExecuteReader();
            var ids=new List<long>();
            while(rows.Read())ids.Add(rows.GetInt64(0));
            return ids.ToArray();
        }
        var previous=SourceImages(Bound(imageId));
        var output=Attach(imageId,identity);
        if(output is null)return [];
        // The output's verified XMP is authoritative for its inbound edges.
        Execute("DELETE FROM media_derivations WHERE output_asset_id=$id;",("$id",output));
        var sources=PortableMediaRelations.Sources(values).Distinct().ToArray();
        foreach(var (key,panorama) in sources)
        {
            if(key==identity)continue;
            long? source=Named(key);
            if(key.StartsWith("sha256:",StringComparison.Ordinal))
            {
                var hash=Convert.FromHexString(key[7..]);
                if(Scalar("SELECT id FROM images WHERE content_sha256=$hash AND (SELECT COUNT(*) FROM images WHERE content_sha256=$hash)=1;",("$hash",hash)) is long match)
                {
                    var existing=Bound(match);
                    var existingKey=existing is long asset
                        ?Scalar("SELECT identity_key FROM derivation_assets WHERE id=$id;",("$id",asset)) as string:null;
                    source=existingKey?.StartsWith("pcasa:uuid:",StringComparison.Ordinal)==true
                        ?existing:Attach(match,key)??source;
                }
                source??=Create(null,key,hash);
            }
            else source??=Create(null,key,null);
            if(source==output)continue;
            Execute("""
                INSERT OR IGNORE INTO media_derivations(source_asset_id,output_asset_id,kind)
                VALUES($source,$output,$kind);
                """,("$source",source),("$output",output),("$kind",panorama?2:1));
        }
        Execute("UPDATE derivation_assets SET panorama_result=$pan WHERE id=$id;",
            ("$id",output),("$pan",values.Contains(PortableMediaRelations.Panorama,StringComparer.Ordinal)||sources.Any(x=>x.Panorama)?1:0));
        return previous.Concat(SourceImages(output)).Append(imageId).Distinct().ToArray();
    }

    public sealed record FolderLinkPlan(int Unmatched,int Ambiguous,IReadOnlyList<(long Source,long Output)> Pairs);

    // Names are candidates, never proof of a link. The caller must persist
    // and verify XMP on each output before its catalog relation is published.
    public FolderLinkPlan PlanDevelopedFolders(string rawFolder, string outputFolder,
        Func<string,bool> isRaw, Func<string,bool> isOutput,
        Action<int,int>? progress = null, CancellationToken token = default)
    {
        using var gate=database.EnterCatalogWrite(manual:true,token:token);
        using var connection=database.OpenConnection();
        using var tx=connection.BeginTransaction();
        using var cmd=connection.CreateCommand();
        cmd.Transaction=tx;
        List<(long Id,string Name)> Read(string folder)
        {
            token.ThrowIfCancellationRequested();
            cmd.Parameters.Clear();
            cmd.CommandText="""
                SELECT i.id,i.file_name FROM images i JOIN photo_folders f ON f.id=i.photo_folder_id
                WHERE f.local_path=$folder COLLATE NOCASE;
                """;
            cmd.Parameters.AddWithValue("$folder",Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
            var result=new List<(long,string)>();
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                result.Add((rows.GetInt64(0),rows.GetString(1)));
            }
            return result;
        }
        var originals=Read(rawFolder).Where(x=>isRaw(x.Name)||isOutput(x.Name)).ToArray();
        // The folder role is independent of every individual relationship.
        // Persist it even if no matching output exists yet.
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$folder",Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawFolder)));
        cmd.CommandText="UPDATE photo_folders SET is_raw_original=1 WHERE local_path=$folder COLLATE NOCASE AND is_raw_original=0 RETURNING id;";
        var markedFolders=new List<long>();
        using(var rows=cmd.ExecuteReader())while(rows.Read())markedFolders.Add(rows.GetInt64(0));
        var outputs=Read(outputFolder).Where(x=>isOutput(x.Name)).ToArray();
        var sources=originals.ToLookup(x=>Path.GetFileNameWithoutExtension(x.Name),StringComparer.OrdinalIgnoreCase);
        var unmatched=0;var ambiguous=0;var count=0;
        var pairs=new List<(long Source,long Output)>();
        progress?.Invoke(0,outputs.Length);
        foreach(var output in outputs)
        {
            token.ThrowIfCancellationRequested();
            var candidates=sources[Path.GetFileNameWithoutExtension(output.Name)]
                .Where(x=>x.Id!=output.Id).ToArray();
            var rawMatches=candidates.Where(x=>isRaw(x.Name)).ToArray();
            var matches=rawMatches.Length>0?rawMatches:candidates;
            if(!matches.Any())unmatched++;
            else if(matches.Count()!=1)ambiguous++;
            else
            {
                var source=matches.Single();
                // Don't silently attach an already-developed output to a
                // different RAW even if its filename happens to match.
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$image",output.Id);
                cmd.Parameters.AddWithValue("$source",source.Id);
                cmd.CommandText="""
                    SELECT EXISTS(SELECT 1 FROM media_derivations d
                    JOIN derivation_assets a ON a.id=d.output_asset_id
                    JOIN derivation_assets b ON b.id=d.source_asset_id
                    WHERE a.image_id=$image AND d.kind=1 AND (b.image_id IS NULL OR b.image_id<>$source));
                    """;
                if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
                {
                    ambiguous++;progress?.Invoke(++count,outputs.Length);continue;
                }
                pairs.Add((source.Id,output.Id));
            }
            progress?.Invoke(++count,outputs.Length);
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
        gate.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(markedFolders);
        return new(unmatched,ambiguous,pairs);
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

