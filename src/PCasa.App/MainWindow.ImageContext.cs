using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private void BrowseSurface_ImageContextRequested(
        object? sender, BrowseImageClickedEventArgs e)
    {
        if (_viewerOpen) return;
        if(e.SectionId is long section)ActivateGallerySection(section);
        if (!(_manualFaceReviewImages is not null?_manualPhotoSelection:_selectedImageIds).Contains(e.ImageId))
            BrowseSurface_ImageClicked(sender, new BrowseImageClickedEventArgs(e.ImageId, ModifierKeys.None,sectionId:e.SectionId));

        var id = e.ImageId;
        var menu = new ContextMenu { PlacementTarget = BrowseSurface, Placement = PlacementMode.MousePoint };
        if(FaceFileOperationsBlocked)
        {
            var images=SelectThumbnailIds(id,_manualFaceReviewImages is not null?_manualPhotoSelection:_selectedImageIds,_displayedBrowseIndex);
            var people=_peopleRegister?.ReviewSelection.ToArray()??Array.Empty<long>();
            if(FaceReviewActive&&images.Length>0&&people.Length>0)
                AddContextAction(menu,"Aus Personengruppe entfernen",()=>_=RemoveReviewPhotosAsync(images,people));
            if(FaceRecognitionEnabled&&images.Length>0)AddRemoveRecognitionAction(menu,images);
            AddContextAction(menu,"Foto öffnen",()=>BrowseSurface_ImageOpened(BrowseSurface,new BrowseImageClickedEventArgs(id,ModifierKeys.None)));
            menu.IsOpen=true;return;
        }
        AddContextAction(menu, "Im Explorer anzeigen", () => ShowFileInExplorer(id));
        AddContextAction(menu, "Dateipfad kopieren",
            () => _ = CopyImagePathToClipboardAsync(id));
        AddContextAction(menu, "Eigenschaften", () => ShowFileProperties(id));
        if(CurrentPersonViewId is long personId)
        {
            var portrait=new MenuItem{Header=UiLanguage.T("Als Titelbild festlegen"),Visibility=Visibility.Collapsed};
            portrait.Click+=(_,_)=>_=SetPersonTitleImageAsync(personId,id);
            menu.Items.Add(portrait);
            _=ShowPersonTitleActionAsync(menu,portrait,personId,id);
        }
        if (_displayedBrowseIndex.Any(image => image.ImageId == id && image.HasImportError))
        {
            AddContextAction(menu, "Einlesefehler anzeigen",
                () => _ = ShowImportErrorAsync(id));
            AddContextAction(menu, "Mit Standardprogramm öffnen",
                () => _ = OpenImportErrorOriginalAsync(id));
        }
        // Available for EVERY photograph and video, regardless of whether
        // the cached thumbnail is already present. The selection is captured
        // once on right-click; no new gallery scan or additional selection.
        var thumbnailIds = SelectThumbnailIds(id, _selectedImageIds,
            _displayedBrowseIndex);
        var selectedSet = thumbnailIds.ToHashSet();
        AddVirtualAssignmentMenu(menu,thumbnailIds);
        if(thumbnailIds.Length>0)
            AddPhotoShareMenu(menu,thumbnailIds);
        if (FaceRecognitionEnabled&&thumbnailIds.Length>0)
        {
            // A photo may belong to a person via its metadata tag but
            // contain a detected face assigned to somebody else. Explicit
            // photo correction must not be restricted by the gallery filter.
            var sectionStart=new Separator{Visibility=Visibility.Collapsed};
            menu.Items.Add(sectionStart);
            int start=menu.Items.Count;
            var reanalyze=new MenuItem{Header=UiLanguage.T("Gesichter erkennen"),Visibility=Visibility.Collapsed};
            reanalyze.Click+=(_,_)=>_=RecognizeSelectedFacesAsync(thumbnailIds);
            menu.Items.Add(reanalyze);
            _=ShowReanalyzeFaceActionAsync(menu,reanalyze,thumbnailIds);
            var assign=new MenuItem{Header=UiLanguage.T("Gesichter zuordnen"),Visibility=Visibility.Collapsed};
            var capturedPeople=_peopleWorkspace?_personFilterIds.ToArray():Array.Empty<long>();
            bool review=FaceReviewActive;
            if(_peopleWorkspace)
            {
                assign.Click+=(_,_)=>_=AssignGalleryPhotoFacesAsync(thumbnailIds,capturedPeople,review);
                _=ShowAssignFaceActionAsync(menu,assign,thumbnailIds,capturedPeople,review);
            }
            else
            {
                assign.Click+=(_,_)=>_=ResumeManualFaceReviewAsync(thumbnailIds.ToHashSet());
                _=ShowResumeFaceActionAsync(menu,assign,thumbnailIds);
            }
            menu.Items.Add(assign);
            var correction=new MenuItem{Header=UiLanguage.T("Gesichter korrigieren"),Visibility=Visibility.Collapsed};
            correction.Click+=(_,_)=>_=CorrectGalleryFacesAsync(thumbnailIds,Array.Empty<long>());
            menu.Items.Add(correction);
            _=ShowAssignFaceActionAsync(menu,correction,thumbnailIds,Array.Empty<long>(),false,allPhotoFaces:true);
            AddRemoveRecognitionAction(menu,thumbnailIds);
            var ignored=new MenuItem{Header=UiLanguage.T("Ignorierte Gesichter wiederherstellen"),
                Visibility=Visibility.Collapsed};
            ignored.Click+=(_,_)=>_ = CorrectGalleryFacesAsync(thumbnailIds,Array.Empty<long>(),ignoredOnly:true);
            menu.Items.Add(ignored);
            _=ShowIgnoredFaceActionAsync(menu,ignored,thumbnailIds);
            var sectionItems=menu.Items.Cast<object>().Skip(start).OfType<MenuItem>().ToArray();
            var sectionEnd=new Separator{Visibility=Visibility.Collapsed};
            menu.Items.Add(sectionEnd);
            void UpdateSection()
            {
                var visibility=sectionItems.Any(item=>item.Visibility==Visibility.Visible)?Visibility.Visible:Visibility.Collapsed;
                sectionStart.Visibility=sectionEnd.Visibility=visibility;
            }
            foreach(var item in sectionItems)item.IsVisibleChanged+=(_,_)=>UpdateSection();
            menu.Opened+=(_,_)=>UpdateSection();
            UpdateSection();
        }
        if (_displayedBrowseIndex.Any(image => selectedSet.Contains(image.ImageId) &&
                FilenameCaptureDateWriter.Supports(image.FileName)))
            AddContextAction(menu, "Aufnahmedatum aus Dateinamen übernehmen",
                () => _ = EditCaptureDatesFromNamesAsync(thumbnailIds));
        var errorIds = _displayedBrowseIndex.Where(image =>
            image.HasImportError && selectedSet.Contains(image.ImageId))
            .Select(image => image.ImageId).ToArray();
        if (errorIds.Length > 0)
            AddContextAction(menu, "Erneut einlesen",
                () => _ = RetryImportErrorsAsync(errorIds));
        if (thumbnailIds.Length > 0)
        {
            var captured = thumbnailIds;
            AddContextAction(menu, captured.Length > 1
                ? "Vorschaubilder aktualisieren"
                : "Vorschaubild aktualisieren",
                () => _ = RefreshThumbnailsIncludingErrorsAsync(captured,errorIds));
        }
        // Panorama is a multi-selection action only. The menu item does not
        // exist when no panorama-capable program was configured.
        if (thumbnailIds.Length >= 2 && _externalEditors.ForPanorama().Count > 0)
        {
            var selected = thumbnailIds.ToHashSet();
            var ordered = _displayedBrowseIndex
                .Where(item => selected.Contains(item.ImageId))
                .Select(item => item.ImageId).ToArray();
            if (ordered.Length >= 2)
                AddContextAction(menu, "Panorama erstellen",
                    () => _ = StartPanoramaSelectionAsync(ordered));
        }
        // Multiple selected photos go through one batch session. Do not
        // silently edit only the clicked image when several are selected.
        var orderedSelection = _displayedBrowseIndex
            .Where(item => selectedSet.Contains(item.ImageId))
            .Select(item => item.ImageId).Distinct().ToArray();
        var editMenu=new MenuItem{Header=UiLanguage.T("Bearbeiten mit …")};
        if(orderedSelection.Length>=2)
        {
            var sourceNames=orderedSelection.Select(CachedExternalEditorSource).ToArray();
            if(sourceNames.All(path=>path is not null))
                foreach(var program in _externalEditors.ForMultiple(sourceNames.Select(path=>path!).ToArray()))
                {
                    var chosen=program;
                    var item=new MenuItem{Header=chosen.Name};
                    item.Click+=(_,_)=>_=StartMultipleEditorAsync(orderedSelection,chosen);
                    editMenu.Items.Add(item);
                }
        }
        else if(CachedExternalEditorSource(id) is string editorSource)
            PopulateExternalEditorMenu(editMenu,id,editorSource);
        if(AiEnabled()&&orderedSelection.Length>0&&
            _displayedBrowseIndex.Where(item=>selectedSet.Contains(item.ImageId)).All(item=>!VideoFormats.IsVideo(item.FileName)))
        {
            if(editMenu.Items.Count>0)editMenu.Items.Add(new Separator());
            var ai=new MenuItem{Header="KI",IsEnabled=!WorkspaceExternalActive(this)&&!ExternalOwnedByOtherWorkspace};
            ai.Click+=(_,_)=>_=StartGalleryAiAsync(orderedSelection);
            editMenu.Items.Add(ai);
        }
        if(editMenu.Items.Count>0)menu.Items.Add(editMenu);
        AddDerivationContextMenu(menu,id); // The clicked image owns relationship navigation, even in a multiselection.
        var restore = new MenuItem { Header = UiLanguage.T("Bild wiederherstellen"),
            IsEnabled = false };
        restore.Click += (_, _) => UndoRestoreImage(id);
        menu.Items.Add(restore);
        _ = UpdateRestoreContextAsync(restore, id);
        menu.Items.Add(new Separator());
        if (thumbnailIds.Length == 1)
        {
            var rename = new MenuItem {
                Header = UiLanguage.T("Umbenennen"), InputGestureText="F2", IsEnabled = false };
            rename.Click += (_, _) => _ = Dispatcher.BeginInvoke(
                new Action(()=>_=RenameImageAsync(id)),System.Windows.Threading.DispatcherPriority.Input);
            menu.Items.Add(rename);
            _ = EnableImageRenameIfAvailableAsync(menu, rename, id);
        }
        AddContextAction(menu, "Duplizieren", () => DuplicateImage(id));
        var deleteScope=ResolveVirtualDeleteScope(e.SectionId);
        if(deleteScope is not null||!IsDuplicateAttribute(CurrentAttributeFilter))
        {
            var delete=new MenuItem
            {
                Header=UiLanguage.T(deleteScope is null?"Löschen":"Löschen (aus virtuellem Ordner)"),
                IsEnabled=thumbnailIds.Length>0
            };
            delete.Click+=(_,_)=>_=DeleteSelectionAsync("GalleryContextMenu",thumbnailIds,null,deleteScope);
            menu.Items.Add(delete);
        }
        menu.IsOpen = true;
    }

    private async Task ShowResumeFaceActionAsync(ContextMenu parent,MenuItem item,long[] images)
    {
        try
        {
            var filter=!_appearance.GalleryAttributeFilterInverted&&CurrentAttributeFilter is "FacesUnknown" or "FacesPending" or "FacesIgnored"
                ?CurrentAttributeFilter:null;
            var exists=await _galleryCatalogReader.ReadAsync(token=>new FacePersonOperations(_database)
                .SelectedFaces(images,Array.Empty<long>(),limit:1,token:token,reviewOnly:true,galleryFaceFilter:filter).Count>0);
            if(exists&&!_shutdownStarted&&parent.Items.Contains(item))item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ResumeContext",ex);}
    }

    private async Task ShowIgnoredFaceActionAsync(ContextMenu parent,MenuItem item,long[] images)
    {
        try
        {
            var available=await _galleryCatalogReader.ReadAsync(token=>
                new FacePersonOperations(_database).SelectedFaces(images,Array.Empty<long>(),
                    limit:1,token:token,ignoredOnly:true).Count>0);
            if(!Dispatcher.HasShutdownStarted&&!_shutdownStarted&&parent.Items.Contains(item)&&available)
                item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.IgnoredContext",ex);}
    }

    private async Task EnableImageRenameIfAvailableAsync(
        ContextMenu parent, MenuItem item, long id)
    {
        var available = await ImageRenameAvailableAsync(id);
        if (!Dispatcher.HasShutdownStarted &&
            parent.Items.Contains(item) && !_viewerOpen)
            item.IsEnabled = available;
    }

    internal static long[] SelectThumbnailIds(long clickedId,
        IReadOnlyCollection<long> selectedIds,
        IReadOnlyList<BrowseThumbnailIndexEntry> index)
    {
        var galleryIds = index.Select(image => image.ImageId).ToHashSet();
        // Right-click preserves a multi-selection only if the clicked image
        // belongs to it. Otherwise the single clicked image is authoritative.
        IEnumerable<long> candidates = selectedIds.Contains(clickedId)
            ? selectedIds : new[] { clickedId };
        return candidates.Where(galleryIds.Contains).Distinct().ToArray();
    }

    private async Task RefreshThumbnailsIncludingErrorsAsync(long[] imageIds,long[] errors)
    {
        // A broken import needs a catalog repair, not just another pack
        // written over an entry that still claims the source is invalid.
        if(errors.Length>0)await RetryImportErrorsAsync(errors);
        var invalid=errors.ToHashSet();
        var valid=imageIds.Where(id=>!invalid.Contains(id)).ToArray();
        if(valid.Length>0)await RefreshThumbnailsAsync(valid);
    }

    private async Task ApplyThumbnailReplacementsAsync(int tier,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> refreshed,
        IReadOnlyDictionary<long,System.Windows.Media.Imaging.BitmapSource> decoded,bool refreshFilters=true)
    {
        if(refreshed.Count==0||_activeBrowseTier!=tier||_browsePageCache is null||
            Dispatcher.HasShutdownStarted)return;
        // A different image orientation can alter row height. Keep
        // the user's exact gallery anchor; ordinary refreshes do
        // not reflow or reindex the entire gallery.
        var changesGeometry = ThumbnailRefreshProjection.ChangesLayout(
            _displayedBrowseIndex, refreshed);
        if (changesGeometry) QueueGalleryAnchorRestore();

        _browseIndex = ThumbnailRefreshProjection.Replace(
            _browseIndex, refreshed);
        _displayedBrowseIndex = ThumbnailRefreshProjection.Replace(
            _displayedBrowseIndex, refreshed);
        foreach (var entry in refreshed.Values)
            _dragPublishedImages[entry.ImageId] = entry;
        _browsePageCache.ReplaceThumbnailEntries(refreshed, decoded);
        BrowseSurface.ReplaceThumbnailEntries(refreshed);
        if (refreshFilters&&(AttributeFilterActive || _gpsAreaFilterIds is not null ||
            CurrentGallerySearch.Length!=0))
            await ApplyBackgroundTagFilterAsync();
        if (changesGeometry)
        {
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                Math.Max(1, BrowseScrollViewer.ViewportHeight));
            RestorePendingGalleryAnchor();
        }
    }

    private async Task RefreshThumbnailsAsync(long[] imageIds)
    {
        if (imageIds.Length == 0 || _activeBrowseTier is not int tier) return;
        const string label = "Vorschaubilder aktualisieren";
        string? key = null;
        try
        {
            // A single immutable snapshot, one scheduler P0 package, and one
            // targeted publication. Nothing touches the other gallery images.
            var selected = (await SelectedGalleryImagePathsAsync(imageIds))
                .DistinctBy(item => item.Id).ToArray();
            if (selected.Length == 0 || Dispatcher.HasShutdownStarted) return;
            key = "thumbnail:refresh:" + Guid.NewGuid().ToString("N");
            BeginVisibleManualOperation(key, UiLanguage.T(label), selected.Length);
            var refreshed = new Dictionary<long, BrowseThumbnailIndexEntry>();
            var decoded = new Dictionary<long, System.Windows.Media.Imaging.BitmapSource>();
            var failures = new List<(string Name, string Error)>();
            await _scheduler.EnqueueAsync(key, SchedulerPriority.ManualAction,
                token =>
                {
                    var repository = new BrowseCacheRepository(_database);
                    var builder = _browseCacheBuilder ?? new BrowseCacheBuilder(
                        repository, new BrowseThumbnailProfileRepository(_database));
                    using var reader = new PackedThumbnailReader();
                    for (var index = 0; index < selected.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = selected[index];
                        try
                        {
                            if (VideoFormats.IsVideo(item.Path))
                                VideoThumbnailSource.Resolve(item.Path, token,
                                    forceRefresh: true);
                            // Unlike "build missing", a refresh re-encodes
                            // every configured tier from the ORIGINAL. Keep
                            // the last good DB row if the source is offline.
                            builder.RebuildSingleImage(item.Id, token);
                            var entry = repository.GetIndexEntry(tier, item.Id)
                                ?? throw new InvalidDataException(
                                    "Kein neues Vorschaubild im Cache.");
                            var bitmap = reader.Load(entry, token)
                                ?? throw new InvalidDataException(
                                    "Neu erzeugtes Vorschaubild nicht lesbar.");
                            refreshed[item.Id] = entry;
                            decoded[item.Id] = bitmap;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            failures.Add((Path.GetFileName(item.Path), ex.Message));
                            PCasaDiagnostics.Write("Gallery.ThumbnailRefresh", ex);
                        }
                        _scheduler.ReportProgress(key, UiLanguage.T(label),
                            index + 1, selected.Length);
                    }
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);

            if (Dispatcher.HasShutdownStarted) return;
            await ApplyThumbnailReplacementsAsync(tier,refreshed,decoded);
            StatusText.Text = UiLanguage.Format(
                "{0:N0} Vorschaubilder aktualisiert, {1:N0} Fehler.",
                refreshed.Count, failures.Count);
            if (failures.Count > 0)
                PcasaDialog.Show(this,
                    string.Join("\n", failures.Take(12).Select(item =>
                        item.Name + ": " + item.Error)),
                    UiLanguage.T(label), MessageBoxButton.OK,
                    MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowFileActionError(ex); }
        finally
        {
            if (key is not null && !Dispatcher.HasShutdownStarted)
                EndVisibleManualOperation(key);
        }
    }

    private sealed record ImportErrorRetryRecipe(long[] ImageIds);

    // A targeted catalogue update is a manual import job, not a thumbnail
    // repair or a scan of the surrounding folder. The immutable selection
    // and completed steps survive restart.
    private SchedulerTaskPackage BuildImportErrorRetryPackage(string key, string payload)
    {
        var recipe = System.Text.Json.JsonSerializer.Deserialize<ImportErrorRetryRecipe>(payload)
            ?? throw new InvalidDataException("Invalid import retry recipe.");
        var package = new SchedulerTaskPackage(key);
        foreach (var id in recipe.ImageIds.Distinct())
        {
            var imageId = id;
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                string? path;
                using (var db = _database.OpenConnection())
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT local_path FROM images
                        WHERE id=$id AND import_error IS NOT NULL;
                        """;
                    cmd.Parameters.AddWithValue("$id", imageId);
                    path = cmd.ExecuteScalar() as string;
                }
                // It may already have been repaired by a watcher or removed.
                if (path is null) return Task.CompletedTask;
                var folder = ResolveMonitoredFolder(path);
                if (folder is null) return Task.CompletedTask;
                if (!_scheduler.SourceAvailability.CanAccess(path, token))
                    throw new IOException("Source temporarily unavailable: " + path);
                if (!File.Exists(path))
                    throw new IOException("File temporarily unavailable: " + path);
                _folderScanner.ScanFile(folder, path, cancellationToken: token,
                    forceExifRefresh: true);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task RetryImportErrorsAsync(long[] imageIds)
    {
        if (imageIds.Length == 0 || _shutdownStarted) return;
        var key = "catalog:retry-import:" + Guid.NewGuid().ToString("N");
        try
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(
                new ImportErrorRetryRecipe(imageIds));
            var completion = await _scheduler.AdmitDurableRecipeAsync(key,
                "import-error-retry-v1", payload, SchedulerPriority.ManualAction,
                SchedulerWorkKind.CatalogScan);
            _taskManagerWindow?.RequestRefresh();
            await completion;
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
                await RefreshCommittedGalleryImagesAsync(imageIds);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
                ShowFileActionError(ex);
        }
    }

    private async Task ShowImportErrorAsync(long id)
    {
        try
        {
            var detail = await _galleryCatalogReader.ReadAsync(token =>
            {
                token.ThrowIfCancellationRequested();
                using var db = _database.OpenConnection();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT local_path, import_error, import_attempt_utc FROM images
                    WHERE id=$id AND import_error IS NOT NULL;
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                using var row = cmd.ExecuteReader();
                if (!row.Read()) return (Path: "", Error: "", Attempt: "");
                return (Path: row.GetString(0), Error: row.GetString(1),
                    Attempt: row.IsDBNull(2) ? "" : row.GetString(2));
            });
            if (Dispatcher.HasShutdownStarted || detail.Error.Length == 0) return;
            var attempt = DateTimeOffset.TryParse(detail.Attempt, out var time)
                ? time.ToLocalTime().ToString("g") : detail.Attempt;
            PcasaDialog.Show(this, detail.Path + Environment.NewLine +
                UiLanguage.Format("Letzter Einleseversuch: {0}", attempt) +
                Environment.NewLine + Environment.NewLine + detail.Error,
                UiLanguage.T("Einlesefehler"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    private async Task OpenImportErrorOriginalAsync(long id)
    {
        try
        {
            var paths = await SelectedGalleryPathsAsync([id]);
            if (paths.Length == 0 || Dispatcher.HasShutdownStarted) return;
            Process.Start(new ProcessStartInfo { FileName = paths[0], UseShellExecute = true });
        }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    private async Task UpdateRestoreContextAsync(MenuItem menu, long imageId)
    {
        try
        {
            var available = await Task.Run(() => HasRestorableVersion(imageId));
            if (!Dispatcher.HasShutdownStarted) menu.IsEnabled = available;
        }
        catch (Exception ex) { PCasaDiagnostics.Write("Undo.ContextAvailability", ex); }
    }

    private static void AddContextAction(ContextMenu menu, string title, Action action)
    {
        var item = new MenuItem { Header = UiLanguage.T(title) };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void PhotoShareOptions_Click(object sender,RoutedEventArgs e)
    {
        new PhotoShareWindow(PhotoShareSettings.Load()){Owner=this}.ShowDialog();
    }

    private WindowsPhotoShareTarget? _windowsPhotoShareTarget;
    private bool _photoSharePreparing;

    private void AddPhotoShareMenu(ContextMenu menu,long[] ids)
    {
        var settings=PhotoShareSettings.Load();
        if(!settings.Enabled)return;
        var share=new MenuItem{Header=UiLanguage.T("Teilen")};
        share.IsEnabled=!_photoSharePreparing;
        // Only independently verified, supported file-attachment routes
        // may appear as direct targets. Windows' reported display name is
        // not an executable identity or an activation contract.
        if(OutlookClassicPhotoShareTarget.IsRegistered())
        {
            var outlook=new MenuItem{Header=UiLanguage.T("Outlook (klassisch)")};
            outlook.Click+=(_,_)=>_=ShareGalleryPhotosAsync(ids,
                PhotoShareSettings.Load().ExportOptions(),new OutlookClassicPhotoShareTarget());
            share.Items.Add(outlook);
            share.Items.Add(new Separator());
        }
        var other=new MenuItem{Header=UiLanguage.T("Weitere Apps …")};
        other.Click+=(_,_)=>_=ShareGalleryPhotosAsync(ids,
            PhotoShareSettings.Load().ExportOptions(),_windowsPhotoShareTarget??=new WindowsPhotoShareTarget(this));
        share.Items.Add(other);
        menu.Items.Add(share);
        if(settings.Clipboard)
        {
            var clipboard=new MenuItem{Header=UiLanguage.T("In Zwischenablage kopieren"),IsEnabled=!_photoSharePreparing};
            clipboard.Click+=(_,_)=>_=ShareGalleryPhotosAsync(ids,PhotoShareSettings.Load().ExportOptions(),
                new WindowsClipboardPhotoShareTarget());
            menu.Items.Add(clipboard);
        }
    }

    private async Task ShareGalleryPhotosAsync(long[] ids,PhotoShareOptions options,IPhotoShareTarget target)
    {
        if(_photoSharePreparing||_shutdownStarted||!PhotoShareSettings.Load().Enabled)return;
        _photoSharePreparing=true;
        try
        {
            var paths=await SelectedGalleryPathsAsync(ids);
            if(paths.Length!=ids.Length||Dispatcher.HasShutdownStarted||_shutdownStarted)return;
            var prepared=await Task.Run(()=>PhotoSharePreparation.Prepare(paths,options,_cardDavLifetime.Token));
            if(Dispatcher.HasShutdownStarted||_shutdownStarted)return;
            target.Share(prepared.Directory,prepared.Files);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
        finally{_photoSharePreparing=false;}
    }

    private async void ShowFileInExplorer(long id)
    {
        try
        {
            var path = await SelectedGalleryPathsAsync([id]);
            if (path.Length == 0 || Dispatcher.HasShutdownStarted) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path[0] + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    // Unlike launching the image with verb "properties", this Windows shell
    // API opens file properties even when no app is associated with .jpg/.raw.
    private const uint ShopFilePath = 0x00000002;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(
        IntPtr owner, uint objectType, string filePath, string? propertyPage);

    private async void ShowFileProperties(long id)
    {
        try
        {
            var paths = await SelectedGalleryPathsAsync([id]);
            if (paths.Length == 0 || Dispatcher.HasShutdownStarted) return;
            var path = paths[0];
            var exists = await _scheduler.RunAsync(
                $"image:properties-probe:{id}:{Guid.NewGuid():N}",
                SchedulerPriority.Interactive,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    return File.Exists(path);
                }, workKind: SchedulerWorkKind.SourceProbe);
            if (!exists)
                throw new FileNotFoundException("Die Datei ist nicht mehr erreichbar.", path);
            if (!SHObjectProperties(new WindowInteropHelper(this).Handle,
                    ShopFilePath, path, null))
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Der Windows-Eigenschaftendialog konnte nicht geöffnet werden.");
        }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    private async Task CopyImagePathToClipboardAsync(long id)
    {
        try
        {
            var paths = await SelectedGalleryPathsAsync([id]);
            if (paths.Length > 0 && !Dispatcher.HasShutdownStarted)
                Clipboard.SetText(paths[0]);
        }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    private async void DuplicateImage(long id)
    {
        if(RejectFaceFileOperation("Duplicate",id.ToString()))return;
        // Use the ONE gallery transfer implementation for duplicates as well.
        // It already owns name collision handling, file locks, catalog import,
        // progress presentation and gallery refresh.
        try
        {
            var paths = await SelectedGalleryPathsAsync([id]);
            if (paths.Length == 0 || Dispatcher.HasShutdownStarted) return;
            var source = paths[0];
            var directory = Path.GetDirectoryName(source)
                ?? throw new IOException("Der Quellordner ist nicht bekannt.");
            await TransferGalleryFilesFromAsync([source], directory, false,"DuplicateImageMenu");
        }
        catch (Exception ex) { ShowFileActionError(ex); }
    }

    private void ShowFileActionError(Exception ex)
    {
        PCasaDiagnostics.Write("Context.FileAction", ex);
        // Only a scheduler-confirmed persistent retry is non-modal.
        if(ex is DurablePackageRetryException { IsFileWait:true })return;
        PcasaDialog.Show(this, ex.Message, UiLanguage.T("Dateiaktion fehlgeschlagen"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
