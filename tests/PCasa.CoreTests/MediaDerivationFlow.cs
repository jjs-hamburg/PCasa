using System.Security.Cryptography;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class MediaDerivationFlow
{
    internal static void Run(string directory)
    {
        var workspace=Path.Combine(directory,"derivation-flow");
        var pictures=Path.Combine(workspace,"pictures");
        Directory.CreateDirectory(pictures);
        var db=new LocalDatabase(Path.Combine(workspace,"catalog.db"));
        db.Initialize();
        db.Initialize();
        var roots=new FolderRepository(db);
        roots.Add(pictures);
        var root=roots.GetAll().Single();
        var catalog=new ImageCatalogRepository(db);
        var scanner=new FolderScanner(catalog,new TestImportMedia(workspace),roots,
            new BrowseThumbnailProfileRepository(db),()=>new TestExifReader());
        var relations=new MediaDerivationRepository(db);
        string FileAt(string name,byte n)
        {
            var path=Path.Combine(pictures,name);
            File.WriteAllBytes(path,new byte[]{n,2,3});
            return path;
        }
        long Import(string path)
        {
            scanner.ScanFile(root,path);
            return catalog.GetImageId(path) ?? throw new Exception("Derivation import failed: "+path);
        }
        static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        static void Require(bool condition,string message)
        {
            if(!condition)throw new Exception("Media derivation: "+message);
        }
        var a=FileAt("a.arw",1);
        var b=FileAt("b.arw",2);
        var jpeg=FileAt("developed.jpg",3);
        var panorama=FileAt("panorama.jpg",4);
        var aid=Import(a);var bid=Import(b);var jid=Import(jpeg);var pid=Import(panorama);
        relations.RecordPublication("raw-1",[aid],[Hash(a)],jid,Hash(jpeg),MediaDerivationKind.Raw);
        relations.RecordPublication("pan-1",[aid,bid],[Hash(a),Hash(b)],pid,Hash(panorama),MediaDerivationKind.Panorama);
        relations.RecordPublication("pan-1",[aid,bid],[Hash(a),Hash(b)],pid,Hash(panorama),MediaDerivationKind.Panorama);
        Require(relations.Related(aid).Count==2 && relations.Related(pid).Count==2,"typed, idempotent bidirectional links");
        var browse=new BrowseCacheRepository(db);
        foreach(var index in new[]{browse.GetGalleryProjection(192),browse.GetGalleryIndex(192)})
        {
            var entries=index.ToDictionary(x=>x.ImageId);
            Require(entries[aid].IsRawDeveloped && entries[aid].IsPanoramaSource &&
                !entries[bid].IsRawDeveloped && entries[bid].IsPanoramaSource &&
                entries[pid].IsPanoramaResult && !entries[jid].IsPanoramaResult,"independent flags in both projections");
        }
        var moved=Path.Combine(pictures,"renamed.jpg");
        File.Move(jpeg,moved);
        var mid=Import(moved);
        Require(relations.Related(mid).Any(x=>x.ImageId==aid && x.IsSource),"confirmed add-first move");
        new CatalogRemovalService(db).RemovePath(root.Id,jpeg,deferCleanup:true);
        var copy=Path.Combine(pictures,"copy.jpg");
        File.Copy(moved,copy);
        var cid=Import(copy);
        Require(relations.Related(cid).Count==0,"identical copy must not steal relationship");
        File.Delete(copy);
        new CatalogRemovalService(db).DetachImage(cid,copy,forgetDerivation:true);
        var movedAgain=Path.Combine(pictures,"moved-again.jpg");
        File.Move(moved,movedAgain);
        new CatalogRemovalService(db).RemovePath(root.Id,moved,deferCleanup:true);
        var mid2=Import(movedAgain);
        Require(relations.Related(mid2).Any(x=>x.ImageId==aid),"delete-first move");
        File.Delete(movedAgain);
        Require(new CatalogRemovalService(db).DetachImage(mid2,movedAgain,forgetDerivation:true),"explicit removal");
        Require(relations.Related(aid).Count==1 &&
            browse.GetGalleryProjection(192).Single(x=>x.ImageId==aid).IsRawDeveloped,"delete link, retain historic status");
        var outside=Path.Combine(workspace,"outside.jpg");
        File.WriteAllBytes(outside,new byte[]{5,2,3});
        relations.RecordPublication("raw-outside",[bid],[Hash(b)],null,Hash(outside),MediaDerivationKind.Raw);
        Require(relations.Related(bid).Count==1,"unmonitored output has no navigation target");
        var later=Path.Combine(pictures,"later.jpg");
        File.Move(outside,later);
        var lid=Import(later);
        Require(relations.Related(lid).Any(x=>x.ImageId==bid),"later import binds unique verified output");
        Console.WriteLine("Media derivation regression checks passed.");
    }
}
