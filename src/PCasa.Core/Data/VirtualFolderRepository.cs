using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Virtual membership is independent of paths and never owns physical files.
public sealed class VirtualFolderRepository(LocalDatabase database)
{
    public sealed record Folder(string Id, string? ParentId, string Name);
    public sealed record Entry(long ImageId, string RelativeDirectory, string FileName);
    public sealed record Plan(Folder[] Folders, Entry[] Entries);
    public sealed record PortableImage(string FolderId,string CanonicalPath,string LocalPath,string? Sha256);
    public sealed record PortableAlbum(int Version,Folder[] Folders,PortableImage[] Images);
    public sealed record ImportResult(int Folders,int References,int Pending);

    private const string Subtree = """
        WITH RECURSIVE tree(id) AS (
          SELECT id FROM virtual_folders WHERE id=$root OR ($root='' AND parent_id IS NULL)
          UNION ALL SELECT f.id FROM virtual_folders f JOIN tree t ON f.parent_id=t.id
        )
        """;

    public static bool ValidName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name==name.Trim() && name!="." && name!=".." &&
        !name.EndsWith('.') && name.IndexOfAny("<>:\"/\\|?*".ToCharArray())<0 &&
        !name.Any(char.IsControl) &&
        !new[]{"CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"}.Contains(name.Split('.')[0],StringComparer.OrdinalIgnoreCase);

    private static void Validate(string name)
    {
        if(!ValidName(name)) throw new ArgumentException("Invalid folder name.",nameof(name));
    }

