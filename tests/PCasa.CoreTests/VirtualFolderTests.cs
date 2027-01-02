using PCasa.App.Data;
using PCasa.App.Services;

internal static class VirtualFolderTests
{
    private static void VerifyInitialMembership(string parent)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"virtual-creation")).FullName;
        var source=Directory.CreateDirectory(Path.Combine(root,"photos")).FullName;
        var child=Directory.CreateDirectory(Path.Combine(source,"child")).FullName;
        var sibling=Directory.CreateDirectory(Path.Combine(root,"photos-other")).FullName;
        var paths=new[]{Path.Combine(source,"a.jpg"),Path.Combine(source,"b.jpg"),
            Path.Combine(child,"c.jpg"),Path.Combine(sibling,"d.jpg")};
        foreach(var path in paths)File.WriteAllText(path,Path.GetFileName(path));
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));db.Initialize();
        var folders=new FolderRepository(db);folders.Add(source);folders.Add(sibling);
        var catalog=new ImageCatalogRepository(db);
        var scanner=new FolderScanner(catalog,new TestImportMedia(root),folders,
            new BrowseThumbnailProfileRepository(db),()=>new TestExifReader());
        foreach(var owner in folders.GetAll())
            if(scanner.Scan(owner).Failed!=0)throw new Exception("Could not import creation fixture.");
        var ids=paths.Select(path=>catalog.GetImageId(path)??throw new Exception("Missing fixture image.")).ToArray();
        var sourceId=catalog.GetImagePhotoFolderId(ids[0])??throw new Exception("Missing folder identity.");
        var repo=new VirtualFolderRepository(db);
        var direct=repo.CreateUnique(null,"Album",sourceId);
        if(!repo.ReadDirectIds(direct).SetEquals(ids.Take(2)))
            throw new Exception("Physical folder creation omitted direct images or included another folder.");
        var selected=repo.CreateUnique(null,"Album",selectedImages:new[]{ids[1],ids[3],ids[1],long.MaxValue});
        if(!repo.ReadDirectIds(selected).SetEquals(new[]{ids[1],ids[3]})||
            repo.ReadFolders().Single(f=>f.Id==selected).Name!="Album (2)")
            throw new Exception("Gallery creation did not preserve the distinct selected catalog identities.");
        var empty=repo.CreateUnique(null,"Empty");
        if(repo.ReadDirectIds(empty).Count!=0)throw new Exception("Empty creation inherited selection.");
        // Simulate an initial membership failure after the album INSERT.
        // Both must roll back together instead of leaving an empty shell.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="CREATE TRIGGER test_virtual_creation_failure BEFORE INSERT ON virtual_folder_images BEGIN SELECT RAISE(ABORT,'test failure'); END";
            cmd.ExecuteNonQuery();
        }
        try
        {
            bool failed=false;
            try{repo.CreateUnique(null,"Failed",sourceId);}
            catch(Microsoft.Data.Sqlite.SqliteException){failed=true;}
            if(!failed||repo.ReadFolders().Any(f=>f.Name=="Failed"))
                throw new Exception("Failed virtual creation left a partial album.");
        }
        finally
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="DROP TRIGGER test_virtual_creation_failure";cmd.ExecuteNonQuery();
        }
        if(!repo.ReadDirectIds(direct).SetEquals(ids.Take(2))||
            !paths.All(path=>File.ReadAllText(path)==Path.GetFileName(path))||
            catalog.CountAll()!=4)
            throw new Exception("Creating virtual folders changed originals or other memberships.");
        if(!repo.Remove(direct,new[]{ids[1],ids[3],ids[1]}).SetEquals(new[]{ids[1]})||
            !repo.ReadDirectIds(direct).SetEquals(new[]{ids[0]})||
            !repo.ReadDirectIds(selected).SetEquals(new[]{ids[1],ids[3]})||
            repo.Remove("",ids).Count!=0)
            throw new Exception("Virtual deletion touched another album or reported nonexistent memberships.");
        var favorites=new FavoriteRepository(db);
        favorites.Set(ids,true);
        favorites.CreateFolder(sourceId,"Virtual","-Best","Parallel");
        if(!favorites.RemoveVirtualMemberships(sourceId,new[]{ids[1],ids[3],ids[1]}).SetEquals(new[]{ids[1]})||
            !favorites.ReadIds().SetEquals(new[]{ids[0],ids[2],ids[3]})||
            !repo.ReadDirectIds(selected).SetEquals(new[]{ids[1],ids[3]})||
            !paths.All(path=>File.ReadAllText(path)==Path.GetFileName(path))||catalog.CountAll()!=4)
            throw new Exception("Favorite or album removal affected an unrelated flag, original or catalog identity.");
        Console.WriteLine("PASS: Atomic virtual creation and scoped virtual/favorite membership deletion.");
    }

    public static void Run(string parent)
    {
        VerifyInitialMembership(parent);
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
        // A virtual export plan is a read snapshot, not another SQLite writer.
        // Leave an actual write transaction uncommitted while reading on a
        // separate connection. The plan must see only the committed hierarchy.
        using(var admission=db.EnterCatalogWrite())
        using(var connection=db.OpenConnection())
        using(var tx=connection.BeginTransaction())
        {
            using var update=connection.CreateCommand();update.Transaction=tx;
            update.CommandText="UPDATE virtual_folders SET name='Uncommitted' WHERE id=$id";
            update.Parameters.AddWithValue("$id",child);update.ExecuteNonQuery();
            var snapshot=Task.Run(()=>repo.ReadPlan(album)).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if(snapshot.Folders.Single(f=>f.Id==child).Name!="Child"||snapshot.Entries.Length!=2)
                throw new Exception("Virtual plan did not read the committed snapshot while a writer was active.");
            tx.Rollback();
        }
        var plan=repo.ReadPlan(album);
        repo.Rename(child,"Renamed");
        if(repo.DeleteIfUnchanged(album,plan))throw new Exception("Changed virtual hierarchy was removed.");
        bool rejected=false;
        try{repo.Move(album,child);}catch(InvalidOperationException){rejected=true;}
        if(!rejected)throw new Exception("Virtual hierarchy cycle accepted.");
        var copy=repo.Copy(album,null);
        if(!repo.ReadIds(copy).SetEquals(new[]{image}))throw new Exception("Virtual subtree copy lost membership.");
        repo.Remove(album,new[]{image});
        if(repo.ReadDirectIds(album).Count!=0||!repo.ReadIds(album).Contains(image)||!repo.ReadDirectIds(child).Contains(image)||!repo.ReadIds(other).Contains(image)||!repo.ReadIds(copy).Contains(image))
            throw new Exception("Virtual membership removal affected other folders.");
        var counts=repo.ReadCounts();
        if(counts[album]!=1||counts[child]!=1||counts[""]!=1)
            throw new Exception("Virtual folder counts duplicate shared references.");
        var portable=repo.Export(new[]{album,other});
        if(portable.Folders.Length!=3||portable.Images.Length!=2)
            throw new Exception("Portable album contains incorrect hierarchy or direct memberships.");
        var receiver=new LocalDatabase(Path.Combine(root,"receiver.db"));receiver.Initialize();
        var receivingRepo=new VirtualFolderRepository(receiver);
        var target=receivingRepo.Create(null,"Incoming");
        var first=receivingRepo.Import(portable,target);
        if(first.Folders!=3||first.Pending!=2||receivingRepo.ReadIds(target).Count!=0)
            throw new Exception("Unindexed portable references were not retained.");
        var again=receivingRepo.Import(portable,target);
        if(again.Folders!=0||again.Pending!=2)
            throw new Exception("Repeated portable import created duplicate folders or references.");
        // A later catalog scan resolves the canonical reference to the
        // destination's own image ID, not the exporting database's ID.
        using(var c=receiver.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="INSERT INTO sqlite_sequence(name,seq) VALUES('images',1000)";
            cmd.ExecuteNonQuery();
        }
        var receivingFolders=new FolderRepository(receiver);receivingFolders.Add(photos);
        var receivingCatalog=new ImageCatalogRepository(receiver);
        var receivingScanner=new FolderScanner(receivingCatalog,new TestImportMedia(root),receivingFolders,
            new BrowseThumbnailProfileRepository(receiver),()=>new TestExifReader());
        if(receivingScanner.Scan(receivingFolders.GetAll().Single()).Failed!=0)
            throw new Exception("Portable import receiving scan failed.");
        var received=receivingCatalog.GetImageId(path)??throw new Exception("Missing receiver catalog image.");
        if(received==image||receivingRepo.PendingCount()!=0||!receivingRepo.ReadIds(target).SetEquals(new[]{received}))
            throw new Exception("Pending references were not mapped to destination image identity.");
        var importedAgain=receivingRepo.Import(portable,target);
        if(importedAgain.Folders!=0||importedAgain.Pending!=0||receivingRepo.ReadCounts()[target]!=1)
            throw new Exception("Repeat resolved import duplicated membership.");
        // Preserve local edits and unrelated memberships when merging the
        // same archive again. The incoming folder identity does not override
        // a rename performed in the receiving catalog.
        var existingOther=receivingRepo.ReadFolders().Single(f=>f.Id==other);
        receivingRepo.Rename(existingOther.Id,"Locally renamed");
        var local=receivingRepo.Create(target,"Local only");
        receivingRepo.Assign(local,new[]{received});
        receivingRepo.Import(portable,target);
        if(receivingRepo.ReadFolders().Single(f=>f.Id==other).Name!="Locally renamed"||
            !receivingRepo.ReadDirectIds(local).SetEquals(new[]{received})||
            receivingRepo.ReadCounts()[target]!=1)
            throw new Exception("Album import overwrote existing definitions or memberships.");

        // A path alias may match a currently unique fingerprint while
        // another root is still being indexed. Never attach it prematurely.
        var duplicateRoot=Directory.CreateDirectory(Path.Combine(root,"duplicates")).FullName;
        var duplicatePath=Path.Combine(duplicateRoot,"duplicate.jpg");
        File.Copy(path,duplicatePath);
        receivingFolders.Add(duplicateRoot);
        var hash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
        using(var c=receiver.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET content_sha256=$hash WHERE id=$id";
            cmd.Parameters.AddWithValue("$hash",hash);cmd.Parameters.AddWithValue("$id",received);cmd.ExecuteNonQuery();
        }
        var aliasFolder=Guid.NewGuid().ToString("N");
        var aliasPath=Path.Combine(root,"not-indexed.jpg");
        var alias=new VirtualFolderRepository.PortableAlbum(1,
            new[]{new VirtualFolderRepository.Folder(aliasFolder,null,"Alias")},
            new[]{new VirtualFolderRepository.PortableImage(aliasFolder,aliasPath,aliasPath,Convert.ToHexString(hash))});
        var aliasResult=receivingRepo.Import(alias,target);
        if(aliasResult.Pending!=1||receivingRepo.ReadIds(aliasFolder).Count!=0||
           receivingRepo.ResolvePending()!=1)
            throw new Exception("An incomplete inventory allowed an uncertain hash match.");
        var duplicateOwner=receivingFolders.GetAll().Single(f=>f.LocalPath==duplicateRoot);
        if(receivingScanner.Scan(duplicateOwner).Failed!=0)throw new Exception("Could not scan duplicate fixture.");
        var duplicate=receivingCatalog.GetImageId(duplicatePath)??throw new Exception("Missing duplicate fixture.");
        using(var c=receiver.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET content_sha256=$hash WHERE id=$id";
            cmd.Parameters.AddWithValue("$hash",hash);cmd.Parameters.AddWithValue("$id",duplicate);cmd.ExecuteNonQuery();
        }
        if(receivingRepo.ResolvePending()!=1||receivingRepo.ReadIds(aliasFolder).Count!=0)
            throw new Exception("Ambiguous imported fingerprint was bound to an arbitrary photo.");
        // A full-inventory follow-up must wait as a background catalog
        // operation, be cancellable even while the gate is held, and leave
        // the unresolved association intact for a subsequent retry.
        using(var lease=receiver.EnterCatalogWrite())
        using(var cancel=new CancellationTokenSource())
        {
            var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker=new Thread(()=>
            {
                try{receivingRepo.ResolvePendingAfterInventory(cancel.Token);completed.TrySetResult();}
                catch(OperationCanceledException ex){completed.TrySetCanceled(ex.CancellationToken);}
                catch(Exception ex){completed.TrySetException(ex);}
            }){IsBackground=true};
            worker.Start();
            try
            {
                // A dedicated thread lets us observe the actual gate wait,
                // rather than choosing an arbitrary delay on a queued task.
                if(!SpinWait.SpinUntil(()=>completed.Task.IsCompleted||
                    (worker.ThreadState&ThreadState.WaitSleepJoin)!=0,TimeSpan.FromSeconds(10))||
                    completed.Task.IsCompleted||receiver.HasWaitingManualCatalogWrite)
                    throw new Exception("Automatic virtual resolution did not wait at background priority.");
                cancel.Cancel();
                try
                {
                    completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                    throw new Exception("Automatic virtual resolution did not honor cancellation.");
                }
                catch(OperationCanceledException){}
                if(receiver.HasWaitingManualCatalogWrite||receivingRepo.PendingCount()!=1)
                    throw new Exception("Canceled virtual resolution lost its pending reference or left a manual reservation.");
            }
            finally{cancel.Cancel();}
        }
        // The explicit retry must still reserve manual priority and use the
        // same core resolution, leaving an ambiguous hash unbound.
        Task<int> manual;
        using(var lease=receiver.EnterCatalogWrite())
        {
            manual=Task.Run(()=>receivingRepo.ResolvePending());
            if(!SpinWait.SpinUntil(()=>receiver.HasWaitingManualCatalogWrite,TimeSpan.FromSeconds(10)))
                throw new Exception("Explicit virtual resolution lost its manual priority.");
        }
        if(manual.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult()!=1)
            throw new Exception("Explicit retry incorrectly resolved an ambiguous hash.");
        // An authoritative catalog path is sufficient even with identical
        // content elsewhere; the update trigger must bind the correct ID.
        using(var c=receiver.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET canonical_path=$path WHERE id=$id";
            cmd.Parameters.AddWithValue("$path",aliasPath);cmd.Parameters.AddWithValue("$id",duplicate);cmd.ExecuteNonQuery();
        }
        if(receivingRepo.PendingCount()!=0||!receivingRepo.ReadDirectIds(aliasFolder).SetEquals(new[]{duplicate}))
            throw new Exception("Exact path did not take precedence over ambiguous fingerprints.");
        // The automatic entry point must also actually resolve a unique
        // fingerprint, not just return early or suppress all write work.
        var unique=System.Security.Cryptography.SHA256.HashData("unique-virtual-fixture"u8);
        var uniqueFolder=Guid.NewGuid().ToString("N");
        var uniquePath=Path.Combine(root,"unique-alias.jpg");
        var uniqueAlbum=new VirtualFolderRepository.PortableAlbum(1,
            new[]{new VirtualFolderRepository.Folder(uniqueFolder,null,"Unique")},
            new[]{new VirtualFolderRepository.PortableImage(uniqueFolder,uniquePath,uniquePath,Convert.ToHexString(unique))});
        if(receivingRepo.Import(uniqueAlbum,target).Pending!=1)
            throw new Exception("Missing hash must remain pending.");
        using(var c=receiver.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET content_sha256=$hash WHERE id=$id";
            cmd.Parameters.AddWithValue("$hash",unique);cmd.Parameters.AddWithValue("$id",received);cmd.ExecuteNonQuery();
        }
        receivingRepo.ResolvePendingAfterInventory(CancellationToken.None);
        if(receivingRepo.PendingCount()!=0||!receivingRepo.ReadDirectIds(uniqueFolder).SetEquals(new[]{received}))
            throw new Exception("Automatic inventory resolution did not attach the unique pending reference.");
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
        VerifyFavoriteRenameAndDetach(root);
        Console.WriteLine("Virtual folder hierarchy, counts, independent membership, portable import, pending references and safe removal passed.");
    }

    private static void VerifyFavoriteRenameAndDetach(string parent)
    {
        var root=Directory.CreateDirectory(Path.Combine(parent,"favorite-path-regression")).FullName;
        var library=Directory.CreateDirectory(Path.Combine(root,"library")).FullName;
        var source=Directory.CreateDirectory(Path.Combine(library,"Magma")).FullName;
        var original=Path.Combine(source,"original.jpg");File.WriteAllText(original,"original-photo");
        var db=new LocalDatabase(Path.Combine(root,"favorite.db"));db.Initialize();
        var folders=new FolderRepository(db);folders.Add(library);
        var catalog=new ImageCatalogRepository(db);
        var scanner=new FolderScanner(catalog,new TestImportMedia(root),folders,new BrowseThumbnailProfileRepository(db),()=>new TestExifReader());
        if(scanner.Scan(folders.GetAll().Single()).Failed!=0)throw new Exception("Favorite fixture scan failed.");
        var image=catalog.GetImageId(original)??throw new Exception("Missing favorite fixture.");
        long sourceId;
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {cmd.CommandText="SELECT photo_folder_id FROM images WHERE id=$id";cmd.Parameters.AddWithValue("$id",image);sourceId=Convert.ToInt64(cmd.ExecuteScalar());}
        var favorites=new FavoriteRepository(db);favorites.Set(new[]{image},true);
        var custom=Directory.CreateDirectory(Path.Combine(root,"Exports")).FullName;
        var definition=favorites.CreateFolder(sourceId,"Physical","-Best","Custom",custom);
        var export=favorites.SynchronizePhysical(sourceId,CancellationToken.None);
        var before=favorites.ReadFolders()[sourceId];
        var relocated=Path.Combine(root,"Relocated");
        Directory.Move(custom,relocated);
        var rename=new CatalogRenameService(db);rename.RebaseDirectory(custom,relocated,custom,relocated);
        var after=favorites.ReadFolders()[sourceId];var relocatedExport=Path.Combine(relocated,Path.GetFileName(export));
        if(after.CustomRoot!=relocated||after.TargetPath!=relocatedExport||after.SourcePath!=source||favorites.ForgetPhysicalFolder(before))
            throw new Exception("Explicit favorite paths were not rebased, or stale detach succeeded.");
        var renamed=Path.Combine(library,"Magma-All");Directory.Move(source,renamed);
        rename.RebaseDirectory(source,renamed,source,renamed);
        after=favorites.ReadFolders()[sourceId];
        if(after.SourcePath!=renamed||after.TargetPath!=relocatedExport||favorites.SynchronizePhysical(sourceId,CancellationToken.None)!=relocatedExport)
            throw new Exception("Moved source lost the verified export reference.");
        if(!favorites.ForgetPhysicalFolder(after)||favorites.ReadFolders().ContainsKey(sourceId)||!favorites.ReadIds().Contains(image)||
            !File.Exists(Path.Combine(renamed,"original.jpg"))||!File.Exists(Path.Combine(relocatedExport,"original.jpg")))
            throw new Exception("Detaching physical definition deleted a favorite or a file.");
        var virtualDef=favorites.CreateFolder(sourceId,"Virtual","-Best","Parallel");
        var virtuals=new VirtualFolderRepository(db);var virtualKey="favorite:"+sourceId;
        var plan=virtuals.ReadPlan(virtualKey);
        if(plan.Entries.Length!=1||plan.Folders.Single().Name!=virtualDef.DisplayName||!virtuals.DeleteIfUnchanged(virtualKey,plan)||
            favorites.ReadFolders().ContainsKey(sourceId)||!favorites.ReadIds().Contains(image)||!File.Exists(Path.Combine(renamed,"original.jpg")))
            throw new Exception("Converted favorite left an alias or removed its original star.");
    }

}
