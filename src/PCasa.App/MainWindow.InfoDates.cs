using System.IO;
using System.Text.Json;
using System.Windows;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record ExplicitExifDateRecipe(long ImageId, string Path,
        DateTime SourceWriteUtc, ExifDateMetadata.Fields Values,
        ExifDateMetadata.Fields? Before=null,DateTime? SourceCreatedUtc=null,
        DateTime? TargetCreatedUtc=null,DateTime? TargetWriteUtc=null,bool ChangeExif=true);

    private static bool CanManuallyEditExifDates(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".png";

    // Also used by the unified Info sidebar. The existing recipe remains
    // registered so pending Alpha.215 and earlier tasks can be resumed.
    private const string InfoDateClipboardFormat = "PCasa.ExifDates.v1";
    private bool _infoDateAdmissionPending;
    private bool _closeAfterInfoDateAdmission;

    private SchedulerTaskPackage BuildExplicitExifDatePackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ExplicitExifDateRecipe>(payload)
            ?? throw new InvalidDataException("Invalid EXIF date recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key, UiLanguage.T("EXIF-Datumsfelder speichern"),
                0, 1, request.Path);
            RequireEarlierImageFileOperations(key,request.Path);
            ApplyExplicitExifDateStep(request,token);
            _scheduler.ReportProgress(key, UiLanguage.T("EXIF-Datumsfelder speichern"),
                1, 1, request.Path);
            return Task.CompletedTask;
        });
        return package;
    }

    private void ApplyExplicitExifDateStep(ExplicitExifDateRecipe request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = SourceFileLocks.Enter(request.Path, token);
        long folderId;
        using (var db = _database.OpenConnection())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT local_path,folder_id FROM images WHERE id=$id";
            command.Parameters.AddWithValue("$id", request.ImageId);
            using var row = command.ExecuteReader();
            if (!row.Read() || !string.Equals(row.GetString(0), request.Path,
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("EXIF date source no longer matches catalog.");
            folderId = row.GetInt64(1);
        }
        var root = _folderRepository.GetAll().FirstOrDefault(folder => folder.Id == folderId)
            ?? throw new IOException("Katalogordner der Bilddatei fehlt.");
        using var readerLease=MetadataWriteScope.RentReader();
        var reader=readerLease.Value;
        var observed=reader.Read(request.Path,token);
        var current=ExifDateMetadata.FieldsFromJson(observed.Json);
        using var mutation=OriginalFileMutationReceipts.Begin(request.Path);
        bool committed=false;
        bool nativeChange=request.ChangeExif&&current!=request.Values;
        bool batch=request.SourceCreatedUtc.HasValue;
        var beforeFile=new FileInfo(request.Path);
        if(batch)
        {
            if(request.ChangeExif&&request.Before is not null&&current!=request.Before&&current!=request.Values)
                throw new IOException("EXIF-Daten wurden seit der Vorschau geändert: "+request.Path);
            if(beforeFile.CreationTimeUtc!=request.SourceCreatedUtc&&
               beforeFile.CreationTimeUtc!=request.TargetCreatedUtc)
                throw new IOException("Dateidatum wurde seit der Vorschau geändert: "+request.Path);
            if(beforeFile.LastWriteTimeUtc!=request.SourceWriteUtc&&beforeFile.LastWriteTimeUtc!=request.TargetWriteUtc)
                throw new IOException("Dateidatum wurde seit der Vorschau geändert: "+request.Path);
        }
        OriginalFileMutationReceipts.MetadataHashProof? proof=null;
        if(nativeChange)
        {
            if(beforeFile.LastWriteTimeUtc!=request.SourceWriteUtc)
                throw new IOException("Die Datei wurde seit dem Öffnen der Bildinformationen geändert.");
            var result=ExifDateMetadata.SaveExplicitCore(request.Path,request.Values,token,true,batch);
            proof=result.Proof;
            observed=result.Exif??reader.Read(request.Path,CancellationToken.None);
        }
        else if(batch)
        {
            var hash=ContentHashService.HashFile(request.Path,token);
            proof=new OriginalFileMutationReceipts.MetadataHashProof(request.Path,hash,hash);
        }
        // Explicit filesystem dates are independent of all EXIF fields.
        // After a native write, finish publication without a cancellation gap.
        if(request.TargetCreatedUtc is DateTime created)
            File.SetCreationTimeUtc(request.Path,created);
        if(request.TargetWriteUtc is DateTime modified)
            File.SetLastWriteTimeUtc(request.Path,modified);
        var checkedFile=new FileInfo(request.Path);
        if(request.TargetCreatedUtc is DateTime expectedCreated&&checkedFile.CreationTimeUtc!=expectedCreated||
           request.TargetWriteUtc is DateTime expectedWrite&&checkedFile.LastWriteTimeUtc!=expectedWrite)
            throw new IOException("Dateidatum konnte nicht bestätigt werden: "+request.Path);
        if(proof is not null)
            committed=TryCommitExplicitDateMetadata(request,observed,proof);
        if(!committed)
        {
            // Crash replay or an unverified pre-edit baseline must still
            // reconcile the real original. Do not mark caches valid on
            // metadata values alone.
            var scan = _folderScanner.ScanFile(root, request.Path,
                cancellationToken: CancellationToken.None, publishCatalogChange: false,
                forceExifRefresh: true);
            if (scan.Failed > 0 || scan.ImageFilesSeen == 0)
                throw new IOException("Die neuen EXIF-Datumsfelder konnten nicht katalogisiert werden.");
        }
        var after=new FileInfo(request.Path);
        mutation.Confirm(after.Length,after.LastWriteTimeUtc.Ticks);
    }

    // Preserve the established explicit last-write-date semantics, while
    // atomically moving every still-valid catalog receipt to that revision.
    private bool TryCommitExplicitDateMetadata(ExplicitExifDateRecipe request,ImageExifData exif,
        OriginalFileMutationReceipts.MetadataHashProof proof)
    {
        var after=new FileInfo(request.Path);
        _=after.Length; // load source stamps before the catalog admission
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE images SET file_size=$size,modified_utc_ticks=$ticks,created_utc_ticks=$created
            WHERE id=$id AND local_path=$path COLLATE NOCASE AND modified_utc_ticks=$old
                AND content_sha256=$before AND import_error IS NULL;
            """;
        cmd.Parameters.AddWithValue("$size",after.Length);
        cmd.Parameters.AddWithValue("$ticks",after.LastWriteTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$created",after.CreationTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$id",request.ImageId);
        cmd.Parameters.AddWithValue("$path",request.Path);
        cmd.Parameters.AddWithValue("$old",request.SourceWriteUtc.Ticks);
        cmd.Parameters.AddWithValue("$before",proof.Before);
        if(cmd.ExecuteNonQuery()!=1||
            !ContentHashService.RecordVerifiedHash(db,tx,request.ImageId,after,proof))return false;
        cmd.CommandText="""
            UPDATE thumbnail_entries SET source_modified_utc_ticks=$ticks
            WHERE image_id=$id AND source_modified_utc_ticks=$old;
            UPDATE image_tags SET source_modified_utc_ticks=$ticks
            WHERE image_id=$id AND source_modified_utc_ticks=$old;
            """;
        cmd.ExecuteNonQuery();
        MetadataCatalogRevision.PublishExif(db,tx,request.ImageId,after,exif,exif.DateTimeOriginal);
        OriginalFileMutationReceipts.RecordConfirmed(db,tx,request.ImageId,after);
        var changedFolders=CatalogChanges.AffectedPhotoFolders(db,tx,[request.ImageId]);
        tx.Commit();
        admission.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
        return true;
    }

}
