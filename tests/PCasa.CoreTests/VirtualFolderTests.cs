using PCasa.App.Data;
using PCasa.App.Services;

internal static class VirtualFolderTests
{
    public static void Run(string parent)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"virtual-folders")).FullName;
        var photos=Directory.CreateDirectory(Path.Combine(root,"photos")).FullName;
        var path=Path.Combine(photos,"existing.jpg");
        File.WriteAllText(path,"original-photo");
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));
        db.Initialize();
        // Fresh and repaired catalogs must initialize the shared scheduler
        // sequence without relying on the first job or monitored root.
        long AcceptanceSequence()
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT last_value FROM scheduler_acceptance_sequence WHERE id=1";
            return Convert.ToInt64(cmd.ExecuteScalar()??throw new Exception("Missing scheduler sequence."));
        }
        var initial=AcceptanceSequence();
        var folders=new FolderRepository(db);folders.Add(photos);
        var accepted=AcceptanceSequence();
        if(accepted<=initial)throw new Exception("Folder admission did not advance scheduler sequence.");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DROP INDEX ix_virtual_folder_images_image";
            cmd.ExecuteNonQuery();
        }
        db.Initialize();
        if(AcceptanceSequence()!=accepted)throw new Exception("Schema repair reset scheduler sequence.");
        var owner=folders.GetAll().Single();
        var catalog=new ImageCatalogRepository(db);
        var scanner=new FolderScanner(catalog,new TestImportMedia(root),folders,
            new BrowseThumbnailProfileRepository(db),()=>new TestExifReader());
        if(scanner.Scan(owner).Failed!=0)throw new Exception("Could not import virtual folder fixture.");
        var image=catalog.GetImageId(path)??throw new Exception("Missing fixture image.");
        var repo=new VirtualFolderRepository(db);
        var album=repo.Create(null,"Album");
        var child=repo.Create(album,"Child");
        var other=repo.Create(null,"Other");
        repo.Assign(album,new[]{image});repo.Assign(child,new[]{image});repo.Assign(other,new[]{image});
        if(!repo.ReadIds(album).SetEquals(new[]{image})||repo.ReadPlan(album).Entries.Length!=2)
            throw new Exception("Virtual subtree membership or export plan regression.");
        var plan=repo.ReadPlan(album);
        repo.Rename(child,"Renamed");
        if(repo.DeleteIfUnchanged(album,plan))throw new Exception("Changed virtual hierarchy was removed.");
        bool rejected=false;
        try{repo.Move(album,child);}catch(InvalidOperationException){rejected=true;}
        if(!rejected)throw new Exception("Virtual hierarchy cycle accepted.");
        var copy=repo.Copy(album,null);
        if(!repo.ReadIds(copy).SetEquals(new[]{image}))throw new Exception("Virtual subtree copy lost membership.");
        repo.Remove(album,new[]{image});
        if(repo.ReadIds(album).Count!=0||!repo.ReadIds(other).Contains(image)||!repo.ReadIds(copy).Contains(image))
            throw new Exception("Virtual membership removal affected other folders.");
        repo.Delete(album);
        if(repo.ReadFolders().Any(f=>f.Id==child)||catalog.GetImageId(path)!=image||!File.Exists(path))
            throw new Exception("Virtual removal deleted an original or left a descendant.");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET local_path=$path WHERE id=$id";
            cmd.Parameters.AddWithValue("$path",Path.Combine(photos,"renamed.jpg"));
            cmd.Parameters.AddWithValue("$id",image);cmd.ExecuteNonQuery();
        }
        if(!repo.ReadIds(other).Contains(image)||!repo.ImagePath(image).EndsWith("renamed.jpg",StringComparison.Ordinal))
            throw new Exception("Virtual membership depends on image paths.");
        var reopened=new LocalDatabase(db.DatabasePath);reopened.Initialize();
        if(!new VirtualFolderRepository(reopened).ReadIds(other).Contains(image))
            throw new Exception("Virtual membership lost on restart.");
        if(VirtualFolderRepository.ValidName("..")||VirtualFolderRepository.ValidName("CON.jpg")||VirtualFolderRepository.ValidName("x/y"))
            throw new Exception("Unsafe virtual folder name accepted.");
        Console.WriteLine("Virtual folder hierarchy, stable membership, export snapshot, copying and safe removal passed.");
    }
}
