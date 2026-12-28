using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;
using PCasa.App.Services;

// This same small public-API probe is compiled against the released
// predecessor AND the candidate. Never substitute a current freshly
// initialized catalog for the predecessor's actual schema.
if(args.Length!=2)throw new ArgumentException("Usage: create|verify catalog.db");
var file=Path.GetFullPath(args[1]);
if(args[0]=="create")
{
    if(File.Exists(file))throw new IOException("Previous release fixture already exists.");
    var manifest=Create(file);
    File.WriteAllText(file+".schema.json",JsonSerializer.Serialize(manifest));
    Console.WriteLine($"Created predecessor catalog schema v{manifest.Generation}.");
}
else if(args[0]=="verify") Verify(file);
else throw new ArgumentException("Unknown schema probe operation.");

static Manifest Create(string file)
{
    var db=new LocalDatabase(file);db.Initialize();
    var catalog=Objects(db);
    InitializeServices(db);
    var photos=Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(file)!,
        Path.GetFileNameWithoutExtension(file)+"-photos")).FullName;
    var image=Path.Combine(photos,"schema-fixture.jpg");
    File.WriteAllText(image,"fixture");
    var folders=new FolderRepository(db);folders.Add(photos);
    var root=folders.GetAll().Single();
    using(var connection=db.OpenConnection())
    using(var cmd=connection.CreateCommand())
    {
        cmd.CommandText="""
            INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
            VALUES(1701,$folder,$path,$path,'schema-fixture.jpg','.jpg',7,1,100,100,'','now');
            INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks) VALUES(1701,'SchemaUpgradeFixture',1);
            INSERT INTO image_favorites(image_id) VALUES(1701);
            INSERT INTO virtual_folders(id,parent_id,name)
            VALUES('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',NULL,'Schema parent'),
                  ('bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','Schema child');
            INSERT INTO virtual_folder_images(folder_id,image_id)
            VALUES('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',1701),('bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb',1701);
            """;
        cmd.Parameters.AddWithValue("$folder",root.Id);
        cmd.Parameters.AddWithValue("$path",image);
        cmd.ExecuteNonQuery();
    }
    new DurablePackageJournal(db).Put("schema-upgrade:fixture","tag-edit-v2","{}",
        SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
    db.Initialize();
    AssertFixture(db);
    return new Manifest(ReadyGeneration(db),catalog,Objects(db));
}

static void InitializeServices(LocalDatabase db)
{
    _=new DurablePackageJournal(db);
    _=new SchedulerTaskOrderStore(db);
    _=new DurableGalleryTransferJournal(db);
}

static void Verify(string file)
{
    var old=JsonSerializer.Deserialize<Manifest>(File.ReadAllText(file+".schema.json"))
        ??throw new InvalidDataException("Predecessor schema manifest missing.");
    var previous=new LocalDatabase(file);
    if(ReadyGeneration(previous)!=old.Generation ||
       !Objects(previous).SequenceEqual(old.AllObjects))
        throw new Exception("Predecessor fixture does not have its original matching ready marker/schema.");
    AssertFixture(previous);
    var directory=Path.GetDirectoryName(file)!;
    var currentFile=Path.Combine(directory,"candidate-fresh.db");
    var current=Create(currentFile);
    bool changed=!old.AllObjects.SequenceEqual(current.AllObjects);
    if(current.Generation<old.Generation || (changed&&current.Generation<=old.Generation))
    {
        var before=old.AllObjects.ToHashSet();var after=current.AllObjects.ToHashSet();
        throw new Exception($"Catalog schema changed without advancing the application generation (v{old.Generation} -> v{current.Generation}). "+
            $"Removed/changed: {string.Join(", ",before.Except(after).Select(x=>x.Name))}; "+
            $"Added/changed: {string.Join(", ",after.Except(before).Select(x=>x.Name))}");
    }

    var forgedFile=Path.Combine(directory,"candidate-forged-marker.db");
    Backup(previous,forgedFile);
    // Test the genuine previous release AND a database which falsely
    // claims the current ready generation at its own SQLite schema cookie.
    Stamp(new LocalDatabase(forgedFile),current.Generation);
    MigrateAndCheck(file,old,current);
    MigrateAndCheck(forgedFile,old,current);

    // Independent absence checks: if several objects were introduced in
    // one release, validating one must not conceal a missing second one.
    // FTS shadow tables are owned by their virtual table, not by the app.
    var oldKeys=old.AllObjects.Select(x=>(x.Type,x.Name)).ToHashSet();
    var freshDb=new LocalDatabase(Path.Combine(directory,"candidate-empty.db"));
    freshDb.Initialize();InitializeServices(freshDb);freshDb.Initialize();
    foreach(var item in current.AllObjects.Where(x=>!oldKeys.Contains((x.Type,x.Name))&&!x.Shadow))
    {
        var probeFile=Path.Combine(directory,"missing-"+Guid.NewGuid().ToString("N")+".db");
        Backup(freshDb,probeFile);
        var probe=new LocalDatabase(probeFile);
        Execute(probe,$"DROP {item.Type.ToUpperInvariant()} IF EXISTS {Quote(item.Name)};");
        Stamp(probe,current.Generation);
        try
        {
            probe.Initialize();
            AssertSchema(probe,current.CatalogObjects,Array.Empty<SchemaObject>());
            InitializeServices(probe);probe.Initialize();
            AssertSchema(probe,current.AllObjects,Array.Empty<SchemaObject>());
        }
        catch(Exception ex)
        {
            throw new Exception($"Current ready marker bypasses repair of missing {item.Type} {item.Name}.",ex);
        }
    }
    Console.WriteLine($"PASS: real released v{old.Generation} -> v{current.Generation}; schema generation, matching and forged ready markers, catalog preservation and idempotence.");
}

