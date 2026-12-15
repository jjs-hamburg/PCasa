using System.IO;
using System.Text.Json;
using System.Windows;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record ExplicitExifDateRecipe(long ImageId, string Path,
        DateTime SourceWriteUtc, ExifDateMetadata.Fields Values);

    private long? _infoDatesImageId;
    private string? _infoDatesPath;
    private string? _infoDatesFilename;
    private DateTime? _infoDatesSourceWriteUtc;
    private ExifDateMetadata.Fields _infoDatesOriginal = new(null, null, null);
    private bool _infoDatesEditing;
    private bool _infoDatesSaving;

    private static bool CanManuallyEditExifDates(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".png";

    private void UpdateInfoDateEditor(long? imageId, string? path,
        string? filename, DateTime? sourceWriteUtc, ExifDateMetadata.Fields? dates)
    {
        _infoDatesImageId = imageId;
        _infoDatesPath = path;
        _infoDatesFilename = filename;
        _infoDatesSourceWriteUtc = sourceWriteUtc;
        _infoDatesOriginal = dates ?? new(null, null, null);
        InfoDatesPanel.Visibility = _sidebarMode == "Info" &&
            imageId is not null && path is not null
            ? Visibility.Visible : Visibility.Collapsed;
        InfoDateOriginal.Text =
            ExifDateMetadata.DisplayDate(_infoDatesOriginal.DateTimeOriginal,UiLanguage.Current.Code);
        InfoDateCreated.Text =
            ExifDateMetadata.DisplayDate(_infoDatesOriginal.CreateDate,UiLanguage.Current.Code);
        InfoDateModified.Text =
            ExifDateMetadata.DisplayDate(_infoDatesOriginal.ModifyDate,UiLanguage.Current.Code);
        SetInfoDateEditing(false);
        InfoDatesEdit.Visibility = path is not null && CanManuallyEditExifDates(path) &&
            imageId is long id && _selectedImageIds.Count == 1 &&
            _selectedImageIds.Contains(id)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetInfoDateEditing(bool value)
    {
        _infoDatesEditing = value;
        InfoDateOriginal.IsReadOnly = !value;
        InfoDateCreated.IsReadOnly = !value;
        InfoDateModified.IsReadOnly = !value;
        InfoDatesActions.Visibility = value
            ? Visibility.Visible : Visibility.Collapsed;
        var videoFromName = !value && _infoDatesPath is { } videoPath &&
            FilenameCaptureDateWriter.IsMp4(videoPath) && _infoDatesImageId is long videoId &&
            _selectedImageIds.Count == 1 && _selectedImageIds.Contains(videoId);
        InfoDateFromName.Visibility = value || videoFromName
            ? Visibility.Visible : Visibility.Collapsed;
        InfoDatesEdit.Visibility = !value && _infoDatesPath is { } path &&
            _infoDatesImageId is long id && _selectedImageIds.Count == 1 &&
            _selectedImageIds.Contains(id) && CanManuallyEditExifDates(path)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InfoDatesEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_infoDatesSaving || _infoDatesImageId is null ||
            _infoDatesPath is not { } path || !CanManuallyEditExifDates(path) ||
            _selectedImageIds.Count != 1 ||
            !_selectedImageIds.Contains(_infoDatesImageId.Value))
            return;
        SetInfoDateEditing(true);
    }

    private void InfoDateFromFilename_Click(object sender, RoutedEventArgs e)
    {
        if (!_infoDatesEditing && _infoDatesPath is { } videoPath &&
            FilenameCaptureDateWriter.IsMp4(videoPath) && _infoDatesImageId is long videoId &&
            _selectedImageIds.Count == 1 && _selectedImageIds.Contains(videoId))
        {
            _ = EditCaptureDatesFromNamesAsync([videoId]);
            return;
        }
        if (!_infoDatesEditing || _infoDatesFilename is null) return;
        var found = PhotoDateFromFilename.Recognize(_infoDatesFilename);
        if (found is null)
        {
            MessageBox.Show(this,
                UiLanguage.T("Im Dateinamen wurde kein gültiges Aufnahmedatum gefunden."),
                UiLanguage.T("Bildinformationen"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }
        if (found.Time is null)
        {
            // WhatsApp encodes only the date. Never invent a clock time.
            InfoDateOriginal.Text = found.Date.ToString(UiLanguage.Current.Code=="en"?"dd MMM yyyy":"dd.MM.yyyy",
                System.Globalization.CultureInfo.GetCultureInfo(UiLanguage.Current.Code=="en"?"en-GB":"de-DE")) + " ";
            InfoDateOriginal.Focus();
            InfoDateOriginal.CaretIndex = InfoDateOriginal.Text.Length;
            MessageBox.Show(this,
                UiLanguage.T("Der Dateiname enthält nur ein Datum. Bitte die Uhrzeit ergänzen."),
                UiLanguage.T("Bildinformationen"), MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }
        InfoDateOriginal.Text = ExifDateMetadata.DisplayDate(found.AsExifDateTime,UiLanguage.Current.Code);
    }

    private void InfoDatesCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_infoDatesSaving) return;
        InfoDateOriginal.Text = ExifDateMetadata.DisplayDate(
            _infoDatesOriginal.DateTimeOriginal,UiLanguage.Current.Code);
        InfoDateCreated.Text = ExifDateMetadata.DisplayDate(
            _infoDatesOriginal.CreateDate,UiLanguage.Current.Code);
        InfoDateModified.Text = ExifDateMetadata.DisplayDate(
            _infoDatesOriginal.ModifyDate,UiLanguage.Current.Code);
        SetInfoDateEditing(false);
    }

    private bool _infoDateAdmissionPending;
    private bool _closeAfterInfoDateAdmission;

    private async void InfoDatesSave_Click(object sender, RoutedEventArgs e)
    {
        if (_infoDatesSaving || !_infoDatesEditing ||
            _infoDatesImageId is not long imageId ||
            _infoDatesPath is not { } path || _infoDatesSourceWriteUtc is not { } stamp ||
            _sidebarMode != "Info" || _selectedImageIds.Count != 1 ||
            !_selectedImageIds.Contains(imageId))
            return;

        ExifDateMetadata.Fields newValues;
        try
        {
            newValues = new ExifDateMetadata.Fields(
                ExifDateMetadata.ParseEditableDate(InfoDateOriginal.Text),
                ExifDateMetadata.ParseEditableDate(InfoDateCreated.Text),
                ExifDateMetadata.ParseEditableDate(InfoDateModified.Text));
        }
        catch (FormatException ex)
        {
            MessageBox.Show(this, UiLanguage.T(ex.Message),
                UiLanguage.T("Bildinformationen"), MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (newValues == _infoDatesOriginal)
        {
            SetInfoDateEditing(false);
            return;
        }
        var key = "info:exif-dates:" + Guid.NewGuid().ToString("N");
        var request = new ExplicitExifDateRecipe(imageId, path, stamp, newValues);
        _infoDatesSaving = true;
        InfoDatesSave.IsEnabled = false;
        InfoDatesCancel.IsEnabled = false;
        BeginVisibleManualOperation(key, UiLanguage.T("EXIF-Datumsfelder speichern"), 1);
        try
        {
            _infoDateAdmissionPending=true;
            Task task;
            try
            {
                task=await _scheduler.AdmitDurableRecipeAsync(key,"explicit-exif-dates-v1",
                    JsonSerializer.Serialize(request),SchedulerPriority.ManualAction);
                SetInfoDateEditing(false);
            }
            finally
            {
                _infoDateAdmissionPending=false;
                if(_closeAfterInfoDateAdmission)
                {
                    _closeAfterInfoDateAdmission=false;
                    Dispatcher.BeginInvoke(new Action(Close));
                }
            }
            await task;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            _viewerOriginalCache.Remove(imageId);
            SetInfoDateEditing(false);
            await UpdateSidebarContentAsync();
            await RefreshBrowseGalleryAsync(forceIndexReload: true,
                warmViewport: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("ImageInfo.ExifDates.Save", ex);
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            MessageBox.Show(this, UiLanguage.T("Aufnahmedatum konnte nicht gespeichert werden.") +
                Environment.NewLine + UiLanguage.T(ex.Message),
                UiLanguage.T("Bildinformationen"), MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            EndVisibleManualOperation(key);
            _infoDatesSaving = false;
            InfoDatesSave.IsEnabled = true;
            InfoDatesCancel.IsEnabled = true;
        }
    }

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
            var current = ExifDateMetadata.ReadFields(request.Path, token);
            using var mutation=OriginalFileMutationReceipts.Begin(request.Path);
            bool committed=false;
            if (current != request.Values)
            {
                if (File.GetLastWriteTimeUtc(request.Path) != request.SourceWriteUtc)
                    throw new IOException("Die Datei wurde seit dem Öffnen der Bildinformationen geändert.");
                var result=ExifDateMetadata.SaveExplicitCore(request.Path,request.Values,token,true);
                if(result.Proof is not null)
                {
                    using var readerLease=MetadataWriteScope.RentReader();
                    var exif=result.Exif??readerLease.Value.Read(request.Path,CancellationToken.None);
                    committed=TryCommitExplicitDateMetadata(request,exif,result.Proof);
                }
            }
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
            _scheduler.ReportProgress(key, UiLanguage.T("EXIF-Datumsfelder speichern"),
                1, 1, request.Path);
            return Task.CompletedTask;
        });
        return package;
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
            !OriginalFileMutationReceipts.RecordVerifiedHash(db,tx,request.ImageId,after,proof))return false;
        cmd.CommandText="""
            UPDATE thumbnail_entries SET source_modified_utc_ticks=$ticks
            WHERE image_id=$id AND source_modified_utc_ticks=$old;
            UPDATE image_tags SET source_modified_utc_ticks=$ticks
            WHERE image_id=$id AND source_modified_utc_ticks=$old;
            INSERT INTO image_exif(image_id,source_modified_utc_ticks,source_file_size,
                exif_json,camera_make,camera_model,date_time_original,gps_latitude,gps_longitude,gps_altitude)
            VALUES($id,$ticks,$size,$json,$make,$model,$date,$lat,$lon,$alt)
            ON CONFLICT(image_id) DO UPDATE SET source_modified_utc_ticks=excluded.source_modified_utc_ticks,
                source_file_size=excluded.source_file_size,exif_json=excluded.exif_json,
                camera_make=excluded.camera_make,camera_model=excluded.camera_model,
                date_time_original=excluded.date_time_original,gps_latitude=excluded.gps_latitude,
                gps_longitude=excluded.gps_longitude,gps_altitude=excluded.gps_altitude;
            """;
        cmd.Parameters.AddWithValue("$json",exif.Json);
        cmd.Parameters.AddWithValue("$make",(object?)exif.CameraMake??DBNull.Value);
        cmd.Parameters.AddWithValue("$model",(object?)exif.CameraModel??DBNull.Value);
        cmd.Parameters.AddWithValue("$date",(object?)exif.DateTimeOriginal??DBNull.Value);
        cmd.Parameters.AddWithValue("$lat",(object?)exif.GpsLatitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$lon",(object?)exif.GpsLongitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$alt",(object?)exif.GpsAltitude??DBNull.Value);
        cmd.ExecuteNonQuery();
        OriginalFileMutationReceipts.RecordConfirmed(db,tx,request.ImageId,after);
        var changedFolders=CatalogChanges.AffectedPhotoFolders(db,tx,[request.ImageId]);
        tx.Commit();
        CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
        return true;
    }

}
