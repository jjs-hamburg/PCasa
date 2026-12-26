using Microsoft.Data.Sqlite;
using PCasa.App.Services;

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
            DROP VIEW IF EXISTS image_derivation_status;
            CREATE VIEW image_derivation_status AS
                SELECT a.image_id,
                    ((CASE WHEN a.identity_key LIKE 'pcasa:%' THEN EXISTS(
                        SELECT 1 FROM media_derivations r JOIN derivation_assets b ON b.id=r.output_asset_id
                        WHERE r.source_asset_id=a.id AND r.kind=1 AND b.image_id IS NOT NULL)
                        ELSE a.raw_developed END) << 4) |
                    ((CASE WHEN a.identity_key LIKE 'pcasa:%' THEN EXISTS(
                        SELECT 1 FROM media_derivations r JOIN derivation_assets b ON b.id=r.output_asset_id
                        WHERE r.source_asset_id=a.id AND r.kind=2 AND b.image_id IS NOT NULL)
                        ELSE a.panorama_used END) << 5) |
                    (a.panorama_result << 6) AS flags
                FROM derivation_assets a WHERE a.image_id IS NOT NULL;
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

    // Called only for a successfully published, current EXIF revision.
    // Portable identities share the existing assets/edges, not a second catalog.
    internal static void ObservePortable(SqliteConnection db,SqliteTransaction? tx,long imageId,string json)
    {
        var values=PortableMediaRelations.Values(json);
        var identity=PortableMediaRelations.Identity(values);
        if(identity is null)return;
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
            if(named is long n)
            {
                var current=Scalar("SELECT image_id FROM derivation_assets WHERE id=$id;",("$id",n));
                if(current is long other && other!=id)return null; // copied UUID: never steal
                if(bound is long b && b!=n)
                {
                    Execute("""
                        INSERT OR IGNORE INTO media_derivations(source_asset_id,output_asset_id,kind)
                        SELECT $b,output_asset_id,kind FROM media_derivations
                        WHERE source_asset_id=$n AND output_asset_id<>$b;
                        INSERT OR IGNORE INTO media_derivations(source_asset_id,output_asset_id,kind)
                        SELECT source_asset_id,$b,kind FROM media_derivations
                        WHERE output_asset_id=$n AND source_asset_id<>$b;
                        UPDATE derivation_assets SET raw_developed=MAX(raw_developed,(SELECT raw_developed FROM derivation_assets WHERE id=$n)),
                            panorama_used=MAX(panorama_used,(SELECT panorama_used FROM derivation_assets WHERE id=$n)),
                            panorama_result=MAX(panorama_result,(SELECT panorama_result FROM derivation_assets WHERE id=$n))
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
        var output=Attach(imageId,identity);
        if(output is null)return;
        foreach(var (key,panorama) in PortableMediaRelations.Sources(values).Distinct())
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
                UPDATE derivation_assets SET raw_developed=MAX(raw_developed,1-$pan),
                    panorama_used=MAX(panorama_used,$pan) WHERE id=$source;
                """,("$source",source),("$output",output),("$kind",panorama?2:1),("$pan",panorama?1:0));
        }
        if(values.Contains(PortableMediaRelations.Panorama,StringComparer.Ordinal)||
            PortableMediaRelations.Sources(values).Any(x=>x.Panorama))
            Execute("UPDATE derivation_assets SET panorama_result=1 WHERE id=$id;",("$id",output));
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

    public sealed record FolderLinkResult(int Added, int Existing, int Unmatched, int Ambiguous)
    {
        public IReadOnlyList<(long Source,long Output)> Pairs { get; init; }=[];
    }

    // Explicit, additive catalog-only import. The caller supplies the same
    // RAW/output format policy as regular external developments.
    public FolderLinkResult LinkDevelopedFolders(string rawFolder, string outputFolder,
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
        var added=0;var existing=0;var unmatched=0;var ambiguous=0;var count=0;
        var affected=new HashSet<long>();
        var pairs=new List<(long Source,long Output)>();
        progress?.Invoke(0,outputs.Length);
        long Asset(long image)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$image",image);
            cmd.Parameters.AddWithValue("$key","manual:"+Guid.NewGuid().ToString("N"));
            cmd.CommandText="""
                INSERT INTO derivation_assets(image_id,identity_key,fingerprint)
                SELECT id,$key,content_sha256 FROM images WHERE id=$image
                ON CONFLICT(image_id) DO NOTHING;
                """;
            cmd.ExecuteNonQuery();
            // The partner may be restored separately into another ID domain.
            // Promote only the legacy catalog-local key, never publication keys.
            cmd.CommandText="UPDATE derivation_assets SET identity_key=$key WHERE image_id=$image AND (identity_key IS NULL OR identity_key LIKE 'source:%');";
            cmd.ExecuteNonQuery();
            cmd.CommandText="SELECT id FROM derivation_assets WHERE image_id=$image;";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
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
                var a=Asset(source.Id);var b=Asset(output.Id);
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$a",a);cmd.Parameters.AddWithValue("$b",b);
                cmd.CommandText="""
                    INSERT INTO media_derivations(source_asset_id,output_asset_id,kind)
                    VALUES($a,$b,1) ON CONFLICT DO NOTHING;
                    """;
                if(cmd.ExecuteNonQuery()==1)added++;else existing++;
                cmd.CommandText="UPDATE derivation_assets SET raw_developed=1 WHERE id=$a;";
                cmd.ExecuteNonQuery();
                affected.Add(source.Id);affected.Add(output.Id);pairs.Add((source.Id,output.Id));
            }
            progress?.Invoke(++count,outputs.Length);
        }
        token.ThrowIfCancellationRequested();
        var changed=CatalogChanges.AffectedPhotoFolders(connection,tx,affected).Concat(markedFolders).Distinct().ToArray();
        tx.Commit();
        gate.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(changed);
        return new(added,existing,unmatched,ambiguous){Pairs=pairs};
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

