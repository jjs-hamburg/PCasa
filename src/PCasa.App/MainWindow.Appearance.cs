using System.IO;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed class AppearanceState
    {
        public string Theme { get; set; } = "Dark";
        public Dictionary<string,string> InfoRenameTemplates { get; set; } = new();
        public bool VirtualFoldersEnabled { get; set; } = true;
        public bool ConfirmVirtualImageDeletion { get; set; } = true;
        public string VirtualFolderDisplayMode { get; set; } = "Free";
        public string VirtualFolderPosition { get; set; } = "Bottom"; // migration fallback for legacy grouped albums
        public string VirtualFolderPlacement { get; set; } = "Parallel";
        public string VirtualFolderCustomRoot { get; set; } = "";
        public string VirtualFolderSuffix { get; set; } = "";
        public Dictionary<string,VirtualAlbumPlacement> VirtualAlbumPlacements { get; set; } = new();
        public string VirtualFolderAnchorPath { get; set; } = "";
        public string VirtualFolderAnchorPlacement { get; set; } = "After";
        public string FavoriteFolderMode { get; set; } = "Ask";
        public string FavoriteFolderSuffix { get; set; } = "-Best of";
        public string FavoriteFolderPlacement { get; set; } = "Parallel";
        public string FavoriteFolderCustomRoot { get; set; } = "";
        public string Language { get; set; } = "de";
        public string Background { get; set; } = "Auto";
        public bool PngPattern { get; set; }
        public bool AnimatedGifs { get; set; }
        public bool DynamicGalleryScrolling { get; set; } = true;
        // Only the JPG filename, never an absolute path. The folder is beside
        // PCasa.App.exe so the user's textures remain portable.
        public string? TextureFileName { get; set; }
        // User-approved default: Name ascending, per folder. No per-folder
        // configuration and no separate sorting persistence mechanism.
        public string GallerySortBy { get; set; } = "Name";
        public bool GallerySortDescending { get; set; }
        public string GalleryAttributeFilter { get; set; } = "None";
        public bool GalleryAttributeFilterInverted { get; set; }
        public bool DuplicateFiles { get; set; } = true;
        public bool DuplicateNames { get; set; }
        public bool DuplicatePixels { get; set; }
        public string DuplicateScope { get; set; } = "Catalog";
        public bool FaceRecognitionEnabled { get; set; } = true;
        public bool ShowFaceReviewBounds { get; set; } = true;
        public bool GroupFaceReview { get; set; }
        public bool ProgressHiddenByUser { get; set; }
        public double FaceWorkspaceFraction { get; set; } = .48;
        public double FaceTileSize { get; set; } = 132;
        public string FaceReviewSort { get; set; } = "Count";
        public bool FaceReviewDescending { get; set; } = true;
        public bool PersonIndexByFamilyName { get; set; }
        // New profiles show confirmed checks by default. An existing saved
        // explicit Problems/None selection is always respected.
        public string FolderStatusMode { get; set; } = "Always";
        public bool HideCollapsedFolders { get; set; }
        public bool HideCollapsedInFlatView { get; set; }
        public bool FlatFolderView { get; set; }
        public bool SearchGalleryViewOnly { get; set; }
        public bool TooltipsEnabled { get; set; } = true;
        public double ThumbnailSpacing { get; set; } = 10;
        public double ThumbnailWidth { get; set; } = 190;
        public bool GedcomFitToScreen { get; set; }
        public double GedcomZoom { get; set; } = 75;
        public double GedcomSpacing { get; set; } = 12;
        public bool? ShowThumbnailShadows { get; set; }
        public string ThumbnailShadowStrength { get; set; } = "Dezent";
        // New profiles remember the current photo by default. Older
        // profiles retain any explicitly saved user preference.
        public bool RestoreGalleryPosition { get; set; } = true;
        public double LastScrollOffset { get; set; }
        public string? LastFolderCanonicalPath { get; set; }
        public double LastFolderRelativeOffset { get; set; }
        // Immutable photo identity survives thumbnail-size and folder reflow.
        public long? LastVisibleImageId { get; set; }
        public double LastVisibleImageRelativeY { get; set; }
        public StartupViewportReference[]? StartupViewport { get; set; }
         public long? LastFocusedImageId { get; set; }
        public bool LastFocusedImageWasSoleSelection { get; set; }
        public string? SelectedTreePath { get; set; }
        public bool FolderExpansionsSaved { get; set; }
        public string[] ExpandedTreePaths { get; set; } = [];
        public bool ShowThumbnailFileNames { get; set; } = true;
        public bool BoldThumbnailFileNames { get; set; }
        public int ThumbnailFilenameFontSize { get; set; } = 10;
        public bool ShowThumbnailIcons { get; set; } = true;
        public double? WindowLeft { get; set; }
        public double? WindowTop { get; set; }
        public double? WindowWidth { get; set; }
        public double? WindowHeight { get; set; }
        public bool WindowMaximized { get; set; } = true;
        // Relative proportions of the resizable three-column workspace.
        // The folder's user preference stays intact while expanded GPS hides it.
        public bool FolderSidebarVisible { get; set; } = true;
        public double FolderSidebarFraction { get; set; } = 0.22;
        // Absolute WPF device-independent widths. Null migrates the
        // previous proportional preference on the first measured layout.
        public double? FolderSidebarWidth { get; set; }
        // Editing panel is independent of the gallery folder tree. Do not
        // reuse either visibility or width when switching photo/gallery mode.
        public bool ViewerEditingSidebarVisible { get; set; } = true;
        public double ViewerEditingSidebarFraction { get; set; } = 0.22;
        public double? ViewerEditingSidebarWidth { get; set; }
        // Shared normal GPS/Tags/Info width; the old fraction is read only
        // to migrate profiles from previous releases.
        public double? RightSidebarWidth { get; set; }
        public double? SidebarFraction { get; set; }
        public double ExpandedGpsFraction { get; set; } = 0.55;
        public bool GpsExpanded { get; set; }
        public bool ShowGpsFilmstrip { get; set; }
        public bool ShowGpxImport { get; set; }
        public double? GpsMapCenterLat { get; set; }
        public double? GpsMapCenterLon { get; set; }
        public double? GpsMapZoom { get; set; }
        public string? ActiveSidebarMode { get; set; }
        public string ActiveGpsProviderId { get; set; } = "openfreemap-liberty";
        public List<GpsMapProvider> GpsProviders { get; set; } = new();
    }

    // Legacy JSON defaults remain unchanged, including absent keys. Only a
    // genuinely new installation receives the new, persisted initial values.
    private static void InitializeNewProfileDefaults(string personalRoot,string sharedRoot)
    {
        if(File.Exists(Path.Combine(personalRoot,"appearance.json"))||
           File.Exists(Path.Combine(personalRoot,"ui-settings.json"))||
           File.Exists(Path.Combine(personalRoot,"pcasa.db"))||
           File.Exists(Path.Combine(sharedRoot,"pcasa.db")))return;

        static void Seed<T>(string directory,string name,T value)
        {
            Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,name);
            if(File.Exists(path))return;
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            JsonSerializer.Serialize(stream,value,new JsonSerializerOptions{WriteIndented=true});
        }

        // An existing archive must never be subjected to lower retention
        // merely because the catalog or personal appearance is missing.
        if(!Directory.Exists(Path.Combine(sharedRoot,"Undo")))
            Seed(sharedRoot,"undo-options.json",new UndoOptions
            {
                DirectoryPath=Path.Combine(sharedRoot,"Undo"),
                MaximumVersionsPerImage=3,MaximumBytes=20L*1024*1024*1024
            });
        Seed(personalRoot,"slideshow-settings.json",new SlideshowSettings
        {
            Transition="cube",GalleryPercent=95,BorderWidth=7
        });
        Seed(personalRoot,"appearance.json",NewProfileAppearance());
    }

    // One source of truth for newly installed profiles and the dialog's
    // "Standardwerte" action. Legacy JSON defaults still migrate unchanged.
    private static AppearanceState NewProfileAppearance() => new()
    {
        FolderSidebarWidth=250,HideCollapsedFolders=true,HideCollapsedInFlatView=true,
        ShowThumbnailShadows=true,ThumbnailShadowStrength="Normal",AnimatedGifs=true,
        VirtualFolderDisplayMode="Top",GroupFaceReview=true,GedcomFitToScreen=true
    };

    private readonly string _appearanceFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCasa", "appearance.json");

    private AppearanceState _appearance = new();
    private string? _sidebarMode;
    private bool _galleryPositionRestored;

    private void InitializeAppearance()
    {
        try
        {
            if (!IsWorkspaceHost)
                _appearance = JsonSerializer.Deserialize<AppearanceState>(JsonSerializer.Serialize(_workspaceHost._appearance))!;
            else if (File.Exists(_appearanceFile))
                _appearance = JsonSerializer.Deserialize<AppearanceState>(
                    File.ReadAllText(_appearanceFile)) ?? new AppearanceState();
            else
                _appearance.FolderSidebarWidth = 250;
        }
        catch (Exception ex) { PCasaDiagnostics.Write("Appearance.Load", ex); }
        // Explicit installer language has priority once, without resetting appearance.
        try
        {
            using var setupKey = Registry.CurrentUser.OpenSubKey(@"Software\PCasa", writable: true);
            var setupLanguage = setupKey?.GetValue("PendingSetupLanguage") as string;
            if (UiLanguage.IsSupported(setupLanguage))
            {
                _appearance.Language = setupLanguage!;
                setupKey!.DeleteValue("PendingSetupLanguage", throwOnMissingValue: false);
                SaveAppearance();
            }
        }
        catch (Exception ex) { PCasaDiagnostics.Write("Appearance.SetupLanguage", ex); }
        // Language selection lives in this existing appearance state. It is
        // safe for older profiles that have no Language key (defaults to de).
        UiLanguage.Current.Select(_appearance.Language);
        ClearLegacyGalleryBookmark();
        SyncLanguageMenu();
        // The shipped Leinwand textures were retired. Existing installations
        // must not keep a dangling reference to a now-deleted built-in file.
        // Preserve every independent user-supplied texture selection.
        if (_appearance.Background is "Canvas" or "CanvasDark" ||
            _appearance.TextureFileName?.StartsWith("Leinwand ",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            _appearance.TextureFileName = null;
            _appearance.Background = "Auto";
            SaveAppearance();
        }
        if (_appearance.ShowThumbnailShadows is null)
        {
            // One-time, non-destructive migration from the old separate
            // ui-settings.json; appearance.json is now the sole UI settings owner.
            try
            {
                var legacy = Path.Combine(
                    Path.GetDirectoryName(_appearanceFile)!, "ui-settings.json");
                if (File.Exists(legacy))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(legacy));
                    if (doc.RootElement.TryGetProperty("ShowThumbnailShadows", out var v) &&
                        v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _appearance.ShowThumbnailShadows = v.GetBoolean();
                }
            }
            catch (Exception ex) { PCasaDiagnostics.Write("Appearance.LegacyMigration", ex); }
            _appearance.ShowThumbnailShadows ??= false;
            SaveAppearance();
        }
        ApplyAppearance();
        ApplyTooltipSetting();
        SyncGallerySortMenu();
        UpdateOptionalFeatureMenuState();
        BrowseSurface.SetFaceReviewBoundsVisible(_appearance.ShowFaceReviewBounds);
        ManualFaceBoundsToggle.IsChecked=_appearance.ShowFaceReviewBounds;
        ManualFaceGroupToggle.IsChecked=_appearance.GroupFaceReview;
        SyncGalleryAttributeFilterUi();
        UiLanguage.Current.PropertyChanged += AppearanceUiLanguageChanged;
        RestoreWindowPlacement();
        InitializeWorkspaceLayout();
        InitializeGpsProviderMenu();
        SystemEvents.UserPreferenceChanged += AppearanceUserPreferenceChanged;
        Closed += AppearanceWindowClosed;
    }

    // One shutdown owner. The original MainWindow remains open until all
    // scheduler workers AND durable journal continuations have finished.
    // A canceled first Close() is never allowed to race a second disposer.
    private bool _shutdownStarted;
    private bool _shutdownFinished;
    private ShutdownProgressWindow? _shutdownProgressWindow;
    private bool _shutdownReviewOpen;

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownFinished)
        {
            PersistWindowBounds();
            return;
        }

        e.Cancel = true;
        if (_shutdownStarted || _shutdownReviewOpen) return;
        // A Save click may still be resolving its exact copy destination.
        // Do not close before that admission has reached the journal.
        if (_cropSavePending || _rawPublicationAdmissionPending)
        {
            _closeAfterEditAdmission = true;
            return;
        }
        if(_tagWriteActive)
        {
            _closeAfterTagAdmission=true;
            return;
        }
        if(_infoDateAdmissionPending)
        {
            _closeAfterInfoDateAdmission=true;
            return;
        }
        // Keep the first Close canceled while the rotation batch reaches
        // the journal. Both timer and close await that same admission.
        _shutdownReviewOpen=true;
        try
        {
            if(!await FlushGalleryRotationsAsync())return;
        }
        finally{_shutdownReviewOpen=false;}
        if(_shutdownStarted)return;
        // The dispatcher remained responsive while awaiting rotation. A
        // new Save/Tag/Date admission may have started during that wait.
        if(_cropSavePending||_rawPublicationAdmissionPending){_closeAfterEditAdmission=true;return;}
        if(_tagWriteActive){_closeAfterTagAdmission=true;return;}
        if(_infoDateAdmissionPending){_closeAfterInfoDateAdmission=true;return;}

        var acceptedExternal = HasPendingExternalWrites();
        var acceptedImageEdit = _photoEditSession is { } session &&
            _pendingEditImageIds.Contains(session.ImageId);
        // A map pin is a prospective destination, not an edit. Accepted
        // metadata and image writes are owned by the durable journal.
        bool unsavedTags=_tagDraft.HasChanges;
        bool unsavedDates=_infoSidebarDirty&&!_infoSidebarBusy;
        // A detached accepted external save must not suppress the warning
        // for an unrelated, newly opened editor draft.
        bool acceptedExternalReview=acceptedExternal&&(_externalEditReview is not null||HasInteractiveExternalBatch);
        bool unsavedImage=_viewerOpen&&!acceptedImageEdit&&!acceptedExternalReview&&
            (_photoEditSession?.HasChanges==true||GetPendingLiveEditStep() is not null);
        bool unsavedExternal=!acceptedExternal&&
            (_externalEditReview?.ResultPath is not null||
             HasInteractiveExternalBatch&&_externalBatchReview is {Outputs.Length:>0});
        if(unsavedTags||unsavedDates||unsavedImage||unsavedExternal)
        {
            PCasaDiagnostics.WriteMessage("Shutdown.UnsavedDraft",
                $"Tags={unsavedTags}; Dates={unsavedDates}; Image={unsavedImage}; External={unsavedExternal}");
            _shutdownReviewOpen = true;
            try
            {
                if (PcasaDialog.Show(this, UiLanguage.T("Ungespeicherte Bildbearbeitungen verwerfen?"),
                        UiLanguage.T("Bearbeiten"), MessageBoxButton.YesNo,
                        MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }
            finally { _shutdownReviewOpen = false; }
        }
        // An external session remains owned by the initiating window.
        if ((!IsWorkspaceHost || WorkspaceWindows.Count(window => window.IsVisible) > 1) && WorkspaceExternalActive(this))
        {
            PcasaDialog.Show(this, UiLanguage.T("Bitte zuerst die laufende externe Bearbeitung abschließen."),
                UiLanguage.T("Externe Bearbeitung"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _workspaceHost.RestoreWorkspacePlacement();
        // Accepted work belongs to the journal; only editor drafts are discarded.
        _galleryRotationTimer?.Stop();
        _tagDraft.Clear();
        // Save the ACTUAL visible folder expansion before shutdown begins.
        // Event-driven saves alone can miss programmatic changes or be
        // overwritten by late scan/tree rebuilds during asynchronous disposal.
        // This is independent of the optional gallery-position preference.
        SaveFolderTreeState();
        // The user's gallery/tree focus belongs to the moment they close
        // PCasa, NOT the later Closed event after asynchronous worker cleanup.
        // A running import may still publish/reflow the gallery while waiting.
        SaveGalleryPosition();
        if (!IsWorkspaceHost)
        {
            _tagDraft.Clear();
            ClearInfoBatchSidebar();
            StopUiLatencyMonitoring();
            _faceMatchingCancellation?.Cancel();
            _shutdownStarted = true;
            _shutdownFinished = true;
            Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        if (WorkspaceWindows.Any(window => window != this && window.IsVisible))
        {
            // The durable package factories still belong to this window.
            // Keep their dispatcher and services alive until the final view.
            if (WorkspaceExternalActive(this)) return;
            ClearInfoBatchSidebar();
            CancelEditSession();
            Hide();
            RefreshWorkspaceButtons();
            return;
        }
        _shutdownStarted = true;
        ClearInfoBatchSidebar();
        StopUiLatencyMonitoring();
        _faceMatchingCancellation?.Cancel();
        StopCardDavSchedule();
        // Freeze new dispatch synchronously. The writer currently inside its
        // original-file transaction will finish and checkpoint, then yield.
        _scheduler.BeginGracefulShutdown();
        // Stop producers immediately. BackgroundScan_WindowClosed runs only
        // AFTER disposal and is too late to stop startup probes/inventories.
        _backgroundMonitorClosing = true;
        _backgroundDebounceTimer?.Stop();
        _backgroundMonitorRefreshTimer?.Stop();
        _cacheMaintenanceTimer?.Stop();
        _backgroundLifetime?.Cancel();
        _backgroundCurrentScanCancellation?.Cancel();
        _cacheMaintenanceCancellation?.Cancel();

        // Show noninteractive progress while active workers are being
        // drained or canceled, including the bounded wait for blocked reads.
        // Queued durable work alone never requires a shutdown dialog.
        var busy = _databaseBackupTask is { IsCompleted: false } ||
            ExifToolKeywordWriter.HasActiveWrites ||
            ExifToolProcessRegistry.LiveCount > 0 ||
            ExifToolKeywordWriter.HasLiveSessions ||
            _scheduler.Snapshot().Any(job =>
                job.State is SchedulerJobState.Running or SchedulerJobState.YieldRequested);
        // Disable pointer input, NOT the WPF window: IsEnabled=false
        // applies the disabled visual state to every child and makes
        // the folder tree unreadable while the shutdown dialog is shown.
        MainLayout.IsHitTestVisible = false;
        if (busy&&_upgradeProgressWindow is null)
        {
            _shutdownProgressWindow = new ShutdownProgressWindow { Owner = this };
            _shutdownProgressWindow.Show();
        }

        // All slow work takes place off the WPF dispatcher. A normal idle
        // shutdown has no modal UI and reaches Close() as soon as the workers
        // acknowledge cancellation.
        _ = FinishShutdownAsync();
    }

    // A worker clock, not a DispatcherTimer: a stuck WPF thread cannot
    // conceal its own delay. At most one outstanding probe; UI callback
    // performs only one atomic write and never logs or queries SQLite.
    private System.Threading.Timer? _uiLatencyTimer;
    private long _uiProbeStarted,_uiProbeAcknowledged,_uiProbeReported;
    private int _uiProbeBusy;

    private void StartUiLatencyMonitoring()
    {
        if(_uiLatencyTimer is not null)return;
        _uiLatencyTimer=new System.Threading.Timer(state=>
        {
            if(Interlocked.Exchange(ref _uiProbeBusy,1)!=0)return;
            try
            {
                if(Dispatcher.HasShutdownStarted||Dispatcher.HasShutdownFinished)return;
                long now=Environment.TickCount64;
                long started=Volatile.Read(ref _uiProbeStarted);
                long acknowledged=Volatile.Read(ref _uiProbeAcknowledged);
                if(started!=0&&acknowledged<started)
                {
                    if(now-started>=1000&&_uiProbeReported!=started)
                    {
                        _uiProbeReported=started;
                        PCasaDiagnostics.WriteMessage("UI.DispatcherBlocked",$"Input probe pending for {now-started} ms");
                    }
                    return;
                }
                if(started!=0&&acknowledged-started>=250)
                    PCasaDiagnostics.WriteMessage("UI.DispatcherLatency",$"Input delay={acknowledged-started} ms");
                Volatile.Write(ref _uiProbeStarted,now);
                _=Dispatcher.BeginInvoke(new Action(()=>
                    Volatile.Write(ref _uiProbeAcknowledged,Environment.TickCount64)),
                    System.Windows.Threading.DispatcherPriority.Input);
            }
            catch(Exception ex){PCasaDiagnostics.Write("UI.DispatcherMonitor",ex);}
            finally{Interlocked.Exchange(ref _uiProbeBusy,0);}
        },null,250,250);
    }

    private void StopUiLatencyMonitoring()
    {
        Interlocked.Exchange(ref _uiLatencyTimer,null)?.Dispose();
    }

    private async Task FinishShutdownAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // A short automatic acceptance transaction already in flight
            // must finish before the database/scheduler are disposed.
            await _automaticAdmissionGate.WaitAsync();
            _automaticAdmissionGate.Release();
            await Task.Run(async () =>
            {
                var stage=System.Diagnostics.Stopwatch.StartNew();
                // The one scheduler cancels all jobs and journals completed
                // durable steps. A non-cancellable NAS directory READ may still
                // be blocked inside Windows for minutes, however. Never keep
                // the application open just to wait for that read.
                // Active manual mutations / native metadata writers DO require
                // the normal full drain, to protect originals and package steps.
                // The backup is a session operation. The same drain cancels
                // queued work and waits for active backup cleanup.
                await _scheduler.PrepareGracefulShutdownAsync();
                PCasaDiagnostics.WriteMessage("Shutdown.Drain",$"Scheduler drain: {stage.ElapsedMilliseconds} ms.");
                stage.Restart();
                var criticalWorkActive = ExifToolKeywordWriter.HasActiveWrites ||
                    _scheduler.Snapshot().Any(job =>
                        job.WorkKind == SchedulerWorkKind.Catalog &&
                        job.Priority <= SchedulerPriority.UserAction &&
                        job.State is SchedulerJobState.Running or
                            SchedulerJobState.YieldRequested);
                var disposal = _scheduler.DisposeAsync().AsTask();
                try
                {
                    if (criticalWorkActive)
                    {
                        await disposal;
                        _faceTensors.Dispose();
                    }
                    else
                    {
                        // Only background scans, probes, and cache/catalog reads
                        // remain. Their SQLite writes are transactional; unfinished
                        // scan steps resume from confirmed checkpoints next time.
                        // Do not force-close a native manual original-file writer.
                        var finished = await Task.WhenAny(disposal,
                            Task.Delay(TimeSpan.FromSeconds(2)));
                        if (ReferenceEquals(finished, disposal))
                        {
                            await disposal;
                            _faceTensors.Dispose();
                        }
                        else
                        {
                            PCasaDiagnostics.WriteMessage("Shutdown.BackgroundRead",
                                "Canceled background work did not exit within 2 s; " +
                                "closing without waiting for blocked source reads.");
                            // Observe eventual cleanup errors without making the
                            // window wait on an OS call that ignores cancellation.
                            _ = disposal.ContinueWith(task =>
                            {
                                if (task.Exception is not null)
                                    PCasaDiagnostics.Write("Shutdown.LateWorker",
                                        task.Exception);
                                // Dispose only after the delayed workers stop.
                                try { _faceTensors.Dispose(); }
                                catch (Exception ex) { PCasaDiagnostics.Write("Shutdown.FaceRuntime", ex); }
                            }, TaskScheduler.Default);
                        }
                    }
                }
                finally
                {
                    // Full drain for active source edits; otherwise no native
                    // source writer is active and read-only ExifTool children
                    // can be stopped even when an OS probe remains blocked.
                    PCasaDiagnostics.WriteMessage("Shutdown.Dispose",$"Scheduler/runtime disposal: {stage.ElapsedMilliseconds} ms.");
                    stage.Restart();
                    ExifToolProcessRegistry.StopAll();
                    ExifToolKeywordWriter.StopAll();
                    PCasaDiagnostics.WriteMessage("Shutdown.Native",$"Native metadata cleanup: {stage.ElapsedMilliseconds} ms.");
                }
            });
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Shutdown.Workers", ex);
            // Even an exceptional cleanup must be visible in diagnostics;
            // do not create a second disposal path on the UI thread.
        }
        finally
        {
            watch.Stop();
            if (watch.ElapsedMilliseconds >= 1000)
                PCasaDiagnostics.WriteMessage("Shutdown.Duration",
                    $"Abschlussdauer: {watch.ElapsedMilliseconds} ms; " +
                    "Scheduler und native Metadatenprozesse abgeschlossen.");
            // Accepted durable jobs retain their confirmed checkpoints.
            // Only unconfirmed editor drafts are discarded.
            _shutdownProgressWindow?.Close();
            _shutdownProgressWindow = null;
            _shutdownFinished = true;
            if (!Dispatcher.HasShutdownStarted)
            {
                try{StartUpgradeHandoff();}
                catch(Exception ex)
                {
                    PCasaDiagnostics.Write("Update.Handoff",ex);
                    _upgradeProgressWindow?.Finish();
                    PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
                }
                _upgradeProgressWindow?.Finish();
                _upgradeProgressWindow=null;
                Close();
            }
        }
    }

    private void PersistWindowBounds()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
            double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
            bounds.Width >= MinWidth && bounds.Height >= MinHeight)
        {
            _appearance.WindowLeft = bounds.Left;
            _appearance.WindowTop = bounds.Top;
            _appearance.WindowWidth = bounds.Width;
            _appearance.WindowHeight = bounds.Height;
        }
        _appearance.WindowMaximized = WindowState == WindowState.Maximized;
        SaveAppearance();
    }

    private void RestoreWindowPlacement()
    {
        if (_appearance.WindowWidth is double width &&
            _appearance.WindowHeight is double height &&
            _appearance.WindowLeft is double left &&
            _appearance.WindowTop is double top &&
            double.IsFinite(width) && double.IsFinite(height) &&
            double.IsFinite(left) && double.IsFinite(top) &&
            width >= MinWidth && height >= MinHeight)
        {
            var desktop = new Rect(SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);
            var stored = new Rect(left, top, width, height);
            if (desktop.IntersectsWith(stored))
            {
                Left = left;
                Top = top;
                Width = width;
                Height = height;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
        }
        if (_appearance.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    private void AppearanceWindowClosed(object? sender, EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= AppearanceUserPreferenceChanged;
        UiLanguage.Current.PropertyChanged -= AppearanceUiLanguageChanged;
    }

    private void AppearanceUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_appearance.Theme != "System" || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(ApplyAppearance);
    }

    private AppearanceState? _workspaceAppearanceBaseline;
    private static readonly HashSet<string> LocalWorkspaceAppearance = new(StringComparer.Ordinal)
    {
        "GallerySortBy", "GallerySortDescending", "GalleryAttributeFilter", "GalleryAttributeFilterInverted",
        "DuplicateScope", "FlatFolderView", "SearchGalleryViewOnly", "ThumbnailWidth", "ThumbnailSpacing",
        "LastScrollOffset", "LastFolderCanonicalPath", "LastFolderRelativeOffset", "LastVisibleImageId",
        "LastVisibleImageRelativeY", "StartupViewport", "LastFocusedImageId", "LastFocusedImageWasSoleSelection",
        "SelectedTreePath", "FolderExpansionsSaved", "ExpandedTreePaths", "WindowLeft", "WindowTop",
        "WindowWidth", "WindowHeight", "WindowMaximized", "FolderSidebarVisible", "FolderSidebarFraction",
        "FolderSidebarWidth", "ViewerEditingSidebarVisible", "ViewerEditingSidebarFraction",
        "ViewerEditingSidebarWidth", "RightSidebarWidth", "SidebarFraction", "ExpandedGpsFraction",
        "GpsExpanded", "ShowGpsFilmstrip", "GpsMapCenterLat", "GpsMapCenterLon", "GpsMapZoom",
        "ActiveSidebarMode", "GedcomFitToScreen", "GedcomZoom", "GedcomSpacing", "FaceWorkspaceFraction",
        "FaceTileSize", "FaceReviewSort", "FaceReviewDescending"
    };

    private void CaptureAppearanceBaseline() =>
        _workspaceAppearanceBaseline = JsonSerializer.Deserialize<AppearanceState>(JsonSerializer.Serialize(_appearance));

    private bool MergeWorkspaceAppearance()
    {
        if (_workspaceAppearanceBaseline is null) return IsWorkspaceHost;
        if (_workspaceHost._mergingWorkspaceAppearance) return false;
        _workspaceHost._mergingWorkspaceAppearance = true;
        try
        {
            var changed = typeof(AppearanceState).GetProperties().Where(property =>
                !LocalWorkspaceAppearance.Contains(property.Name) &&
                JsonSerializer.Serialize(property.GetValue(_appearance)) !=
                JsonSerializer.Serialize(property.GetValue(_workspaceAppearanceBaseline))).ToArray();
            if (changed.Length != 0)
                foreach (var other in WorkspaceWindows.Where(w => w != this).ToArray())
                {
                    var copy=JsonSerializer.Deserialize<AppearanceState>(JsonSerializer.Serialize(_appearance))!;
                    foreach (var property in changed) property.SetValue(other._appearance,property.GetValue(copy));
                    other.CaptureAppearanceBaseline();
                    other.ApplyAppearance();
                }
            CaptureAppearanceBaseline();
            return true;
        }
        finally { _workspaceHost._mergingWorkspaceAppearance = false; }
    }
    private bool _mergingWorkspaceAppearance;

    private bool _appearanceDialogPreviewActive;
    private bool _appearanceSaveDeferred;

    private void SaveAppearance()
    {
        // Background callbacks can request a save during the modal preview.
        // Never publish or persist the temporary values before OK.
        if (_appearanceDialogPreviewActive)
        {
            _appearanceSaveDeferred=true;
            return;
        }
        if (!MergeWorkspaceAppearance()) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_appearanceFile)!);
            File.WriteAllText(_appearanceFile, JsonSerializer.Serialize(_workspaceHost._appearance));
        }
        catch (Exception ex) { PCasaDiagnostics.Write("Appearance.Save", ex); }
    }

    private void ApplyTooltipSetting()
    {
        // One shared application-wide gate handles dynamically created folder
        // labels, context menus and independently opened WPF windows too.
        App.SetTooltipsEnabled(_appearance.TooltipsEnabled);
        System.Windows.Controls.ToolTipService.SetIsEnabled(this, _appearance.TooltipsEnabled);
    }

    private void AppearanceLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string code } ||
            !UiLanguage.IsSupported(code)) return;
        _appearance.Language = code;
        UiLanguage.Current.Select(code);
        SyncLanguageMenu();
        SaveAppearance();
    }

    private void SyncLanguageMenu()
    {
        if (LanguageGermanMenu is null || LanguageEnglishMenu is null) return;
        LanguageGermanMenu.IsChecked = UiLanguage.Current.Code == "de";
        LanguageEnglishMenu.IsChecked = UiLanguage.Current.Code == "en";
    }

    // The sort selector shows the currently chosen field. Its text is generated
    // at runtime, so changing language must refresh it just like XAML bindings.
    private void AppearanceUiLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UiLanguage.Revision) ||
            Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess())
        {
            SyncGallerySortMenu();
            SyncGalleryAttributeFilterUi();
            RefreshTagDraftControls();
            RefreshEditorToolLabels();
        }
        else
            Dispatcher.BeginInvoke(new Action(() =>
            {
                SyncGallerySortMenu();
                SyncGalleryAttributeFilterUi();
                RefreshTagDraftControls();
                RefreshEditorToolLabels();
            }));
    }

    private void AppearanceSettings_Click(object sender, RoutedEventArgs e)
    {
        PicasaGalleryScrollBar.StopMotion();
        // Appearance is NOT navigation. Capture the actual top image BEFORE
        // opening the modal editor: later layout reflows (including WPF's
        // ThemeMode refresh after dialog close) must not choose a new anchor.
        var originalGalleryAnchor = CaptureGalleryAnchor();
        var originalGalleryOffset = BrowseScrollViewer.VerticalOffset;
        var originalNavigationVersion = _explicitGalleryNavigationVersion;
        var originalActiveFolderId = _activePhotoFolderId;

        // The only appearance editor stages all values until OK.
        // This is a snapshot; dialog controls never mutate persisted state.
        var current = CaptureAppearanceDialogValues(_appearance,_viewerSettings);
        var defaults = CaptureAppearanceDialogValues(NewProfileAppearance(),new PhotoViewerSettings());
        var dialog = new AppearanceSettingsWindow(current,defaults)
        {
            Owner = this
        };
        // Live preview changes the in-memory appearance only. Persist solely
        // on OK; Cancel or X restores the original snapshot.
        void Preview(AppearanceDialogValues candidate, bool persist)
        {
            bool themeChanged=candidate.Theme!=_appearance.Theme;
            bool backgroundChanged=candidate.Background!=_appearance.Background||
                candidate.Texture!=_appearance.TextureFileName;
            bool geometryChanged=candidate.FileNames!=_appearance.ShowThumbnailFileNames||
                candidate.CaptionSize!=_appearance.ThumbnailFilenameFontSize;
            bool galleryOptionsChanged=geometryChanged||candidate.FolderStatus!=_appearance.FolderStatusMode||
                candidate.BoldFileNames!=_appearance.BoldThumbnailFileNames||
                candidate.Icons!=_appearance.ShowThumbnailIcons||candidate.Shadows!=(_appearance.ShowThumbnailShadows==true)||
                candidate.ShadowStrength!=_appearance.ThumbnailShadowStrength||candidate.PngPattern!=_appearance.PngPattern||candidate.AnimatedGifs!=_appearance.AnimatedGifs;
            bool layoutChanged=themeChanged||geometryChanged;
            bool tooltipsChanged=candidate.Tooltips!=_appearance.TooltipsEnabled;
            var visibilityChanged = candidate.HideCollapsed != _appearance.HideCollapsedFolders;
            var flatVisibilityChanged = _appearance.FlatFolderView &&
                candidate.HideCollapsedInFlat != _appearance.HideCollapsedInFlatView;
            if(layoutChanged||visibilityChanged||flatVisibilityChanged)
            {
                _pendingGalleryAnchor = originalGalleryAnchor;
                _restoringGalleryLayoutAnchor = true;
            }
            _appearance.PngPattern=candidate.PngPattern;
            _appearance.AnimatedGifs=candidate.AnimatedGifs;
            if (_appearance.DynamicGalleryScrolling != candidate.DynamicGalleryScrolling)
                PicasaGalleryScrollBar.StopWheelMotion();
            _appearance.DynamicGalleryScrolling = candidate.DynamicGalleryScrolling;
            _appearance.Theme = candidate.Theme;
            _appearance.Background = candidate.Background;
            _appearance.TextureFileName = candidate.Texture;
            _appearance.FolderStatusMode = candidate.FolderStatus;
            _appearance.RestoreGalleryPosition = candidate.RestorePosition;
            _appearance.HideCollapsedFolders = candidate.HideCollapsed;
            _appearance.HideCollapsedInFlatView = candidate.HideCollapsedInFlat;
            _appearance.ShowThumbnailFileNames = candidate.FileNames;
            _appearance.BoldThumbnailFileNames = candidate.BoldFileNames;
            _appearance.ShowThumbnailIcons = candidate.Icons;
            _appearance.ShowThumbnailShadows = candidate.Shadows;
            _appearance.ThumbnailShadowStrength = candidate.ShadowStrength;
            _appearance.TooltipsEnabled = candidate.Tooltips;
            _appearance.ThumbnailFilenameFontSize = candidate.CaptionSize;
            if(themeChanged||backgroundChanged||galleryOptionsChanged)
                ApplyAppearanceCore(themeChanged,galleryOptionsChanged,
                    backgroundChanged||themeChanged&&candidate.Background=="Auto");
            if(tooltipsChanged)ApplyTooltipSetting();
            if (visibilityChanged)
            {
                UpdateGalleryFolderVisibility();
                RefreshGallerySearchAfterTreeVisibilityChange();
            }
            if (flatVisibilityChanged)
                RefreshFlatFolderList();
            if(layoutChanged||visibilityChanged||flatVisibilityChanged)
                _ = Dispatcher.BeginInvoke(new Action(() =>
                    RestoreAppearanceGalleryAnchor(originalGalleryAnchor,
                        originalGalleryOffset, originalNavigationVersion, originalActiveFolderId)),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            if (Enum.TryParse<PhotoSequenceScope>(candidate.SequenceScope,
                    out var sequence) && Enum.IsDefined(sequence))
            {
                // Preview must not persist viewer settings without acceptance.
                if (persist) ApplyPhotoSequenceScope(sequence);
            }
            if (persist)
            {
                if(_viewerSettings.WheelNavigates!=candidate.WheelNavigates)
                {
                    _viewerSettings.WheelNavigates=candidate.WheelNavigates;
                    _viewerSettings.Save();
                }
                SaveAppearance();
            }
        }
        dialog.PreviewChanged += candidate => Preview(candidate, false);
        _appearanceDialogPreviewActive=true;
        bool accepted=false;
        try { accepted=dialog.ShowDialog()==true; }
        finally
        {
            _appearanceDialogPreviewActive=false;
            var deferred=_appearanceSaveDeferred;
            _appearanceSaveDeferred=false;
            if(accepted) Preview(dialog.Values,true);
            else
            {
                Preview(current,false);
                if(deferred) SaveAppearance();
            }
        }
    }

    private static AppearanceDialogValues CaptureAppearanceDialogValues(AppearanceState appearance,PhotoViewerSettings viewer)
        => new(appearance.Theme,appearance.Background,appearance.TextureFileName,
            appearance.FolderStatusMode,appearance.RestoreGalleryPosition,
            appearance.HideCollapsedFolders,appearance.HideCollapsedInFlatView,
            appearance.ShowThumbnailFileNames,appearance.BoldThumbnailFileNames,
            appearance.ShowThumbnailIcons,appearance.ShowThumbnailShadows==true,
            appearance.TooltipsEnabled,viewer.SequenceScope.ToString(),
            appearance.ThumbnailFilenameFontSize is 10 or 12 or 14
                ? appearance.ThumbnailFilenameFontSize : 10,
            appearance.ShowThumbnailShadows==true ? appearance.ThumbnailShadowStrength : "Aus",
            viewer.WheelNavigates,appearance.PngPattern,appearance.AnimatedGifs,appearance.DynamicGalleryScrolling);

    private void ApplyAppearance()=>ApplyAppearanceCore(true,true,true);

    private void ApplyAppearanceCore(bool applyTheme,bool applyGalleryOptions,bool applyBackground)
    {
        if (!_appearance.DynamicGalleryScrolling) PicasaGalleryScrollBar.StopWheelMotion();
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var mode = _appearance.Theme;
        var useLight = mode == "Light" || (mode == "System" && IsWindowsLightTheme());
        long themeMs=0,paletteMs=0;
        if(applyTheme)
        {
        // WPF's built-in controls and window chrome must use the SAME mode as
        // our PCasa brushes. Changing brushes alone left Fluent.Dark controls
        // (radio buttons, buttons and title bars) white on light panels.
        // Application-level theme ownership also covers future dialogs.
#pragma warning disable WPF0001 // .NET 10 WPF Fluent ThemeMode is experimental
        var themeMode=mode == "System" ? ThemeMode.System : useLight ? ThemeMode.Light : ThemeMode.Dark;
        if(Application.Current.ThemeMode!=themeMode)Application.Current.ThemeMode=themeMode;
#pragma warning restore WPF0001
        themeMs=clock.ElapsedMilliseconds;
        SetColor("PcasaWindowBrush", useLight ? "#F5F5F2" : "#202122");
        SetColor("PcasaTopBrush", useLight ? "#E9E9E7" : "#1A1B1D");
        SetColor("PcasaPanelBrush", useLight ? "#F0F0EE" : "#252628");
        SetColor("PcasaPanelAltBrush", useLight ? "#E7E7E5" : "#2B2C2F");
        SetColor("PcasaTextBrush", useLight ? "#212121" : "#E7E7E7");
        SetColor("PcasaFaceGroupBrush", useLight ? "#494B4E" : "#C9CCCF");
        SetColor("PcasaFaceGroupTextBrush", useLight ? "#F3F3F3" : "#202122");
        SetColor("PcasaMutedTextBrush", useLight ? "#606064" : "#A9AAAC");
        SetColor("PcasaDeleteIconBrush", useLight ? "#BE2736" : "#DF4A54");
        SetColor("PcasaDividerBrush", useLight ? "#CFCFCD" : "#383A3D");
        SetColor("PcasaToolbarFrameBrush", useLight ? "#9DA2A6" : "#73777B");
        SetColor("PcasaSelectionBrush", useLight ? "#BBD8EB" : "#42474B");
        SetColor("PcasaHoverBrush", useLight ? "#E0EBF4" : "#303235");
        SetColor("PcasaSearchActiveBrush", useLight ? "#D8D8D6" : "#424447");
        SetColor("PcasaSearchActiveTextBrush", useLight ? "#212121" : "#F5F5F5");
        paletteMs=clock.ElapsedMilliseconds-themeMs;
        }
        if(applyGalleryOptions)
        {
        GalleryViewFilterToggle.IsChecked = _appearance.SearchGalleryViewOnly;
        UpdateAllFoldersButtonState();
        BrowseSurface.SetThumbnailAnnotations(_appearance.ShowThumbnailFileNames, _appearance.ShowThumbnailIcons);
        BrowseSurface.SetPngPattern(_appearance.PngPattern);
        BrowseSurface.SetAnimatedGifs(_appearance.AnimatedGifs);
        UpdateViewerPngBackground();
        // The GPS filmstrip uses the same global thumbnail-icon preference.
        foreach (var item in _gpsFilmstripEntries)
            item.ShowIcons = _appearance.ShowThumbnailIcons;
        BrowseSurface.SetFilenameBold(_appearance.BoldThumbnailFileNames);
        BrowseSurface.SetFilenameFontSize(_appearance.ThumbnailFilenameFontSize);
        var thumbnailShadowStrength=_appearance.ShowThumbnailShadows == true
            ? _appearance.ThumbnailShadowStrength : "Aus";
        BrowseSurface.SetShadowStrength(thumbnailShadowStrength);
        ManualFaceReviewList.ShadowStrength=thumbnailShadowStrength;
        if(_appliedFolderStatusMode!=_appearance.FolderStatusMode)
        {
            ApplyFolderStatusMode();
            _appliedFolderStatusMode=_appearance.FolderStatusMode;
        }
        if (ThumbnailSizeSlider is not null&&!_gedcomToolbar)
            ThumbnailSizeSlider.Value = Math.Clamp(_appearance.ThumbnailWidth, 72, 600);
        _appearance.ThumbnailSpacing = Math.Clamp(_appearance.ThumbnailSpacing, 0, 160);
        if (ThumbnailSpacingSlider is not null&&!_gedcomToolbar)
            ThumbnailSpacingSlider.Value = _appearance.ThumbnailSpacing;
        BrowseSurface.SetThumbnailSpacing(_appearance.ThumbnailSpacing);
        }
        if(applyBackground)
        {
        var actualBackground=_appearance.Background=="Auto"?(useLight?"Light":"Dark"):_appearance.Background;
        var background = ResolveGalleryBackground(actualBackground,
            VisualTreeHelper.GetDpi(BrowseSurface), useLight, out var isLight);
        BrowseSurface.SetLightTheme(isLight);
        BrowseScrollViewer.Background = background;
        if(PersonInformationPanel is not null)PersonInformationPanel.Background=background;
        BrowseSurface.SetGalleryBackground(background);
        }
        if(applyTheme)
        {
            var elapsed=clock.ElapsedMilliseconds;
            PCasaDiagnostics.WriteMessage("Appearance.ThemeTiming",
                $"Mode={mode}; WpfThemeMs={themeMs}; PaletteMs={paletteMs}; OtherMs={elapsed-themeMs-paletteMs}");
            _=Dispatcher.BeginInvoke(new Action(()=>PCasaDiagnostics.WriteMessage("Appearance.ThemeRender",
                $"Mode={mode}; DispatcherRenderMs={clock.ElapsedMilliseconds}")),
                System.Windows.Threading.DispatcherPriority.Render);
        }
    }

    private static bool IsWindowsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 0)) != 0;
        }
        catch { return false; }
    }

    private static void SetColor(string resource, string hex)
    {
        // Never mutate an existing WPF resource brush: StaticResource lookups
        // can auto-freeze Freezables even if the original dictionary said Freeze=False.
        // DynamicResource consumers pick up the replacement automatically.
        var color=(Color)ColorConverter.ConvertFromString(hex);
        if(Application.Current.Resources[resource] is SolidColorBrush current)
        {
            if(current.Color==color)return;
            if(!current.IsFrozen){current.Color=color;return;}
        }
        Application.Current.Resources[resource] = new SolidColorBrush(color);
    }

    private string? _cachedGalleryTexture;
    private DateTime _cachedGalleryTextureWriteTime;
    private BitmapSource? _cachedGalleryTextureBitmap;
    private bool _cachedGalleryTextureLight;
    private string? _appliedFolderStatusMode;

    private Brush ResolveGalleryBackground(string mode, DpiScale dpi,
        bool designIsLight, out bool isLight)
    {
        isLight = mode == "Light" || (mode == "Auto" && designIsLight);
        if (mode != "Texture")
            return mode == "Light"
                ? new SolidColorBrush(Color.FromRgb(239, 238, 234))
                : new SolidColorBrush(Color.FromRgb(32, 33, 34));
        var selected = GalleryTextureLibrary.FindFile(_appearance.TextureFileName);
        if (selected is not null)
        {
            try
            {
                var stamp=File.GetLastWriteTimeUtc(selected);
                if(_cachedGalleryTextureBitmap is null||_cachedGalleryTexture!=selected||_cachedGalleryTextureWriteTime!=stamp)
                {
                    var bitmap=GalleryTextureLibrary.LoadBitmap(selected);
                    _cachedGalleryTextureLight=GalleryTextureLibrary.IsLight(bitmap);
                    _cachedGalleryTextureBitmap=bitmap;
                    _cachedGalleryTexture=selected;_cachedGalleryTextureWriteTime=stamp;
                }
                isLight=_cachedGalleryTextureLight;
                return GalleryTextureLibrary.CreateBrush(_cachedGalleryTextureBitmap,dpi);
            }
            catch (Exception ex)
            {
                PCasaDiagnostics.Write("Appearance.Texture", ex);
            }
        }
        // Missing/invalid user file: retain the selection in settings so it
        // can be restored, but always keep the gallery usable.
        isLight = designIsLight;
        return designIsLight
            ? new SolidColorBrush(Color.FromRgb(239, 238, 234))
            : new SolidColorBrush(Color.FromRgb(32, 33, 34));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (BrowseSurface is null || BrowseScrollViewer is null ||
            _appearance.Background != "Texture") return;
        var useLight = _appearance.Theme == "Light" ||
            (_appearance.Theme == "System" && IsWindowsLightTheme());
        var background = ResolveGalleryBackground("Texture", newDpi,
            useLight, out var isLight);
        BrowseSurface.SetLightTheme(isLight);
        BrowseScrollViewer.Background = background;
        if(PersonInformationPanel is not null)PersonInformationPanel.Background=background;
        BrowseSurface.SetGalleryBackground(background);
    }

    private void SaveGalleryPosition()
    {
        // Tree focus is independent from scrolling (which must never select
        // a different folder). Persist its current selection even when the
        // optional gallery-position restoration is disabled.
        if (FoldersTree.SelectedItem is TreeViewItem { Tag: FolderTreeTag tag })
        {
            // Explorer Ansicht can temporarily insert uncatalogued folders.
            // Never save one of those transient nodes as the startup focus.
            _appearance.SelectedTreePath=ExplorerPermanentSelectionPath()??_appearance.SelectedTreePath;
        }
        // Do not overwrite a valid saved anchor with the initial zero
        // position if PCasa is closed before the catalog becomes visible.
        if (_startupGalleryPublished && _appearance.RestoreGalleryPosition && _browseIndex.Count > 0 &&
            BrowseSurface.HasVisiblePhotoSections)
        {
            var scrollOffset = BrowseScrollViewer.VerticalOffset;
            _appearance.LastScrollOffset = scrollOffset;
            if (CaptureGalleryAnchor() is { } anchor)
            {
                _appearance.LastVisibleImageId = anchor.ImageId;
                _appearance.LastVisibleImageRelativeY = anchor.RelativeY;
            }
            if (BrowseSurface.GetFolderIdAtOffset(scrollOffset + 4) is long folderId &&
                BrowseSurface.GetFolderOffset(folderId) is double folderTop)
            {
                var folder = _photoFolders.FirstOrDefault(item => item.Id == folderId);
                if (folder is not null)
                {
                    _appearance.LastFolderCanonicalPath = folder.CanonicalPath;
                    _appearance.LastFolderRelativeOffset = Math.Max(0, scrollOffset - folderTop);
                }
            }
            SaveStartupViewportReferences();
            _appearance.LastFocusedImageId = _gallerySelection.FocusedId;
            _appearance.LastFocusedImageWasSoleSelection =
                _gallerySelection.FocusedId is long focused &&
                _selectedImageIds.Count == 1 && _selectedImageIds.Contains(focused);
        }
        SaveAppearance();
    }

    private void RestoreGalleryPositionOnce()
    {
        if (_galleryPositionRestored || !_appearance.RestoreGalleryPosition ||
            _browseIndex.Count == 0) return;
        // Do not consume the one-time restore before the gallery has an
        // actual measured scroll extent. Otherwise startup shows the top
        // and no subsequent refresh is allowed to restore the user view.
        BrowseScrollViewer.UpdateLayout();
        if (BrowseScrollViewer.ScrollableHeight <= 0 &&
            _appearance.LastScrollOffset > 0) return;
        // Explicit user navigation during startup takes priority over a
        // delayed automatic restore of yesterday's position.
        if (_explicitGalleryNavigationVersion != 0)
        {
            _galleryPositionRestored = true;
            return;
        }
        var target = _appearance.LastScrollOffset;
        if (_appearance.LastVisibleImageId is long imageId &&
            BrowseSurface.GetImageAnchorOffset(
                imageId, _appearance.LastVisibleImageRelativeY) is double imageTop)
            target = imageTop;
        else if (_appearance.LastFolderCanonicalPath is { Length: > 0 } path &&
            _photoFolders.FirstOrDefault(folder =>
                string.Equals(folder.CanonicalPath, path, StringComparison.OrdinalIgnoreCase)) is { } folder &&
            BrowseSurface.GetFolderOffset(folder.Id) is double folderTop)
            target = folderTop + _appearance.LastFolderRelativeOffset;
        // A transient startup/reflow anchor at image zero must not undo the
        // persisted user's anchor a few lines later in the refresh pipeline.
        _pendingGalleryAnchor = null;
        _galleryPositionRestored = true;
        // This scroll is programmatic RESTORATION, not a user navigation.
        // Do not let its delayed WPF ScrollChanged event invalidate the
        // anchor or the pending startup view.
        _restoringGalleryLayoutAnchor = true;
        var restorationRevision = ++_galleryLayoutRestoreRevision;
        BrowseScrollViewer.ScrollToVerticalOffset(Math.Max(0, target));
        BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (restorationRevision == _galleryLayoutRestoreRevision)
                _restoringGalleryLayoutAnchor = false;
        }, System.Windows.Threading.DispatcherPriority.Loaded);
        if (BrowseSurface.GetFolderIdAtOffset(target + 4) is long restoredFolderId)
        {
            _activePhotoFolderId = restoredFolderId;
            if (string.IsNullOrEmpty(_appearance.SelectedTreePath))
                UpdateActiveFolderDisplay(restoredFolderId, updateTreeSelection: true);
        }
        if (_appearance.LastFocusedImageId is long focus &&
            GallerySelection.Find(_displayedBrowseIndex, focus) >= 0)
        {
            _gallerySelection.SetFocus(focus);
            if (_appearance.LastFocusedImageWasSoleSelection)
            {
                _selectedImageIds.Add(focus);
                ApplyGallerySelection();
            }
        }
    }

    private async void CloseSidebar_Click(object sender, RoutedEventArgs e)
    {
        if(_sidebarMode=="Tags")InvalidateTagSidebarSelection();
        bool clearedGps=LeaveGpsSidebar();
        _sidebarMode = null;
        _gpsExpanded = false;
        _appearance.GpsExpanded = false;
        ClearInfoBatchSidebar();
        _gpsFullscreen = false;
        if(!_manualReviewLayoutActive)_appearance.ActiveSidebarMode = null;
        UpdateWorkspaceLayoutPreservingGallery();
        if(!_manualReviewLayoutActive)SaveAppearance();
        if(clearedGps)await ApplyTagFilterAsync();
    }

    private async void SidebarMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        if(_manualReviewLayoutActive&&mode!="Tags")return;
        if (_sidebarMode == mode)
        {
            CloseSidebar_Click(sender, e);
            return;
        }

        await SetSidebarModeAsync(mode);
    }

    private static readonly string[] SidebarModes=["Tags","GPS","Info"];

    private async void CycleSidebar_Click(object sender,RoutedEventArgs e)
    {
        if(_manualReviewLayoutActive||_sidebarMode is null)return;
        var index=Array.IndexOf(SidebarModes,_sidebarMode);
        if(index<0)return;
        var direction=ReferenceEquals(sender,PreviousSidebarButton)?-1:1;
        await SetSidebarModeAsync(SidebarModes[(index+direction+SidebarModes.Length)%SidebarModes.Length]);
    }

    private async Task SetSidebarModeAsync(string mode)
    {
        if(_sidebarMode==mode)return;
        if(_sidebarMode=="Tags")InvalidateTagSidebarSelection();
        bool clearedGps=LeaveGpsSidebar();
        _sidebarMode = mode;
        if(mode!="Info")ClearInfoBatchSidebar();
        else if(_infoBatchTabs is not null)_infoBatchTabs.SelectedIndex=0;
        // Switching modes always opens the shared normal sidebar width.
        // Explicit GPS expand/fullscreen remains available within GPS.
        _gpsExpanded = false;
        if (!_manualReviewLayoutActive) _appearance.GpsExpanded = false;
        _gpsFullscreen = false;
        if(!_manualReviewLayoutActive)_appearance.ActiveSidebarMode = mode;
        UpdateWorkspaceLayoutPreservingGallery();
        if(!_manualReviewLayoutActive)SaveAppearance();
        if (mode == "GPS") ActivateGpsMap();
        if(clearedGps)await ApplyTagFilterAsync();
        await UpdateSidebarContentAsync();
    }

    private async Task UpdateSidebarContentAsync()
    {
        if(_sidebarMode!="Info"&&_infoSidebarIds.Length>0)ClearInfoBatchSidebar();
        if (_sidebarMode == "Tags")
        {
            await RefreshTagSidebarAsync();
            return;
        }
        if (_sidebarMode == "GPS")
        {
            await RefreshGpsMapAsync();
            return;
        }
        if (_sidebarMode == "Info")
            await RefreshInfoBatchSidebarAsync();
    }
}