static void MigrateAndCheck(string file,Manifest old,Manifest current)
{
    var db=new LocalDatabase(file);db.Initialize();
    // Check the central catalog before a journal constructor could change
    // the SQLite cookie and incidentally force a second initialization.
    AssertSchema(db,current.CatalogObjects,old.CatalogObjects.Except(current.CatalogObjects).ToArray());
    InitializeServices(db);db.Initialize();
    AssertSchema(db,current.AllObjects,old.AllObjects.Except(current.AllObjects).ToArray());
    AssertFixture(db);
    // Exercise the new behavior on the genuine upgraded catalog, not
    // merely the separately-created fresh CoreTests fixture. The API for
    // direct removal already exists in the predecessor, so the shared
    // probe still compiles against both versions.
    var virtualFolders=new VirtualFolderRepository(db);
    const string parent="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",child="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    virtualFolders.Remove(parent,new long[]{1701});
    if(!virtualFolders.ReadIds(parent).SetEquals(new long[]{1701})||
       !virtualFolders.ReadIds(child).SetEquals(new long[]{1701}))
        throw new Exception("Upgraded virtual parent removal removed child membership.");
    virtualFolders.Assign(parent,new long[]{1701});
    // Exercise the new pending-reference relocation trigger on the actual
    // migrated table; the original catalog identity and metadata must stay.
    Execute(db,"""
        INSERT INTO virtual_folders(id,parent_id,name) VALUES('cccccccccccccccccccccccccccccccc',NULL,'Schema pending');
        INSERT INTO virtual_folder_pending_images(folder_id,canonical_path,local_path)
          SELECT 'cccccccccccccccccccccccccccccccc',canonical_path,local_path FROM images WHERE id=1701;
        UPDATE images SET canonical_path=canonical_path WHERE id=1701;
        """);
    if(!virtualFolders.ReadIds("cccccccccccccccccccccccccccccccc").SetEquals(new long[]{1701}))
        throw new Exception("Upgraded pending path trigger did not preserve catalog identity.");
    using(var connection=db.OpenConnection())using(var cmd=connection.CreateCommand())
    {
        cmd.CommandText="SELECT COUNT(*) FROM virtual_folder_pending_images";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)throw new Exception("Resolved reference remained pending.");
    }
    var cookie=Cookie(db);
    db.Initialize();
    if(Cookie(db)!=cookie||ReadyGeneration(db)!=current.Generation)
        throw new Exception("Repeated initialization changed the schema or omitted the current ready marker.");
    AssertFixture(db);
}

static void AssertSchema(LocalDatabase db,SchemaObject[] expected,SchemaObject[] former)
{
    var actual=Objects(db).ToDictionary(x=>(x.Type,x.Name));
    foreach(var item in expected)
        if(!actual.TryGetValue((item.Type,item.Name),out var found)||found!=item)
            throw new Exception($"Required migrated schema differs from candidate: {item.Type} {item.Name}");
    var required=expected.Select(x=>(x.Type,x.Name)).ToHashSet();
    foreach(var item in former)
        if(!required.Contains((item.Type,item.Name))&&actual.ContainsKey((item.Type,item.Name)))
            throw new Exception($"Retired schema object still present: {item.Type} {item.Name}");
}

