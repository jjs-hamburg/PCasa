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

    private bool _infoDatesUpdating;
    private const string InfoDateClipboardFormat = "PCasa.ExifDates.v1";

    private bool CanEditInfoDates() =>
        _sidebarMode == "Info" && _infoDatesPath is { } path &&
        CanManuallyEditExifDates(path) && _infoDatesImageId is long id &&
        _selectedImageIds.Count == 1 && _selectedImageIds.Contains(id);

    private string DisplayInfoDate(string? value) =>
        ExifDateMetadata.DisplayDate(value, UiLanguage.Current.Code);

    private void UpdateInfoDateEditor(long? imageId, string? path,
        string? filename, DateTime? sourceWriteUtc, ExifDateMetadata.Fields? dates)
    {
        // Refreshes of the same selected image must not destroy a draft
        // or silently change its source revision before explicit saving.
        if (imageId is not null && imageId == _infoDatesImageId &&
            string.Equals(path, _infoDatesPath, StringComparison.OrdinalIgnoreCase) &&
            (_infoDatesEditing || _infoDatesSaving))
            return;

        _infoDatesImageId = imageId;
        _infoDatesPath = path;
        _infoDatesFilename = filename;
        _infoDatesSourceWriteUtc = sourceWriteUtc;
        _infoDatesOriginal = dates ?? new(null, null, null);
        InfoDatesPanel.Visibility = _sidebarMode == "Info" &&
            imageId is not null && path is not null
            ? Visibility.Visible : Visibility.Collapsed;
        ShowInfoDateValues(_infoDatesOriginal);
    }

    private void ShowInfoDateValues(ExifDateMetadata.Fields values)
    {
        _infoDatesUpdating = true;
        try
        {
            InfoDateOriginal.Text = DisplayInfoDate(values.DateTimeOriginal);
            InfoDateCreated.Text = DisplayInfoDate(values.CreateDate);
            InfoDateModified.Text = DisplayInfoDate(values.ModifyDate);
        }
        finally { _infoDatesUpdating = false; }
        RefreshInfoDateControls();
    }

    private void RefreshInfoDateControls()
    {
        if (_infoDatesUpdating || InfoDatesActions is null || InfoDatesSave is null ||
            InfoDatesCancel is null || InfoDatesCopy is null || InfoDatesPaste is null) return;
        var editable = CanEditInfoDates();
        _infoDatesEditing = editable &&
            (InfoDateOriginal.Text != DisplayInfoDate(_infoDatesOriginal.DateTimeOriginal) ||
             InfoDateCreated.Text != DisplayInfoDate(_infoDatesOriginal.CreateDate) ||
             InfoDateModified.Text != DisplayInfoDate(_infoDatesOriginal.ModifyDate));
        InfoDateOriginal.IsReadOnly = InfoDateCreated.IsReadOnly =
            InfoDateModified.IsReadOnly = !editable || _infoDatesSaving;
        InfoDatesActions.Visibility = _infoDatesEditing ? Visibility.Visible : Visibility.Collapsed;
        var videoFromName = _infoDatesPath is { } videoPath &&
            FilenameCaptureDateWriter.IsMp4(videoPath) && _infoDatesImageId is long videoId &&
            _selectedImageIds.Count == 1 && _selectedImageIds.Contains(videoId);
        InfoDateFromName.Visibility = editable || videoFromName
            ? Visibility.Visible : Visibility.Collapsed;
        InfoDateFromName.IsEnabled = !_infoDatesSaving;
        InfoDatesCopy.IsEnabled = _infoDatesImageId is not null && !_infoDatesSaving;
        InfoDatesPaste.IsEnabled = editable && !_infoDatesSaving;
        InfoDatesSave.IsEnabled = InfoDatesCancel.IsEnabled = !_infoDatesSaving;
    }

    private void InfoDates_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => RefreshInfoDateControls();

    private ExifDateMetadata.Fields ReadInfoDateValues() => new(
        ExifDateMetadata.ParseEditableDate(InfoDateOriginal.Text),
        ExifDateMetadata.ParseEditableDate(InfoDateCreated.Text),
        ExifDateMetadata.ParseEditableDate(InfoDateModified.Text));

    private void InfoDatesCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_sidebarMode != "Info" || _infoDatesImageId is null || _infoDatesSaving) return;
        try
        {
            var values = ReadInfoDateValues();
            var data = new System.Windows.DataObject();
            data.SetData(InfoDateClipboardFormat, JsonSerializer.Serialize(values));
            data.SetText(string.Join(Environment.NewLine, InfoDateOriginal.Text,
                InfoDateCreated.Text, InfoDateModified.Text));
            Clipboard.SetDataObject(data, true);
        }
        catch (FormatException ex)
        {
            MessageBox.Show(this, UiLanguage.T(ex.Message), UiLanguage.T("Bildinformationen"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        { PCasaDiagnostics.Write("ImageInfo.ExifDates.Copy", ex); }
    }

    private void InfoDatesPaste_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditInfoDates() || _infoDatesSaving) return;
        try
        {
            if (Clipboard.GetData(InfoDateClipboardFormat) is not string json) return;
            var values = JsonSerializer.Deserialize<ExifDateMetadata.Fields>(json);
            if (values is not null) ShowInfoDateValues(values);
        }
        catch (Exception ex) when (ex is JsonException or System.Runtime.InteropServices.ExternalException)
        { PCasaDiagnostics.Write("ImageInfo.ExifDates.Paste", ex); }
    }

    private void InfoDateFromFilename_Click(object sender, RoutedEventArgs e)
    {
        if (_infoDatesPath is { } videoPath &&
            FilenameCaptureDateWriter.IsMp4(videoPath) && _infoDatesImageId is long videoId &&
            _selectedImageIds.Count == 1 && _selectedImageIds.Contains(videoId))
        {
            _ = EditCaptureDatesFromNamesAsync([videoId]);
            return;
        }
        if (!CanEditInfoDates() || _infoDatesSaving || _infoDatesFilename is null) return;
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
        ShowInfoDateValues(_infoDatesOriginal);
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
            newValues = ReadInfoDateValues();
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
            ShowInfoDateValues(_infoDatesOriginal);
            return;
        }
        var key = "info:exif-dates:" + Guid.NewGuid().ToString("N");
        var request = new ExplicitExifDateRecipe(imageId, path, stamp, newValues);
        _infoDatesSaving = true;
        RefreshInfoDateControls();
        BeginVisibleManualOperation(key, UiLanguage.T("EXIF-Datumsfelder speichern"), 1);
        try
        {
            _infoDateAdmissionPending=true;
            Task task;
            try
            {
                task=await _scheduler.AdmitDurableRecipeAsync(key,"explicit-exif-dates-v1",
                    JsonSerializer.Serialize(request),SchedulerPriority.ManualAction);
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
            if (_infoDatesImageId == imageId)
            {
                _infoDatesEditing = false;
                UpdateInfoDateEditor(null, null, null, null, null);
            }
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
            RefreshInfoDateControls();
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
