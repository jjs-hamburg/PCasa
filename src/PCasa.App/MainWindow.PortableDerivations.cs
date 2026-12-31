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
            var exif=reader.Read(path,token);
            var values=PortableMediaRelations.Values(exif.Json);
            if(PortableMediaRelations.Identity(values) is { } known)
            {
                PublishExistingPortableExif(id,path,exif);
                return known;
            }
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
        _=after.Length; // load source stamps before the catalog admission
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

    // Reusing an already-written XMP identity must also recover its catalog
    // projection, for example after an interrupted import.
    private void PublishExistingPortableExif(long id,string path,ImageExifData exif)
    {
        var info=new FileInfo(path);
        _=info.Length; // load source stamps before the catalog admission
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM images WHERE id=$id AND local_path=$path COLLATE NOCASE
                 AND file_size=$size AND modified_utc_ticks=$ticks);
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$path",path);
        cmd.Parameters.AddWithValue("$size",info.Length);cmd.Parameters.AddWithValue("$ticks",info.LastWriteTimeUtc.Ticks);
        if(Convert.ToInt32(cmd.ExecuteScalar())==0)return;
        MetadataCatalogRevision.PublishExif(db,tx,id,info,exif,exif.DateTimeOriginal);
        var folders=CatalogChanges.AffectedPhotoFolders(db,tx,[id]);
        tx.Commit();admission.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(folders);
    }

    private enum PortableLinkOutcome { Failed,Added,Existing,Conflict }

    internal static bool DevelopmentPairMatchesSelection(string source,string output,string sourceDirectory,string outputDirectory)
        => string.Equals(Path.GetDirectoryName(source),Path.TrimEndingDirectorySeparator(sourceDirectory),StringComparison.OrdinalIgnoreCase)&&
           string.Equals(Path.GetDirectoryName(output),Path.TrimEndingDirectorySeparator(outputDirectory),StringComparison.OrdinalIgnoreCase)&&
           string.Equals(Path.GetFileNameWithoutExtension(source),Path.GetFileNameWithoutExtension(output),StringComparison.OrdinalIgnoreCase)&&
           !string.Equals(source,output,StringComparison.OrdinalIgnoreCase);

    private PortableLinkOutcome PersistManualPortablePair(long sourceId,long outputId,CancellationToken token,
        string? recipeKey=null,string? sourceDirectory=null,string? outputDirectory=null)
    {
        var repo=new PhotoViewerImageRepository(_database);
        var source=repo.Get(sourceId);var output=repo.Get(outputId);
        if(source is null||output is null)return PortableLinkOutcome.Failed;
        if(sourceDirectory is not null&&outputDirectory is not null&&
            !DevelopmentPairMatchesSelection(source.LocalPath,output.LocalPath,sourceDirectory,outputDirectory))
            return PortableLinkOutcome.Conflict;
        if(recipeKey is not null)RequireEarlierImageFileOperations(recipeKey,source.LocalPath,output.LocalPath);
        var key=PortableSourceIdentity(sourceId,source.LocalPath,
            source.ContentFingerprint is {Length:32} fingerprint?Convert.ToHexString(fingerprint):null,token);
        if(key is null)return PortableLinkOutcome.Failed;
        try
        {
            using var lease=SourceFileLocks.Enter(output.LocalPath,token);
            using var reader=new ImageExifReader();
            var exif=reader.Read(output.LocalPath,token);
            var old=PortableMediaRelations.Values(exif.Json);
            // An unindexed output's own XMP is equally authoritative. Never
            // silently add a second RAW original to a different known one.
            var rawKeys=PortableMediaRelations.Sources(old).Where(x=>!x.Panorama).Select(x=>x.Key).ToArray();
            if(rawKeys.Any(x=>x!=key))return PortableLinkOutcome.Conflict;
            var identity=PortableMediaRelations.Identity(old)??PortableMediaRelations.NewIdentity();
            if(identity==key)return PortableLinkOutcome.Conflict;
            var values=old.Where(x=>!x.StartsWith(PortableMediaRelations.Prefix+"asset:",StringComparison.Ordinal))
                .Append(PortableMediaRelations.Asset(identity)).Append(PortableMediaRelations.Relation(key,false))
                .Distinct(StringComparer.Ordinal).ToArray();
            if(old.ToHashSet(StringComparer.Ordinal).SetEquals(values))
            {
                // Explicitly recreating an existing pair republishes its revision
                // for other catalogs which may have missed the original XMP write.
                // No second metadata rewrite and no change to the RAW source.
                var info=new FileInfo(output.LocalPath);
                var size=info.Length;var ticks=info.LastWriteTimeUtc.Ticks;
                var hash=ContentHashService.HashFile(output.LocalPath,token);
                using var mutation=OriginalFileMutationReceipts.Begin(output.LocalPath);
                SourceRevisionPolicy.MarkWritten(output.LocalPath,info.LastWriteTimeUtc);
                var after=new FileInfo(output.LocalPath);
                _=after.Length; // load source stamps before the catalog admission
                using var admission=_database.EnterCatalogWrite();
                using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
                if(!MetadataCatalogRevision.TryAdvanceStamp(db,tx,outputId,output.LocalPath,size,ticks,after))
                    return PortableLinkOutcome.Failed;
                MetadataCatalogRevision.PublishExif(db,tx,outputId,after,exif,exif.DateTimeOriginal);
                MetadataCatalogRevision.RecordVerifiedWrite(db,tx,outputId,after,
                    new OriginalFileMutationReceipts.MetadataHashProof(output.LocalPath,hash,hash));
                var folders=CatalogChanges.AffectedPhotoFolders(db,tx,[outputId]);
                tx.Commit();admission.Dispose();
                mutation.Confirm(after.Length,after.LastWriteTimeUtc.Ticks);
                CatalogChanges.PublishPhotoFoldersChanged(folders);
                return Confirmed()?PortableLinkOutcome.Existing:PortableLinkOutcome.Failed;
            }
            return WriteCatalogPortableRelations(outputId,output.LocalPath,values,reader,token)&&Confirmed()
                ?PortableLinkOutcome.Added:PortableLinkOutcome.Failed;
            bool Confirmed()=>new MediaDerivationRepository(_database).Related(outputId).Any(row=>row.ImageId==sourceId&&row.IsSource&&row.Kind==MediaDerivationKind.Raw);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Derivation.PortableOutput",ex);return PortableLinkOutcome.Failed;}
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