    public Folder[] ReadFolders()
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        return ReadFolders(cmd);
    }

    public string Create(string? parent,string name)
        => CreateCore(parent,name,false,null,null);

    // Every UI creation path uses this operation. The name, folder and
    // initial membership are committed together, never as an empty album
    // followed by a second write. Physical input is the exact photo-folder
    // identity, not a filtered gallery or a filesystem traversal.
    public string CreateUnique(string? parent,string name,long? photoFolderId=null,
        IReadOnlyCollection<long>? selectedImages=null)
        => CreateCore(parent,name,true,photoFolderId,selectedImages);

    private string CreateCore(string? parent,string name,bool uniqueName,
        long? photoFolderId,IReadOnlyCollection<long>? selectedImages)
    {
        Validate(name);
        if(photoFolderId.HasValue&&selectedImages is not null)
            throw new ArgumentException("Choose one virtual folder source.");
        string id=Guid.NewGuid().ToString("N");
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        var parentValue=string.IsNullOrEmpty(parent)?DBNull.Value:(object)parent;
        if(uniqueName)
        {
            cmd.CommandText="SELECT name FROM virtual_folders WHERE COALESCE(parent_id,'')=COALESCE($parent,'')";
            cmd.Parameters.AddWithValue("$parent",parentValue);
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using(var rows=cmd.ExecuteReader())while(rows.Read())names.Add(rows.GetString(0));
            var baseName=name;int n=1;
            while(names.Contains(name))name=baseName+" ("+ ++n +")";
            cmd.Parameters.Clear();
        }
        cmd.CommandText="INSERT INTO virtual_folders(id,parent_id,name) VALUES($id,$parent,$name)";
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$parent",parentValue);
        cmd.Parameters.AddWithValue("$name",name);
        cmd.ExecuteNonQuery();
        if(photoFolderId is long source)
        {
            cmd.Parameters.Clear();
            cmd.CommandText="""
                INSERT INTO virtual_folder_images(folder_id,image_id)
                SELECT $root,id FROM images WHERE photo_folder_id=$source
                """;
            cmd.Parameters.AddWithValue("$root",id);
            cmd.Parameters.AddWithValue("$source",source);
            cmd.ExecuteNonQuery();
        }
        else if(selectedImages is not null)
            ChangeMembership(cmd,id,selectedImages,false);
        tx.Commit();
        return id;
    }

    public void Rename(string id,string name)
    {
        Validate(name);
        Write("UPDATE virtual_folders SET name=$name WHERE id=$id",("$id",id),("$name",name));
    }

    public void Move(string id,string? parent)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=Subtree+" SELECT EXISTS(SELECT 1 FROM tree WHERE id=$parent)";
        cmd.Parameters.AddWithValue("$root",id);
        cmd.Parameters.AddWithValue("$parent",string.IsNullOrEmpty(parent)?DBNull.Value:parent);
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)throw new InvalidOperationException("A folder cannot contain itself.");
        cmd.CommandText="UPDATE virtual_folders SET parent_id=$parent WHERE id=$root";
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Virtual folder removed.");
        tx.Commit();
    }

    public string Copy(string id,string? parent)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=Subtree+" SELECT f.id,f.parent_id,f.name FROM virtual_folders f JOIN tree ON f.id=tree.id";
        cmd.Parameters.AddWithValue("$root",id);
        var folders=new List<Folder>();
        using(var rd=cmd.ExecuteReader())while(rd.Read())folders.Add(new(rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1),rd.GetString(2)));
        if(folders.Count==0)throw new InvalidOperationException("Virtual folder removed.");
        if(folders.Any(f=>f.Id==parent))throw new InvalidOperationException("A folder cannot contain itself.");
        var ids=folders.ToDictionary(f=>f.Id,f=>Guid.NewGuid().ToString("N"));
        var lookup=folders.ToLookup(f=>f.ParentId??"");
        var root=folders.Single(f=>f.Id==id);
        var newParent=string.IsNullOrEmpty(parent)?null:parent;
        cmd.Parameters.Clear();
        cmd.CommandText="SELECT name FROM virtual_folders WHERE COALESCE(parent_id,'')=COALESCE($parent,'')";
        cmd.Parameters.AddWithValue("$parent",(object?)newParent??DBNull.Value);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using(var rd=cmd.ExecuteReader())while(rd.Read())names.Add(rd.GetString(0));
        var name=root.Name;int n=0;while(names.Contains(name))name=root.Name+" ("+ ++n +")";
        void Clone(Folder folder,string? parentId,string folderName)
        {
            cmd.Parameters.Clear();cmd.CommandText="INSERT INTO virtual_folders(id,parent_id,name) VALUES($id,$parent,$name)";
            cmd.Parameters.AddWithValue("$id",ids[folder.Id]);cmd.Parameters.AddWithValue("$parent",(object?)parentId??DBNull.Value);
            cmd.Parameters.AddWithValue("$name",folderName);cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();cmd.CommandText="INSERT INTO virtual_folder_images(folder_id,image_id) SELECT $id,image_id FROM virtual_folder_images WHERE folder_id=$old";
            cmd.Parameters.AddWithValue("$id",ids[folder.Id]);cmd.Parameters.AddWithValue("$old",folder.Id);cmd.ExecuteNonQuery();
            cmd.CommandText="INSERT INTO virtual_folder_pending_images(folder_id,canonical_path,local_path,sha256) SELECT $id,canonical_path,local_path,sha256 FROM virtual_folder_pending_images WHERE folder_id=$old";
            cmd.ExecuteNonQuery();
            foreach(var child in lookup[folder.Id])Clone(child,ids[folder.Id],child.Name);
        }
        Clone(root,newParent,name);tx.Commit();return ids[id];
    }

    public void Delete(string id) { if(id.Length!=0)Write("DELETE FROM virtual_folders WHERE id=$id",("$id",id)); }

    public HashSet<long> ReadIds(string root)
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText=Subtree+" SELECT DISTINCT image_id FROM virtual_folder_images JOIN tree ON tree.id=folder_id";
        cmd.Parameters.AddWithValue("$root",root);
        using var rd=cmd.ExecuteReader();
        var result=new HashSet<long>();
        while(rd.Read())result.Add(rd.GetInt64(0));
        return result;
    }

    public Dictionary<string,List<long>> ReadGalleryMemberships(CancellationToken token=default)
    {
        using var c=database.OpenConnection();using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT folder_id,image_id FROM virtual_folder_images ORDER BY folder_id,image_id";
        using var rows=cmd.ExecuteReader();
        var result=new Dictionary<string,List<long>>(StringComparer.Ordinal);
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var id=rows.GetString(0);
            if(!result.TryGetValue(id,out var list))result[id]=list=[];
            list.Add(rows.GetInt64(1));
        }
        return result;
    }

    public HashSet<long> ReadDirectIds(string folder)
    {
        using var c=database.OpenConnection();using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT image_id FROM virtual_folder_images WHERE folder_id=$id";
        cmd.Parameters.AddWithValue("$id",folder);
        using var rd=cmd.ExecuteReader();var ids=new HashSet<long>();
        while(rd.Read())ids.Add(rd.GetInt64(0));
        return ids;
    }

    // One recursive aggregation for the entire tree. A photo occurring in
    // both a parent and a child counts once in the parent's gallery.
    public Dictionary<string,int> ReadCounts()
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="""
            WITH RECURSIVE memberships(folder_id,image_id) AS (
                SELECT folder_id,image_id FROM virtual_folder_images
                UNION
                SELECT f.parent_id,m.image_id FROM memberships m
                JOIN virtual_folders f ON f.id=m.folder_id WHERE f.parent_id IS NOT NULL
            )
            SELECT folder_id,COUNT(*) FROM memberships GROUP BY folder_id
            UNION ALL SELECT '',COUNT(DISTINCT image_id) FROM virtual_folder_images
            """;
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        using(var rd=cmd.ExecuteReader())while(rd.Read())counts[rd.GetString(0)]=rd.GetInt32(1);
        return counts;
    }

    private static Folder[] ReadFolders(SqliteCommand cmd)
    {
        cmd.CommandText="SELECT id,parent_id,name FROM virtual_folders ORDER BY name COLLATE NOCASE,id";
        using var rd=cmd.ExecuteReader();var result=new List<Folder>();
        while(rd.Read())result.Add(new(rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1),rd.GetString(2)));
        return result.ToArray();
    }

    public void Assign(string folder,IEnumerable<long> ids) => ChangeMembership(folder,ids,false);
    public HashSet<long> Remove(string folder,IEnumerable<long> ids) => ChangeMembership(folder,ids,true);
    private HashSet<long> ChangeMembership(string folder,IEnumerable<long> ids,bool remove)
    {
        if(folder.Length==0)
        {
            if(remove)return []; // The synthetic root has no direct memberships.
            throw new ArgumentException("Select a virtual folder.");
        }
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        var removed=ChangeMembership(cmd,folder,ids,remove);
        tx.Commit();
        return removed;
    }

    private static HashSet<long> ChangeMembership(SqliteCommand cmd,string folder,IEnumerable<long> ids,bool remove)
    {
        cmd.Parameters.Clear();
        cmd.CommandText=remove?"DELETE FROM virtual_folder_images WHERE folder_id=$root AND image_id=$id":
            "INSERT OR IGNORE INTO virtual_folder_images(folder_id,image_id) SELECT $root,id FROM images WHERE id=$id";
        cmd.Parameters.AddWithValue("$root",folder);
        var parameter=cmd.Parameters.Add("$id",SqliteType.Integer);
        var removed=new HashSet<long>();
        foreach(long id in ids.Distinct())
        {
            parameter.Value=id;
            if(cmd.ExecuteNonQuery()>0&&remove)removed.Add(id);
        }
        return removed;
    }

    public Plan ReadPlan(string root)
    {
        if(root.Length==0)throw new ArgumentException("Select a virtual folder.");
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction(deferred:true);
        var result=ReadPlanCore(root,c,tx);
        tx.Commit();return result;
    }

    private static bool IsFavorite(string root)=>root.StartsWith("favorite:",StringComparison.Ordinal);

    // Both virtual album kinds expose the same immutable export plan. A
    // favorite is a flat reference collection; it does not own source bytes.
    private static Plan ReadFavoritePlan(string root,SqliteConnection c,SqliteTransaction tx)
    {
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT f.suffix,f.target_path,p.local_path,f.placement,f.custom_root FROM favorite_folders f
            JOIN photo_folders p ON p.id=f.source_folder_id
            WHERE f.source_folder_id=$id AND f.mode='Virtual'
            """;
        cmd.Parameters.AddWithValue("$id",long.Parse(root[9..],System.Globalization.CultureInfo.InvariantCulture));
        string name;
        using(var rd=cmd.ExecuteReader())
        {
            if(!rd.Read())throw new InvalidOperationException("Virtual favorite removed.");
            var definition=new FavoriteRepository.Folder(long.Parse(root[9..],System.Globalization.CultureInfo.InvariantCulture),
                "Virtual",rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1),false,
                rd.IsDBNull(4)?rd.GetString(3):"Custom",rd.IsDBNull(4)?null:rd.GetString(4)){SourcePath=rd.GetString(2)};
            name=definition.DisplayName;
        }
        Validate(name);
        cmd.CommandText="""
            SELECT i.id,i.file_name FROM images i JOIN image_favorites f ON f.image_id=i.id
            WHERE i.photo_folder_id=$id ORDER BY i.id
            """;
        var entries=new List<Entry>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using(var rd=cmd.ExecuteReader())
            while(rd.Read())entries.Add(new(rd.GetInt64(0),"",UniqueExportName(rd.GetString(1),names)));
        return new([new(root,null,name)],entries.ToArray());
    }

    private static string UniqueExportName(string name,HashSet<string> names)
    {
        if(!ValidName(name))throw new IOException("Invalid catalog file name: "+name);
        var candidate=name;int number=0;
        while(!names.Add(candidate))candidate=Path.GetFileNameWithoutExtension(name)+" ("+ ++number +")"+Path.GetExtension(name);
        return candidate;
    }

    private static Plan ReadPlanCore(string root,SqliteConnection c,SqliteTransaction tx)
    {
        if(IsFavorite(root))return ReadFavoritePlan(root,c,tx);
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=Subtree+" SELECT f.id,f.parent_id,f.name FROM virtual_folders f JOIN tree ON f.id=tree.id ORDER BY f.id";
        cmd.Parameters.AddWithValue("$root",root);
        var folders=new List<Folder>();
        using(var rd=cmd.ExecuteReader())
            while(rd.Read())folders.Add(new(rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1),rd.GetString(2)));
        if(folders.Count==0)throw new InvalidOperationException("Virtual folder removed.");
        cmd.CommandText=Subtree+" SELECT EXISTS(SELECT 1 FROM virtual_folder_pending_images p JOIN tree ON tree.id=p.folder_id)";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)throw new IOException("Virtual folder contains unresolved image references.");
        var map=folders.ToDictionary(f=>f.Id);
        string Relative(string id)=>id==root?"":Path.Combine(Relative(map[id].ParentId!),map[id].Name);
        cmd.CommandText=Subtree+" SELECT m.folder_id,i.id,i.file_name FROM virtual_folder_images m JOIN tree ON tree.id=m.folder_id JOIN images i ON i.id=m.image_id ORDER BY m.folder_id,i.id";
        var entries=new List<Entry>();
        var used=folders.GroupBy(f=>f.ParentId??"").ToDictionary(g=>g.Key,g=>g.Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        using(var rd=cmd.ExecuteReader())
            while(rd.Read())
            {
                var folder=rd.GetString(0);var image=rd.GetInt64(1);var name=rd.GetString(2);
                if(!used.TryGetValue(folder,out var names))used[folder]=names=new(StringComparer.OrdinalIgnoreCase);
                entries.Add(new(image,Relative(folder),UniqueExportName(name,names)));
            }
        return new(folders.ToArray(),entries.ToArray());
    }

    public bool DeleteIfUnchanged(string root,Plan expected)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction();
        var current=ReadPlanCore(root,c,tx);
        if(!current.Folders.SequenceEqual(expected.Folders)||!current.Entries.SequenceEqual(expected.Entries))return false;
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=IsFavorite(root)?"DELETE FROM favorite_folders WHERE source_folder_id=$id AND mode='Virtual'":"DELETE FROM virtual_folders WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",IsFavorite(root)?(object)long.Parse(root[9..],System.Globalization.CultureInfo.InvariantCulture):root);
        if(cmd.ExecuteNonQuery()!=1)return false;
        tx.Commit();return true;
    }

    public string ImagePath(long id)
    {
        using var c=database.OpenConnection();using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT local_path FROM images WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return (string?)cmd.ExecuteScalar()??throw new IOException("Catalog image removed: "+id);
    }

    // Portable archives carry only catalog references and virtual structure,
    // never source bytes, credentials or per-database numeric image IDs.
    public PortableAlbum Export(IEnumerable<string> selected)
    {
        var roots=selected.ToHashSet(StringComparer.Ordinal);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction(deferred:true);
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        var all=ReadFolders(cmd);
        var map=all.ToDictionary(f=>f.Id);
        if(roots.Any(id=>id.Length!=0&&!map.ContainsKey(id)))throw new InvalidOperationException("Virtual folder removed.");
        bool Included(Folder f)
        {
            if(roots.Contains(""))return true;
            for(Folder? current=f;current is not null;)
            {
                if(roots.Contains(current.Id))return true;
                current=current.ParentId is string parent?map.GetValueOrDefault(parent):null;
            }
            return false;
        }
        var included=all.Where(Included).ToArray();
        var ids=included.Select(f=>f.Id).ToHashSet(StringComparer.Ordinal);
        var folders=included.Select(f=>f.ParentId is string parent&&!ids.Contains(parent)?f with {ParentId=null}:f).ToArray();
        cmd.CommandText="""
            SELECT m.folder_id,i.canonical_path,i.local_path,i.content_sha256
            FROM virtual_folder_images m JOIN images i ON i.id=m.image_id
            UNION ALL SELECT folder_id,canonical_path,local_path,sha256 FROM virtual_folder_pending_images
            ORDER BY 1,2
            """;
        var refs=new List<PortableImage>();
        using(var rd=cmd.ExecuteReader())
            while(rd.Read())
                if(ids.Contains(rd.GetString(0)))
                    refs.Add(new(rd.GetString(0),rd.GetString(1),rd.GetString(2),
                        rd.IsDBNull(3)?null:Convert.ToHexString((byte[])rd.GetValue(3))));
        tx.Commit();return new(1,folders,refs.ToArray());
    }

    public ImportResult Import(PortableAlbum album,string target)
    {
        if(album.Version!=1||album.Folders is null||album.Images is null)
            throw new InvalidDataException("Unsupported virtual folder archive.");
        var source=new Dictionary<string,Folder>(StringComparer.Ordinal);
        foreach(var f in album.Folders)
        {
            if(f is null||!Guid.TryParseExact(f.Id,"N",out _)||!ValidName(f.Name)||!source.TryAdd(f.Id,f))
                throw new InvalidDataException("Invalid virtual folder definition.");
        }
        // Validate the graph before the catalog transaction. Nothing in an
        // imported path is ever accessed on disk.
        foreach(var f in source.Values)
        {
            var trail=new HashSet<string>(StringComparer.Ordinal){f.Id};
            for(var parent=f.ParentId;parent is not null;parent=source[parent].ParentId)
                if(!source.ContainsKey(parent)||!trail.Add(parent))throw new InvalidDataException("Invalid virtual folder hierarchy.");
        }
        foreach(var image in album.Images)
        {
            if(image is null||image.FolderId is null||!source.ContainsKey(image.FolderId)||
                string.IsNullOrWhiteSpace(image.CanonicalPath)||string.IsNullOrWhiteSpace(image.LocalPath)||
                image.CanonicalPath.Any(char.IsControl)||image.LocalPath.Any(char.IsControl)||
                (image.Sha256 is string hash&&(hash.Length!=64||!hash.All(Uri.IsHexDigit))))
                throw new InvalidDataException("Invalid virtual image reference.");
        }

        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        var destination=ReadFolders(cmd).ToDictionary(f=>f.Id);
        if(target.Length!=0&&!destination.ContainsKey(target))throw new InvalidOperationException("Virtual destination removed.");
        var children=album.Folders.ToLookup(f=>f.ParentId??"");
        var remap=new Dictionary<string,string>(StringComparer.Ordinal);
        var siblingNames=destination.Values.ToLookup(f=>f.ParentId??"")
            .ToDictionary(g=>g.Key,g=>g.GroupBy(f=>f.Name,StringComparer.OrdinalIgnoreCase)
                .ToDictionary(n=>n.Key,n=>n.First().Id,StringComparer.OrdinalIgnoreCase));
        int created=0;
        void Merge(string sourceParent,string destinationParent)
        {
            if(!siblingNames.TryGetValue(destinationParent,out var names))
                siblingNames[destinationParent]=names=new(StringComparer.OrdinalIgnoreCase);
            foreach(var folder in children[sourceParent])
            {
                string id;
                if(destination.TryGetValue(folder.Id,out var same)&&
                    string.Equals(same.ParentId??"",destinationParent,StringComparison.Ordinal))
                    id=same.Id; // Keep a destination-side rename of the same stable folder.
                else if(names.TryGetValue(folder.Name,out var existing))id=existing;
                else
                {
                    id=destination.ContainsKey(folder.Id)?Guid.NewGuid().ToString("N"):folder.Id;
                    cmd.Parameters.Clear();cmd.CommandText="INSERT INTO virtual_folders(id,parent_id,name) VALUES($id,$parent,$name)";
                    cmd.Parameters.AddWithValue("$id",id);
                    cmd.Parameters.AddWithValue("$parent",destinationParent.Length==0?DBNull.Value:destinationParent);
                    cmd.Parameters.AddWithValue("$name",folder.Name);cmd.ExecuteNonQuery();
                    destination.Add(id,new(id,destinationParent.Length==0?null:destinationParent,folder.Name));
                    names.Add(folder.Name,id);created++;
                }
                remap.Add(folder.Id,id);
                Merge(folder.Id,id);
            }
        }
        Merge("",target);
        cmd.Parameters.Clear();
        cmd.CommandText="""
            INSERT INTO virtual_folder_pending_images(folder_id,canonical_path,local_path,sha256)
            VALUES($folder,$canonical,$local,$hash)
            ON CONFLICT(folder_id,canonical_path) DO UPDATE SET
                sha256=COALESCE(virtual_folder_pending_images.sha256,excluded.sha256)
            """;
        var folderParam=cmd.Parameters.Add("$folder",SqliteType.Text);
        var pathParam=cmd.Parameters.Add("$canonical",SqliteType.Text);
        var localParam=cmd.Parameters.Add("$local",SqliteType.Text);
        var hashParam=cmd.Parameters.Add("$hash",SqliteType.Blob);
        foreach(var image in album.Images)
        {
            folderParam.Value=remap[image.FolderId];pathParam.Value=image.CanonicalPath;localParam.Value=image.LocalPath;
            hashParam.Value=image.Sha256 is string hex?Convert.FromHexString(hex):DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        ResolvePendingCore(c,tx);
        int pending=PendingCount(c,tx);
        tx.Commit();return new(created,album.Images.Length,pending);
    }

    public int PendingCount()
    {
        using var c=database.OpenConnection();return PendingCount(c,null);
    }

    private static int PendingCount(SqliteConnection c,SqliteTransaction? tx)
    {
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT COUNT(*) FROM virtual_folder_pending_images";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int ResolvePending() => ResolvePending(manual:true,CancellationToken.None);

    private int ResolvePending(bool manual,CancellationToken token)
    {
        using var gate=database.EnterCatalogWrite(manual:manual,token:token);
        using var c=database.OpenConnection();using var tx=c.BeginTransaction();
        ResolvePendingCore(c,tx);
        int remaining=PendingCount(c,tx);tx.Commit();return remaining;
    }

    // A completed full inventory may resolve remaining path aliases by
    // fingerprint, but never while another root's first import is incomplete.
    public void ResolvePendingAfterInventory(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using(var c=database.OpenConnection())
            if(!CanResolvePendingHashes(c,null))return;
        // Inventory completion is background catalog maintenance, not an
        // independent manual request. Preserve the existing priority boundary.
        ResolvePending(manual:false,token);
    }

    private static bool CanResolvePendingHashes(SqliteConnection c,SqliteTransaction? tx)
    {
        using var check=c.CreateCommand();check.Transaction=tx;
        check.CommandText="""
            SELECT EXISTS(SELECT 1 FROM virtual_folder_pending_images WHERE sha256 IS NOT NULL)
            AND NOT EXISTS(SELECT 1 FROM monitored_folders WHERE initial_scan_pending=1)
            """;
        return Convert.ToInt32(check.ExecuteScalar())!=0;
    }

    // Used by import, explicit retry and catalog restore. Resolve only
    // stored canonical catalog identities, not local drive-letter aliases.
    internal static void ResolvePendingPaths(SqliteConnection c,SqliteTransaction tx)
    {
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT OR IGNORE INTO main.virtual_folder_images(folder_id,image_id)
              SELECT p.folder_id,i.id FROM main.virtual_folder_pending_images p
              JOIN main.images i ON i.canonical_path=p.canonical_path;
            DELETE FROM main.virtual_folder_pending_images
              WHERE EXISTS(SELECT 1 FROM main.images i WHERE i.canonical_path=virtual_folder_pending_images.canonical_path);
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ResolvePendingCore(SqliteConnection c,SqliteTransaction tx)
    {
        ResolvePendingPaths(c,tx);
        using var cmd=c.CreateCommand();cmd.Transaction=tx;
        // A fingerprint that is currently unique may become ambiguous during
        // a first inventory. Check again INSIDE the write transaction, also
        // for imports and manual retries, before binding any path aliases.
        if(!CanResolvePendingHashes(c,tx))return;
        cmd.CommandText="""
            CREATE TEMP TABLE IF NOT EXISTS virtual_unique_hashes(sha256 BLOB PRIMARY KEY,image_id INTEGER NOT NULL);
            DELETE FROM virtual_unique_hashes;
            INSERT INTO virtual_unique_hashes
              SELECT content_sha256,MIN(id) FROM images
              WHERE content_sha256 IN (SELECT sha256 FROM virtual_folder_pending_images WHERE sha256 IS NOT NULL)
              GROUP BY content_sha256 HAVING COUNT(*)=1;
            INSERT OR IGNORE INTO virtual_folder_images(folder_id,image_id)
              SELECT p.folder_id,h.image_id FROM virtual_folder_pending_images p JOIN virtual_unique_hashes h ON h.sha256=p.sha256;
            DELETE FROM virtual_folder_pending_images WHERE sha256 IN (SELECT sha256 FROM virtual_unique_hashes);
            DROP TABLE virtual_unique_hashes;
            """;
        cmd.ExecuteNonQuery();
    }

    private void Write(string sql,params (string Name,object Value)[] parameters)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText=sql;
        foreach(var p in parameters)cmd.Parameters.AddWithValue(p.Name,p.Value);
        cmd.ExecuteNonQuery();
    }
}
