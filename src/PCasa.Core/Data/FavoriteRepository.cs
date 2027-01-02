using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Favorites are catalog-only, keyed by stable image identity, never paths.
public sealed class FavoriteRepository(LocalDatabase database)
{
    public HashSet<long> ReadIds()
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT image_id FROM image_favorites";
        using var reader=cmd.ExecuteReader();
        var ids=new HashSet<long>();
        while(reader.Read())ids.Add(reader.GetInt64(0));
        return ids;
    }

    public Dictionary<long,int> ReadVirtualFolderCounts()
    {
        using var c=database.OpenConnection();using var cmd=c.CreateCommand();
        cmd.CommandText="""
            SELECT i.photo_folder_id,COUNT(*) FROM image_favorites f
            JOIN images i ON i.id=f.image_id
            JOIN favorite_folders a ON a.source_folder_id=i.photo_folder_id AND a.mode='Virtual'
            GROUP BY i.photo_folder_id
            """;
        using var rd=cmd.ExecuteReader();var counts=new Dictionary<long,int>();
        while(rd.Read())counts[rd.GetInt64(0)]=rd.GetInt32(1);
        return counts;
    }

    // Direct folder membership, independent of gallery filters or a partial
    // thumbnail projection. EXISTS stops at the first matching catalog image.
    public bool HasFavoritesInFolder(long id)
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM images i
                JOIN image_favorites f ON f.image_id=i.id
                WHERE i.photo_folder_id=$id)
            """;
        cmd.Parameters.AddWithValue("$id",id);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // Clear only favorites assigned to this direct catalog folder. Never
    // delete image rows, files, or the favorite export definition.
    public void ClearFolder(long folderId)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="DELETE FROM image_favorites WHERE image_id IN (SELECT id FROM images WHERE photo_folder_id=$id)";
        cmd.Parameters.AddWithValue("$id",folderId);
        cmd.ExecuteNonQuery();
    }

    // A virtual favorite folder is a live view of favorite flags in ONE
    // physical folder. Revalidate that identity in the write transaction.
    public HashSet<long> RemoveVirtualMemberships(long folderId,IEnumerable<long> ids)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            DELETE FROM image_favorites WHERE image_id=$id AND EXISTS (
                SELECT 1 FROM images i JOIN favorite_folders f ON f.source_folder_id=i.photo_folder_id
                WHERE i.id=$id AND i.photo_folder_id=$folder AND f.mode='Virtual'
            )
            """;
        cmd.Parameters.AddWithValue("$folder",folderId);
        var parameter=cmd.Parameters.Add("$id",SqliteType.Integer);
        var removed=new HashSet<long>();
        foreach(var id in ids.Distinct())
        {
            parameter.Value=id;
            if(cmd.ExecuteNonQuery()>0)removed.Add(id);
        }
        tx.Commit();
        return removed;
    }

    public void Set(IEnumerable<long> ids,bool favorite)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        // A catalog entry might disappear while the gesture is queued.
        // Never create a dangling favorite for a deleted image.
        cmd.CommandText=favorite
            ?"INSERT OR IGNORE INTO image_favorites(image_id) SELECT id FROM images WHERE id=$id"
            :"DELETE FROM image_favorites WHERE image_id=$id";
        var id=cmd.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Integer);
        foreach(long value in ids.Distinct())
        {id.Value=value;cmd.ExecuteNonQuery();}
        tx.Commit();
    }

    public sealed record Folder(long SourceId,string Mode,string Suffix,string? TargetPath,bool Created,string Placement="Parallel",string? CustomRoot=null)
    {
        public string? SourcePath {get;init;}
        public string? ResolvedTargetPath => TargetPath ?? (SourcePath is null ? null :
            FavoriteRepository.TargetPath(SourcePath,Suffix,Placement,CustomRoot));
        public string DisplayName => Path.GetFileName(ResolvedTargetPath) ?? Suffix;
    }
    public sealed record Source(long Id,string Path,string Name);
    public sealed record Snapshot(string SourcePath,Source[] Files);

    public Dictionary<long,Folder> ReadFolders()
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            SELECT f.source_folder_id,f.mode,f.suffix,f.target_path,f.created,f.placement,f.custom_root,p.local_path
            FROM favorite_folders f JOIN photo_folders p ON p.id=f.source_folder_id;
            """;
        using var r=cmd.ExecuteReader();
        var result=new Dictionary<long,Folder>();
        while(r.Read())
        {
            var row=new Folder(r.GetInt64(0),r.GetString(1),r.GetString(2),
                r.IsDBNull(3)?null:r.GetString(3),r.GetInt32(4)!=0,r.IsDBNull(6)?r.GetString(5):"Custom",r.IsDBNull(6)?null:r.GetString(6))
                {SourcePath=r.GetString(7)};
            result.Add(row.SourceId,row);
        }
        return result;
    }

    public Snapshot ReadSource(long id)
    {
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction(deferred:true);
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT local_path FROM photo_folders WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        var path=(string?)cmd.ExecuteScalar()??throw new IOException("Source folder no longer exists in catalog.");
        cmd.CommandText="""
            SELECT i.id,i.local_path,i.file_name FROM images i
            JOIN image_favorites f ON f.image_id=i.id
            WHERE i.photo_folder_id=$id ORDER BY i.file_name COLLATE NOCASE
            """;
        var files=new List<Source>();
        using(var r=cmd.ExecuteReader())
            while(r.Read())files.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2)));
        tx.Commit();
        return new(path,files.ToArray());
    }

    public static bool ValidSuffix(string suffix)
        =>!string.IsNullOrWhiteSpace(suffix)&&suffix.IndexOfAny(Path.GetInvalidFileNameChars())<0&&
          suffix.IndexOfAny(new[]{'<','>',':','"','/','\\','|','?','*'})<0&&
          !suffix.EndsWith(' ')&&!suffix.EndsWith('.')&&suffix.All(ch=>ch>=32);

    public static string ParallelPath(string source,string suffix)=>TargetPath(source,suffix,"Parallel");

    public static string TargetPath(string source,string suffix,string placement,string? customRoot=null)
    {
        if(!ValidSuffix(suffix)||placement is not ("Parallel" or "Subdirectory" or "Custom"))
            throw new ArgumentException("Invalid favorites folder definition.");
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var parent=placement=="Custom"?NormalizeCustomRoot(customRoot):
            placement=="Subdirectory"?full:
            Path.GetDirectoryName(full)??throw new IOException("A drive root has no sibling folder.");
        return Path.Combine(parent,Path.GetFileName(full)+suffix);
    }

    public static string NormalizeCustomRoot(string? path)
    {
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Favorites destination must be an absolute path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public Folder CreateFolder(long id,string mode,string suffix,string placement="Parallel",string? customRoot=null)
    {
        if(mode is not ("Physical" or "Virtual")||!ValidSuffix(suffix))
            throw new ArgumentException("Invalid favorites folder definition.");
        var source=ReadSource(id);
        var root=placement=="Custom"?NormalizeCustomRoot(customRoot):null;
        var target=TargetPath(source.SourcePath,suffix,placement,root);
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            INSERT INTO favorite_folders(source_folder_id,mode,suffix,target_path,placement,custom_root)
            VALUES($id,$mode,$suffix,$target,$placement,$root) ON CONFLICT(source_folder_id) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$mode",mode);
        cmd.Parameters.AddWithValue("$suffix",suffix);
        cmd.Parameters.AddWithValue("$placement",placement=="Custom"?"Parallel":placement);
        cmd.Parameters.AddWithValue("$root",(object?)root??DBNull.Value);
        cmd.Parameters.AddWithValue("$target",mode=="Physical"||root is not null?target:DBNull.Value);
        cmd.ExecuteNonQuery();
        return ReadFolders()[id];
    }

    public void RemoveVirtualFolder(long id)
        =>Write("DELETE FROM favorite_folders WHERE source_folder_id=$id AND mode='Virtual'",id);

    // Detach only the physical export bookkeeping. The original image stars,
    // catalog rows and all physical files remain untouched (including copies).
    public bool ForgetPhysicalFolder(Folder expected)
    {
        if(expected.Mode!="Physical")return false;
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();using var cmd=c.CreateCommand();
        cmd.CommandText="DELETE FROM favorite_folders WHERE source_folder_id=$id AND mode='Physical' AND target_path IS $target COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$id",expected.SourceId);
        cmd.Parameters.AddWithValue("$target",(object?)expected.TargetPath??DBNull.Value);
        return cmd.ExecuteNonQuery()==1;
    }

    private void Write(string sql,long id,string? name=null,string? hash=null)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();cmd.CommandText=sql;
        cmd.Parameters.AddWithValue("$id",id);
        if(name is not null)cmd.Parameters.AddWithValue("$name",name);
        if(hash is not null)cmd.Parameters.AddWithValue("$hash",hash);
        cmd.ExecuteNonQuery();
    }

    private Dictionary<string,string> ReadCopies(long id)
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT file_name,sha256 FROM favorite_folder_copies WHERE source_folder_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        using var r=cmd.ExecuteReader();
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        while(r.Read())result.Add(r.GetString(0),r.GetString(1));
        return result;
    }

    private static void RejectLinks(string path)
    {
        for(var item=new DirectoryInfo(path);item is not null;item=item.Parent)
            if(item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Linked directory is not a favorites export target: "+item.FullName);
    }
    private static void RejectFileLink(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Linked file is not a favorites export target: "+path);
    }
    private static string Child(string directory,string name)
    {
        if(string.IsNullOrWhiteSpace(name)||name is "." or ".."||Path.GetFileName(name)!=name||
            name.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
            throw new IOException("Invalid catalog file name: "+name);
        return Path.Combine(directory,name);
    }
    private static bool Present(string path)
    {
        return SourceFilePresence.Probe(path) switch
        {
            FilePresence.Present=>true,
            FilePresence.ConfirmedMissing=>false,
            _=>throw new IOException("Cannot verify favorites path: "+path)
        };
    }
    private static string Digest(string path)
    {
        RejectFileLink(path);
        using var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static string CopyToTemporary(Source file,string targetDirectory,CancellationToken token)
    {
        RejectFileLink(file.Path);
        var temp=Path.Combine(targetDirectory,".pcasa-favorite-"+Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            FolderTreeCopyService.CopyVerifiedFile(file.Path,temp,"favorite-copy",token);
            return temp;
        }
        catch
        {
            if(File.Exists(temp)){File.SetAttributes(temp,FileAttributes.Normal);File.Delete(temp);}
            throw;
        }
    }

    // Only the explicit operation updates physical folders. Never infer ownership
    // of an existing directory or of files not recorded in the catalog.
    // The scheduler serializes this service with ordinary catalog file work.
    public string SynchronizePhysical(long id,CancellationToken token,Action<int,int,string>? progress=null,bool convertVirtual=false)
    {
        var definition=ReadFolders().GetValueOrDefault(id)??throw new IOException("Favorites folder removed.");
        if(definition.Mode!="Physical"&&!(convertVirtual&&definition.Mode=="Virtual"))
            throw new InvalidOperationException("Not a physical favorites folder.");
        var snapshot=ReadSource(id);
        var target=definition.TargetPath??TargetPath(snapshot.SourcePath,definition.Suffix,definition.Placement,definition.CustomRoot);
        bool moved=!string.Equals(target,TargetPath(snapshot.SourcePath,definition.Suffix,definition.Placement,definition.CustomRoot),StringComparison.OrdinalIgnoreCase);
        if(FolderExclusionRules.IsAtOrBelow(snapshot.SourcePath,target))
            throw new IOException("Favorites destination contains the source folder.");
        // Never create a new destination at a stale recorded path. A moved
        // existing export must still contain evidence of its managed copies.
        if(moved&&!definition.Created)
            throw new IOException("The source folder was moved; the recorded export is no longer at its configured destination.");
        if(!Directory.Exists(snapshot.SourcePath))throw new IOException("Source folder is unavailable.");
        RejectLinks(snapshot.SourcePath);
        var parent=Path.GetDirectoryName(target)!;
        RejectLinks(parent);
        token.ThrowIfCancellationRequested();
        if(!definition.Created)
        {
            if(Present(target))
                throw new IOException("Favorites destination already exists: "+target);
            // A unique empty staging directory and an atomic no-overwrite rename.
            var stage=Path.Combine(parent,".pcasa-favorite-"+Guid.NewGuid().ToString("N")+".tmp");
            Directory.CreateDirectory(stage);
            try{Directory.Move(stage,target);}
            finally{if(Directory.Exists(stage))Directory.Delete(stage,false);}
            Write("UPDATE favorite_folders SET created=1 WHERE source_folder_id=$id",id);
        }
        if(!Directory.Exists(target))throw new IOException("Favorites destination is unavailable: "+target);
        RejectLinks(target);
        var copies=ReadCopies(id);
        if(moved&&!copies.Any(pair=>File.Exists(Child(target,pair.Key))&&
            string.Equals(Digest(Child(target,pair.Key)),pair.Value,StringComparison.Ordinal)))
            throw new IOException("The relocated favorites destination cannot be verified. Detach the old definition before creating a new export.");
        var wanted=snapshot.Files.ToDictionary(f=>f.Name,StringComparer.OrdinalIgnoreCase);
        // Preflight ownership before the first removal. Existing unmanaged
        // files are never adopted or overwritten, even if names match.
        foreach(var pair in copies)
        {
            var path=Child(target,pair.Key);
            if(Present(path)&&!string.Equals(Digest(path),pair.Value,StringComparison.Ordinal))
                throw new IOException("A managed favorites copy was modified: "+path);
        }
        foreach(var file in snapshot.Files)
        {
            var dest=Child(target,file.Name);
            if(!string.Equals(Path.GetFullPath(file.Path),Path.GetFullPath(Child(snapshot.SourcePath,file.Name)),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Favorite source no longer belongs to the folder: "+file.Path);
            if(!copies.ContainsKey(file.Name)&&Present(dest))
                throw new IOException("An unmanaged destination file already exists: "+dest);
        }
        int done=0,total=snapshot.Files.Length+copies.Keys.Count(name=>!wanted.ContainsKey(name));
        foreach(var file in snapshot.Files)
        {
            token.ThrowIfCancellationRequested();
            var dest=Child(target,file.Name);
            using var pairLock=SourceFileLocks.EnterPair(file.Path,dest,token);
            if(!Present(dest))
            {
                var temp=CopyToTemporary(file,target,token);
                try
                {
                    var hash=Digest(temp);
                    // The atomic no-overwrite move must succeed before the
                    // catalog can claim the copy. A crash before the receipt
                    // leaves an unmanaged collision, never permission to delete.
                    File.Move(temp,dest,false);
                    Write("INSERT INTO favorite_folder_copies(source_folder_id,file_name,sha256) VALUES($id,$name,$hash) ON CONFLICT(source_folder_id,file_name) DO UPDATE SET sha256=excluded.sha256",id,file.Name,hash);
                }
                finally{if(File.Exists(temp)){File.SetAttributes(temp,FileAttributes.Normal);File.Delete(temp);}}
            }
            else if(!copies.TryGetValue(file.Name,out var existingHash)||Digest(dest)!=existingHash)
                throw new IOException("Destination ownership changed during favorites update: "+dest);
            progress?.Invoke(++done,total,dest);
        }
        foreach(var pair in copies.Where(p=>!wanted.ContainsKey(p.Key)))
        {
            token.ThrowIfCancellationRequested();
            var dest=Child(target,pair.Key);
            using var destinationLock=SourceFileLocks.Enter(dest,token);
            if(Present(dest))
            {
                // Detach by atomic rename, then check the detached bytes again
                // before deletion; a concurrent edit must not be destroyed.
                if(Digest(dest)!=pair.Value)throw new IOException("Modified favorites copy: "+dest);
                var retired=Path.Combine(target,".pcasa-favorite-"+Guid.NewGuid().ToString("N")+".tmp");
                File.Move(dest,retired,false);
                try
                {
                    if(Digest(retired)!=pair.Value)throw new IOException("Modified favorites copy: "+dest);
                    File.Delete(retired);
                }
                catch
                {
                    if(!File.Exists(dest)&&File.Exists(retired))File.Move(retired,dest,false);
                    throw;
                }
            }
            Write("DELETE FROM favorite_folder_copies WHERE source_folder_id=$id AND file_name=$name",id,pair.Key);
            progress?.Invoke(++done,total,dest);
        }
        if(convertVirtual)
        {
            using var gate=database.EnterCatalogWrite(manual:true);
            using var c=database.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="UPDATE favorite_folders SET mode='Physical',target_path=$target WHERE source_folder_id=$id AND mode='Virtual'";
            cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$target",target);cmd.ExecuteNonQuery();
        }
        return target;
    }

    // Explorer receives an ordinary folder containing independent copies,
    // not virtual paths, links or the original image locations.
    public string MaterializeVirtual(long id,string stagingRoot,CancellationToken token)
    {
        var definition=ReadFolders().GetValueOrDefault(id)??throw new IOException("Favorites folder removed.");
        if(definition.Mode!="Virtual")throw new InvalidOperationException("Not a virtual favorites folder.");
        var snapshot=ReadSource(id);
        var name=Path.GetFileName(definition.CustomRoot is not null?definition.TargetPath!:
            TargetPath(snapshot.SourcePath,definition.Suffix,definition.Placement,definition.CustomRoot));
        var target=Path.Combine(stagingRoot,name);
        Directory.CreateDirectory(target);
        foreach(var file in snapshot.Files)
        {
            token.ThrowIfCancellationRequested();
            if(!string.Equals(Path.GetFullPath(file.Path),Path.GetFullPath(Child(snapshot.SourcePath,file.Name)),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Favorite source no longer belongs to the folder: "+file.Path);
            using var sourceLock=SourceFileLocks.Enter(file.Path,token);
            var temp=CopyToTemporary(file,target,token);
            try{File.Move(temp,Child(target,file.Name),false);}
            finally{if(File.Exists(temp)){File.SetAttributes(temp,FileAttributes.Normal);File.Delete(temp);}}
        }
        return target;
    }
}