static SchemaObject[] Objects(LocalDatabase db)
{
    using var connection=db.OpenConnection();
    // sqlite_autoindex and sqlite_sequence are engine internals. Table
    // declarations retain PK/UNIQUE/CHECK/FK, indexes/triggers/views their SQL.
    using var cmd=connection.CreateCommand();
    cmd.CommandText="""
        SELECT type,name,tbl_name,COALESCE(sql,''),EXISTS(
            SELECT 1 FROM pragma_table_list p WHERE p.name=m.name AND p.type='shadow')
        FROM sqlite_master m
        WHERE name NOT LIKE 'sqlite_%' AND type IN ('table','index','view','trigger')
        ORDER BY type,name;
        """;
    using var rows=cmd.ExecuteReader();
    var result=new List<SchemaObject>();
    while(rows.Read())
        result.Add(new SchemaObject(rows.GetString(0),rows.GetString(1),rows.GetString(2),
            rows.GetString(3).Trim(),rows.GetInt64(4)!=0));
    return result.ToArray();
}

static long Cookie(LocalDatabase db)
{
    using var c=db.OpenConnection();using var cmd=c.CreateCommand();
    cmd.CommandText="PRAGMA schema_version;";return Convert.ToInt64(cmd.ExecuteScalar());
}

static int ReadyGeneration(LocalDatabase db)
{
    var cookie=Cookie(db);
    using var c=db.OpenConnection();using var cmd=c.CreateCommand();
    cmd.CommandText="SELECT migration_key FROM catalog_migrations WHERE migration_key LIKE 'catalog-schema-ready-v%:%';";
    using var rows=cmd.ExecuteReader();int generation=-1;
    const string prefix="catalog-schema-ready-v";
    while(rows.Read())
    {
        var key=rows.GetString(0);var parts=key[prefix.Length..].Split(':');
        if(parts.Length==2&&int.TryParse(parts[0],out int version)&&long.TryParse(parts[1],out long stamp)&&stamp==cookie)
            generation=Math.Max(generation,version);
    }
    if(generation<0)throw new Exception("No matching application schema-ready marker.");
    return generation;
}

static void Stamp(LocalDatabase db,int generation)
{
    var cookie=Cookie(db);
    using var c=db.OpenConnection();using var cmd=c.CreateCommand();
    cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
    cmd.Parameters.AddWithValue("$key",$"catalog-schema-ready-v{generation}:{cookie}");
    cmd.ExecuteNonQuery();
}

static void AssertFixture(LocalDatabase db)
{
    using var c=db.OpenConnection();using var cmd=c.CreateCommand();
    cmd.CommandText="""
        SELECT COUNT(*) FROM images i JOIN image_tags t ON t.image_id=i.id
        JOIN image_favorites f ON f.image_id=i.id
        WHERE i.id=1701 AND i.file_name='schema-fixture.jpg' AND t.keywords='SchemaUpgradeFixture'
        AND (SELECT COUNT(*) FROM virtual_folder_images m WHERE m.image_id=i.id AND
             m.folder_id IN ('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'))=2;
        """;
    if(Convert.ToInt32(cmd.ExecuteScalar())!=1||
       !new DurablePackageJournal(db).Pending().Any(row=>row.Key=="schema-upgrade:fixture")||
       !new VirtualFolderRepository(db).ReadIds("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa").SetEquals(new long[]{1701})||
       !new VirtualFolderRepository(db).ReadIds("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb").SetEquals(new long[]{1701}))
        throw new Exception("Schema migration lost image identity, tags, favorites or a durable request.");
}

static void Backup(LocalDatabase source,string destination)
{
    using var from=source.OpenConnection();
    using var to=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=destination}.ToString());
    to.Open();from.BackupDatabase(to);
}

static void Execute(LocalDatabase db,string sql)
{
    using var c=db.OpenConnection();using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();
}

static string Quote(string name)=>"\""+name.Replace("\"","\"\"")+"\"";

internal sealed record SchemaObject(string Type,string Name,string Table,string Sql,bool Shadow);
internal sealed record Manifest(int Generation,SchemaObject[] CatalogObjects,SchemaObject[] AllObjects);
