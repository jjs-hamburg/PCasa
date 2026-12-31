using System.IO;
using System.Text.Json;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private SchedulerTaskPackage BuildFaceRegionWritePackage(string key,string payload)
    {
        if(!key.StartsWith(FaceRegionJournal.KeyPrefix,StringComparison.Ordinal))
            throw new InvalidDataException("Invalid face-region write identity.");
        var recipe=JsonSerializer.Deserialize<XmpFaceRegions.Recipe>(payload)
            ??throw new InvalidDataException("Invalid face-region write recipe.");
        if(recipe.Changes is not {Length:>0}||
            recipe.Changes.Select(x=>x.ImageId).Distinct().Count()!=recipe.Changes.Length)
            throw new InvalidDataException("Invalid face-region write scope.");
        var package=new SchedulerTaskPackage(key);
        for(int i=0;i<recipe.Changes.Length;i++)
        {
            var change=recipe.Changes[i];int index=i;
            package.AddStep(token=>
            {
                _scheduler.ReportProgress(key,"Gesichtspositionen in XMP schreiben",index,recipe.Changes.Length);
                WriteFaceRegionChange(key,change,token);
                _scheduler.ReportProgress(key,"Gesichtspositionen in XMP schreiben",index+1,recipe.Changes.Length);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private string? RegionSourcePath(long id)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT local_path FROM images WHERE id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteScalar() as string;
    }

    private void WriteFaceRegionChange(string key,XmpFaceRegions.Change original,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path=RegionSourcePath(original.ImageId);
        if(path is null)return; // catalog image was explicitly removed
        if(!XmpFaceRegions.SupportsPath(path))
            throw new InvalidDataException("Original file format changed; XMP positions were not written.");
        if(!_scheduler.SourceAvailability.CanAccess(path,token))
            throw new DurablePackageRetryException("Quelle nicht erreichbar: "+path);
        using var source=SourceFileLocks.Enter(path,token);
        if(!string.Equals(path,RegionSourcePath(original.ImageId),StringComparison.OrdinalIgnoreCase))
            throw new DurablePackageRetryException("Originalpfad wurde geändert.");
        var change=FaceRegionJournal.RemoveSuperseded(_database,key,original);
        if(change.Added.Length==0&&change.Removed.Length==0)return;
        var before=new FileInfo(path);
        long size=before.Length,ticks=before.LastWriteTimeUtc.Ticks;
        using var mutation=OriginalFileMutationReceipts.Begin(path);
        using var lease=MetadataWriteScope.RentWriter();
        var writer=lease.Value;
        writer.WriteFaceRegions(path,change.Removed,change.Added,
            local=>VipsFaceInference.MatchesPixelFingerprint(local,local,change.PixelFingerprint,token),token);
        var verified=writer.LastVerifiedExif??throw new InvalidDataException("Missing verified XMP receipt.");
        var after=new FileInfo(path);
        _=after.Length; // load source stamps before the catalog admission
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        if(!MetadataCatalogRevision.TryAdvanceStamp(db,tx,change.ImageId,path,size,ticks,after))
            return; // physical write verified; inventory owns stale catalog revisions
        MetadataCatalogRevision.PublishExif(db,tx,change.ImageId,after,verified,verified.DateTimeOriginal);
        MetadataCatalogRevision.RecordVerifiedWrite(db,tx,change.ImageId,after,writer.LastMetadataHash);
        var folders=CatalogChanges.AffectedPhotoFolders(db,tx,[change.ImageId]);
        tx.Commit();admission.Dispose();
        mutation.Confirm(after.Length,after.LastWriteTimeUtc.Ticks);
        CatalogChanges.PublishPhotoFoldersChanged(folders);
    }
}
