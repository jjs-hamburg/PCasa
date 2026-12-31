using System.Security.Cryptography;
using PCasa.App.Data;
using PCasa.App.Services;
using Microsoft.Data.Sqlite;

namespace PCasa.AvaloniaPrototype;

// Actual native PCasa schema and packed cache; no user data.
internal sealed class CatalogFixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),"PCasa-AvaloniaFixture-"+Guid.NewGuid().ToString("N"));
    private string CatalogRoot => Path.Combine(_root,"PCasa Freigabe #1");
    public string CatalogPath => Path.Combine(CatalogRoot,"pcasa.db");
    private string PackPath => Path.Combine(CatalogRoot,"browse-cache","fixture.pack");
    private readonly byte[] _dbHash;
    private readonly byte[] _packHash;
    private readonly byte[] _appearanceHash;
    private string AppearancePath=>Path.Combine(Path.GetDirectoryName(CatalogPath)!,"appearance.json");

    public CatalogFixture()
    {
        Directory.CreateDirectory(_root);
        try
        {
            var catalogRoot=CatalogRoot;
            var profile=Path.Combine(_root,"profile");
            var sources=Path.Combine(_root,"Fotos");
            Directory.CreateDirectory(sources);
            Directory.CreateDirectory(profile);
            var dbPath=Path.Combine(catalogRoot,"pcasa.db");
            var db=new LocalDatabase(dbPath); db.Initialize();
            File.WriteAllText(AppearancePath,"""{"ThumbnailWidth":190,"ThumbnailSpacing":10,"ThumbnailFilenameFontSize":10,"ShowThumbnailShadows":true,"ThumbnailShadowStrength":"Dezent"}""");
            new FolderRepository(db).Add(sources);
            var root=new FolderRepository(db).GetAll().Single();
            var cache=Path.Combine(catalogRoot,"browse-cache");
            Directory.CreateDirectory(cache);
            var photos=Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory,"Demo"),"*.jpg").Take(6).ToArray();
            if(photos.Length!=6)throw new InvalidDataException("Demo assets missing.");
            var packName="fixture.pack";
            using(var output=File.Create(Path.Combine(cache,packName)))
            using(var conn=db.OpenConnection())
            {
                // A Windows catalog on macOS contains Windows path strings,
                // even though the original files are not accessible there.
                const string windowsPath=@"S:\Fotos";
                using(var rootPath=conn.CreateCommand())
                {
                    rootPath.CommandText="UPDATE monitored_folders SET local_path=$path,canonical_path=$path WHERE id=$root;";
                    rootPath.Parameters.AddWithValue("$path",windowsPath);rootPath.Parameters.AddWithValue("$root",root.Id);
                    rootPath.ExecuteNonQuery();
                }
                using var folder=conn.CreateCommand();
                folder.CommandText="INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc) VALUES (1,$root,$path,$path,'Fotos','2026-01-01');";
                folder.Parameters.AddWithValue("$root",root.Id); folder.Parameters.AddWithValue("$path",windowsPath);
                folder.ExecuteNonQuery();
                for(int i=0;i<photos.Length;i++)
                {
                    var bytes=File.ReadAllBytes(photos[i]); var offset=output.Position; output.Write(bytes);
                    using var cmd=conn.CreateCommand();
                    cmd.CommandText="""
                        INSERT INTO images(id,folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                        VALUES($id,$root,1,$path,$path,$name,'.jpg',$size,1,1280,720,'','2026-01-01');
                        INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                        VALUES($id,384,$pack,$offset,$size,384,216,1);
                        """;
                    cmd.Parameters.AddWithValue("$id",i+1); cmd.Parameters.AddWithValue("$root",root.Id);
                    cmd.Parameters.AddWithValue("$path",windowsPath+"\\"+Path.GetFileName(photos[i]));
                    cmd.Parameters.AddWithValue("$name",Path.GetFileName(photos[i]));
                    cmd.Parameters.AddWithValue("$size",bytes.Length); cmd.Parameters.AddWithValue("$pack",packName);
                    cmd.Parameters.AddWithValue("$offset",offset); cmd.ExecuteNonQuery();
                }
            }
            // Simulate the productive app with a writable WAL connection
            // while the actual prototype reader accesses the committed view.
            using(var writer=db.OpenConnection())
            {
                using var enable=writer.CreateCommand();enable.CommandText="PRAGMA journal_mode=WAL;";enable.ExecuteScalar();
                using var pending=writer.BeginTransaction();
                using var cmd=writer.CreateCommand();cmd.Transaction=pending;cmd.CommandText="UPDATE images SET file_name='UNCOMMITTED' WHERE id=1;";cmd.ExecuteNonQuery();
                try
                {
                    _=new LiveCatalog(CatalogPath,CancellationToken.None,offlineReadOnly:true);
                    throw new InvalidOperationException("Offline network reader accepted an active WAL.");
                }
                catch(IOException ex) when(ex.Message.Contains("Datenbank-Journal")) {}
                var reader=new LiveCatalog(CatalogPath,CancellationToken.None,offlineReadOnly:false);
                if(reader.Images.Count!=6||reader.Images.Any(e=>e.FileName=="UNCOMMITTED"))throw new InvalidDataException("Read-only WAL snapshot failed.");
                if(reader.FolderRepresentatives.Count!=1||reader.FolderRepresentatives[1].FileName!=reader.Images.OrderBy(e=>e.FileName,StringComparer.OrdinalIgnoreCase).First().FileName)throw new InvalidDataException("Folder representative selection differs from the original filename rule.");
                var previews=reader.ReadPreviews(reader.Images,CancellationToken.None);
                if(previews.Count!=6||previews.Values.Any(b=>b is null))throw new InvalidDataException("Live cache read failed.");
                using var read=reader.Database.OpenConnection();using var write=read.CreateCommand();write.CommandText="DELETE FROM images;";
                try { write.ExecuteNonQuery(); throw new InvalidOperationException("Preview allowed a database write."); }
                catch(SqliteException e) when(e.SqliteErrorCode==8) {}
                if(LiveCatalog.ValidPack(reader.Images[0] with {PackFile="../pcasa.db",ByteLength=1}))throw new InvalidDataException("Unsafe cache path.");
                pending.Rollback();
            }
            SqliteConnection.ClearAllPools();
            _dbHash=SHA256.HashData(File.ReadAllBytes(CatalogPath));_packHash=SHA256.HashData(File.ReadAllBytes(PackPath));_appearanceHash=SHA256.HashData(File.ReadAllBytes(AppearancePath));
            // Model a read-only SMB mount: no permission to create SQLite
            // sidecar files even though the closed DB retains its WAL header.
            var before=Directory.GetFileSystemEntries(catalogRoot).Order().ToArray();
            if(!OperatingSystem.IsWindows())
            {
                var oldMode=File.GetUnixFileMode(catalogRoot);
                try
                {
                    File.SetUnixFileMode(catalogRoot,UnixFileMode.UserRead|UnixFileMode.UserExecute);
                    VerifyOfflineCatalog();
                }
                finally{File.SetUnixFileMode(catalogRoot,oldMode);}
            }
            else VerifyOfflineCatalog();
            if(!before.SequenceEqual(Directory.GetFileSystemEntries(catalogRoot).Order()))
                throw new InvalidDataException("Offline network reader created sidecar files.");
            VerifyUnchanged();
        }
        catch { Dispose(); throw; }
    }
    private void VerifyOfflineCatalog()
    {
        var reader=new LiveCatalog(CatalogPath,CancellationToken.None,offlineReadOnly:true);
        if(reader.Roots.Single().LocalPath!=@"S:\Fotos"||reader.Images.Count!=6||
            reader.ReadPreviews(reader.Images,CancellationToken.None).Values.Any(b=>b is null))
            throw new InvalidDataException("Read-only offline Windows catalog/cache failed.");
        using var conn=reader.Database.OpenConnection();using var write=conn.CreateCommand();
        write.CommandText="DELETE FROM images;";
        try {write.ExecuteNonQuery();throw new InvalidOperationException("Offline network reader allowed writes.");}
        catch(SqliteException ex) when(ex.SqliteErrorCode==8) {}
    }
    public void VerifyUnchanged()
    {
        if(!_dbHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(CatalogPath)))||!_packHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(PackPath)))||!_appearanceHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(AppearancePath))))
            throw new InvalidDataException("Prototype modified the catalog or packed thumbnail cache.");
    }
    public void Dispose()
    {
        // Only this test process owns these pools.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if(Directory.Exists(_root))Directory.Delete(_root,true);
    }
}
