using System.IO;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // One source lease and the existing metadata-only catalog revision path.
    // RAW containers have no proven lossless XMP writer: use their verified
    // SHA-256 without touching the camera original.
    private string? PortableSourceIdentity(long id,string path,string? fallback,CancellationToken token)
    {
        try
        {
            using var lease=SourceFileLocks.Enter(path,token);
            using var reader=new ImageExifReader();
            var values=PortableMediaRelations.Values(reader.Read(path,token).Json);
            if(PortableMediaRelations.Identity(values) is { } known)return known;
            if(Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif")
            {
                var identity=PortableMediaRelations.NewIdentity();
                var next=values.Where(x=>!x.StartsWith(PortableMediaRelations.Prefix+"asset:",StringComparison.Ordinal))
                    .Append(PortableMediaRelations.Asset(identity)).ToArray();
                if(WriteCatalogPortableRelations(id,path,next,reader,token))return identity;
            }
            return PortableMediaRelations.HashIdentity(WriteHash(path));
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Derivation.PortableSource",ex);
            return PortableMediaRelations.HashIdentity(fallback);
        }
    }

    // Caller owns the source lease. A catalog revision must never bless a
    // stale hash or publish a receipt for an unverified physical write.
    private bool WriteCatalogPortableRelations(long id,string path,string[] values,
        ImageExifReader reader,CancellationToken token)
    {
        // Only formats with a verified pixel-preserving original-write path.
        if(Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".gif"))
            return false;
        var before=new FileInfo(path);
        var size=before.Length;var ticks=before.LastWriteTimeUtc.Ticks;
        using var mutation=OriginalFileMutationReceipts.Begin(path);
        using var writer=new ExifToolKeywordWriter.Session{CaptureMetadataHash=true,ForceStagedJpegWrites=true};
        writer.WritePortableRelations(path,values,token);
        var verified=writer.LastVerifiedExif??reader.Read(path,CancellationToken.None);
        if(!PortableMediaRelations.Values(verified.Json).ToHashSet(StringComparer.Ordinal).SetEquals(values))
            throw new InvalidDataException("Portable XMP relation was not verified.");
        var after=new FileInfo(path);
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        if(!MetadataCatalogRevision.TryAdvanceStamp(db,tx,id,path,size,ticks,after)||
            !ContentHashService.RecordVerifiedHash(db,tx,id,after,writer.LastMetadataHash))
            return true; // physical metadata verified; normal inventory owns any stale catalog revision
        MetadataCatalogRevision.PublishExif(db,tx,id,after,verified,verified.DateTimeOriginal);
        OriginalFileMutationReceipts.RecordConfirmed(db,tx,id,after);
        var folders=CatalogChanges.AffectedPhotoFolders(db,tx,[id]);
        tx.Commit();admission.Dispose();
        mutation.Confirm(after.Length,after.LastWriteTimeUtc.Ticks);
        CatalogChanges.PublishPhotoFoldersChanged(folders);
        return true;
    }

    private bool PersistManualPortablePair(long sourceId,long outputId,CancellationToken token)
    {
        var repo=new PhotoViewerImageRepository(_database);
        var source=repo.Get(sourceId);var output=repo.Get(outputId);
        if(source is null||output is null)return false;
        var key=PortableSourceIdentity(sourceId,source.LocalPath,
            source.ContentFingerprint is {Length:32} fingerprint?Convert.ToHexString(fingerprint):null,token);
        if(key is null)return false;
        try
        {
            using var lease=SourceFileLocks.Enter(output.LocalPath,token);
            using var reader=new ImageExifReader();
            var old=PortableMediaRelations.Values(reader.Read(output.LocalPath,token).Json);
            var identity=PortableMediaRelations.Identity(old)??PortableMediaRelations.NewIdentity();
            var values=old.Where(x=>!x.StartsWith(PortableMediaRelations.Prefix+"asset:",StringComparison.Ordinal))
                .Append(PortableMediaRelations.Asset(identity)).Append(PortableMediaRelations.Relation(key,false))
                .Distinct(StringComparer.Ordinal).ToArray();
            if(old.ToHashSet(StringComparer.Ordinal).SetEquals(values))return true;
            return WriteCatalogPortableRelations(outputId,output.LocalPath,values,reader,token);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Derivation.PortableOutput",ex);return false;}
    }

    // Staged external output is still private. Assign its own UUID, never
    // propagate the copied source UUID or an unrelated derivation reference.
    private void StampPortablePublication(string staged,bool panorama,long[] ids,string[] paths,
        string?[] hashes,CancellationToken token)
    {
        var keys=new List<string>();
        for(int i=0;i<ids.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            var key=PortableSourceIdentity(ids[i],paths[i],hashes[i],token);
            if(key is not null)keys.Add(key);
        }
        var candidate=staged;
        try
        {
            // Native-only result formats must not risk the sole accepted
            // result on a failed metadata write. Work on a private candidate.
            if(Path.GetExtension(staged).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".gif"))
            {
                candidate=Path.Combine(Path.GetDirectoryName(staged)!,
                    ".pcasa-portable-"+Guid.NewGuid().ToString("N")+Path.GetExtension(staged));
                File.Copy(staged,candidate);
            }
            using var reader=new ImageExifReader();
            var previous=PortableMediaRelations.Values(reader.Read(candidate,token).Json);
            var values=previous.Where(x=>!x.StartsWith(PortableMediaRelations.Prefix,StringComparison.Ordinal))
                .Append(PortableMediaRelations.Asset(PortableMediaRelations.NewIdentity()))
                .Concat(keys.Distinct().Select(x=>PortableMediaRelations.Relation(x,panorama)))
                .Concat(panorama?new[]{PortableMediaRelations.Panorama}:Array.Empty<string>()).ToArray();
            using var writer=new ExifToolKeywordWriter.Session{ForceStagedJpegWrites=true};
            writer.WritePortableRelations(candidate,values,token);
            var actual=writer.LastVerifiedExif??reader.Read(candidate,token);
            if(!PortableMediaRelations.Values(actual.Json).ToHashSet(StringComparer.Ordinal).SetEquals(values))
                throw new InvalidDataException("Portable output metadata was not verified.");
            if(candidate!=staged)
            {
                EditableImageFormats.ValidateStillImage(candidate);
                File.Move(candidate,staged,overwrite:true);
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Derivation.PortablePublication",ex);}
        finally
        {
            if(candidate!=staged && File.Exists(candidate))
                try{File.Delete(candidate);}catch(IOException ex){PCasaDiagnostics.Write("Derivation.PortableCleanup",ex);}
        }
    }
}
