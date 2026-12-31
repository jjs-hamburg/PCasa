using System.Security.Cryptography;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.AvaloniaPrototype;

// Actual PCasa backup writer + existing native SQLite schema; no user data.
internal sealed class BackupFixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),"PCasa-AvaloniaFixture-"+Guid.NewGuid().ToString("N"));
    public string Archive => Path.Combine(_root,"fixture.zip");
    private readonly byte[] _hash;

    public BackupFixture()
    {
        Directory.CreateDirectory(_root);
        try
        {
            var catalogRoot=Path.Combine(_root,"catalog");
            var profile=Path.Combine(_root,"profile");
            var sources=Path.Combine(_root,"Fotos");
            Directory.CreateDirectory(sources);
            Directory.CreateDirectory(profile);
            var dbPath=Path.Combine(catalogRoot,"pcasa.db");
            var db=new LocalDatabase(dbPath); db.Initialize();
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
                using var folder=conn.CreateCommand();
                folder.CommandText="INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc) VALUES (1,$root,$path,$path,'Fotos','2026-01-01');";
                folder.Parameters.AddWithValue("$root",root.Id); folder.Parameters.AddWithValue("$path",sources);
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
                    cmd.Parameters.AddWithValue("$path",Path.Combine(sources,Path.GetFileName(photos[i])));
                    cmd.Parameters.AddWithValue("$name",Path.GetFileName(photos[i]));
                    cmd.Parameters.AddWithValue("$size",bytes.Length); cmd.Parameters.AddWithValue("$pack",packName);
                    cmd.Parameters.AddWithValue("$offset",offset); cmd.ExecuteNonQuery();
                }
            }
            new DatabaseMaintenance(catalogRoot,profile,_root).Backup(Archive);
            _hash=SHA256.HashData(File.ReadAllBytes(Archive));
            using var preview=new DatabaseMaintenance.BackupPreview(Archive);
            using var read=preview.Catalog.OpenConnection();
            using var write=read.CreateCommand(); write.CommandText="DELETE FROM images;";
            try { write.ExecuteNonQuery(); throw new InvalidOperationException("Preview allowed a database write."); }
            catch(Microsoft.Data.Sqlite.SqliteException e) when(e.SqliteErrorCode==8) {}
            if(!preview.PreparePack(packName)||preview.PreparePack("../pcasa.db"))
                throw new InvalidDataException("Packed-preview path boundary failed.");
        }
        catch { Dispose(); throw; }
    }
    public void VerifyArchiveUnchanged()
    {
        if(!_hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(Archive))))
            throw new InvalidDataException("Prototype changed its input backup.");
    }
    public void Dispose()
    {
        // Only this test process owns these pools.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if(Directory.Exists(_root))Directory.Delete(_root,true);
    }
}
