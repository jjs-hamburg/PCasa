using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class Program
{
    private static readonly Lazy<PCasaScheduler> ExclusionTestScheduler =
        new(() => new PCasaScheduler());

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--durable-pause-probe"))
            return DurablePauseFlow.Run();
        if (args.Contains("--startup-browse-probe"))
        {
            try
            {
                StartupBrowseReadSurvivesDurableP0();
                Console.WriteLine("STARTUP BROWSE PROBE PASS");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("STARTUP BROWSE PROBE FAIL: " + ex);
                return 1;
            }
        }
        if (args.Contains("--exif-probe"))
        {
            try { ExifCatalogRoundTrip(); Console.WriteLine("EXIF PROBE PASS"); return 0; }
            catch (Exception ex) { Console.Error.WriteLine("EXIF PROBE FAIL: " + ex); return 1; }
        }
        if (args.Contains("--tag-write-probe"))
        {
            try
            {
                NumericLookingKeywordsRoundTrip();
                JpegTagRoundTrip();
                JpegGpsEditRoundTrip();
                JpegUnicodeTagPreservesPixels();
                JpegTagTemporaryOutputsAreCleaned();
                ExifToolOwnedWritersTerminate();
                Console.WriteLine("TAG WRITE PROBE PASS");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("TAG WRITE PROBE FAIL: " + ex);
                return 1;
            }
        }
        var failures = new List<string>();
        Run("Video containers enter the shared catalog and their cached previews never touch originals",
            VideoCatalogAndPreviewSmoke, failures);
        Run("Image and folder rename retain stable catalog IDs and thumbnails",
            RenameFlow.Run, failures);
        Run("PSD gallery uses full merged portrait, invalidates only stale PSD tiers",
            PsdPreviewCacheRegression.Run, failures);
        Run("GPX gaps, improbable jumps and signed camera correction",
            GpxRegressionTests.GapSpeedAndClockOffset, failures);
        Run("GPX interpolation respects original track segment boundaries",
            GpxRegressionTests.SegmentBoundariesAreRespected, failures);
        Run("GPS clusters group nearby originals by kilometres, preserve every ID and work across ±180°",
            GpsGeographicClustersPreserveIdentity, failures);
        Run("One UI translation catalog switches de/en and preserves user metadata", LanguageSwitchPreservesUserMetadata, failures);
        Run("Diagnostic log rotates to three one-megabyte files and trims old oversized logs", BoundedDiagnosticsRotateAndTrim, failures);
        Run("Scheduler prioritizes queued user work", SchedulerPriorityOrdering, failures);
        Run("Metadata phase priority and isolated remote write ownership", MetadataPhaseAndRemoteIsolation, failures);
        Run("Directory discovery joins exact file package", DirectoryDiscoveryJoinsFilePackage, failures);
        Run("Recursive watcher package ownership and Alpha.207 upgrade", RecursiveWatcherPackageOwnership, failures);
        Run("Alpha.220 favorite destination migration and JPEG staging cleanup", FavoriteDestinationAndStagingUpgrade, failures);
        Run("Durable scheduler journal preserves original priority and LIFO order", DurableSchedulerPrioritySurvivesRestart, failures);
        Run("Durable package resumes saved step after process restart", DurableSchedulerCursorSurvivesRestart, failures);
        Run("Durable gallery transfer receipt survives restart and rejects changed identity", DurableGalleryTransferReceiptSurvivesRestart, failures);
        Run("Legacy gallery transfers remain held across restart until explicitly resumed",
            LegacyGalleryTransferSafetyHold, failures);
        Run("Old startup transfer probes are retired without erasing unresolved file intentions",
            LegacyTransferProbesDoNotReplayOnStartup, failures);
        Run("Deferred P0 retry frees scans and restarts at its original priority", DurableTransferRetryPreservesPriority, failures);
        Run("Offline manual NAS package reactivates on reconnect without waiting for old backoff", ManualNasReconnectOverridesDeferredDeadline, failures);
        Run("Cyclic durable retry resumes saved cursor in the same app session", DeferredManualRetryWithinSameSession, failures);
        Run("Unclassified durable failure parks one exact recipe until explicit retry", PermanentDurableFailureWaitsForExplicitRetry, failures);
        Run("Ordinary completion needs no database writer; real promotion restores its rank without blocking scheduler state", PromotionCompletionAdmission, failures);
        Run("Catalog transactions and journal share admission across repository instances; rollback releases it", SharedWriteAdmission, failures);
        Run("Schema and transfer journal initialization share catalog write admission", InitializationWriteAdmission, failures);
        Run("Session and durable admissions share manual acceptance sequence", MixedWriteAdmission, failures);
        Run("Shutdown freezes and drains accepted journal writes", ShutdownAdmissionRegression, failures);
        Run("Graceful shutdown parks a compound durable copy at its file receipt", ShutdownCompoundCopyRegression, failures);
        Run("Durable recipe admission is asynchronous and distinct from execution", AsyncRecipeAdmission, failures);
        Run("Created directory pruning uses shared admission and confirmed absence", CreatedDirectoryPruneAdmission, failures);
        Run("Missing child refresh prunes only its own directory registrations", ScopedCreatedDirectoryPrune, failures);
        Run("NAS source failure is probed once for many folders and files", OfflineSourceGateCoalescesQueries, failures);
        Run("Legacy V1 recovery migrates without losing P0 or pending image tags", LegacyTagRecoveryMigrationPreservesIntents, failures);
        Run("Recovered P0 packages resume newest-first including manual NAS scans", RecoveredManualScanPrecedesOlderTags, failures);
        Run("Repeated full folder requests promote one durable scan and resume its identity", RepeatedManualScanAdmission, failures);
        Run("Startup consolidates exact legacy scan duplicates without losing verified receipts", LegacyManualScanConsolidation, failures);
        Run("Durable packages reject non-reconstructable dynamic steps", DurablePackageRejectsDynamicSteps, failures);
        Run("Startup recovery does not duplicate a live accepted package", StartupRecoverySkipsLivePackage, failures);
        Run("External exchange ownership ends at publication, not catalog indexing", ExternalExchangeOwnership, failures);
        Run("Development pair selection is exact and external copies never block the original", DevelopmentLinkAndExternalEditBoundaries, failures);
        Run("Accepted single external result survives opening another interactive session", IndependentExternalClaim, failures);
        Run("PNG browse tiers retain alpha across legacy cache migration", PngAlphaBrowseCache, failures);
        Run("Committed gallery deltas preserve unrelated rows and place verified copies beside originals", CommittedGalleryDelta, failures);
        Run("PNG shadow eligibility and batch extension renaming preserve file semantics", Alpha246PreviewAndNames, failures);
        Run("Paused folder move cancellation releases only its own receipts and preserves files", CancelFolderMoveRegression, failures);
        Run("Live native and WPF previews do not lock mutable originals", OriginalPreviewReleasesFile, failures);
        Run("Portable XMP relations preserve tags and unrelated relations", PortableXmpRoundTrip, failures);
        Run("Portable RAW hash relations reach a second catalog through the normal scan", PortableRelationsSecondCatalog, failures);
        Run("Scheduler cancels stale source work", SchedulerRejectsStaleGeneration, failures);
        Run("Scheduler coalesces duplicate pending work", SchedulerCoalescesPendingWork, failures);
        Run("Running scan identity and rank survive a legitimate interruption without ping-pong", SchedulerStableScanIdentityAndRank, failures);
        Run("Only strictly higher accepted producer work may request a handoff", SchedulerProducerHandoffRank, failures);
        Run("Canceled queued P0 cannot preempt an active inventory", SchedulerCanceledAdmissionDoesNotPreempt, failures);
        Run("Scheduler cancels queued work on shutdown", SchedulerShutdownCancelsQueuedWork, failures);
        Run("Scheduler does not merge canceled queued work", SchedulerReplacesCanceledPendingWork, failures);
        Run("Scheduler rejects source invalidated during execution", SchedulerRejectsMidFlightInvalidation, failures);
        Run("Running background job yields to user work and resumes", SchedulerYieldsToUserAndResumes, failures);
        Run("P4 catalog verify yields to every nonidle task and resumes after work", SchedulerIdleVerifyOnlyWhenOtherWorkFinished, failures);
        Run("Native drag interrupts background only through the central controller", NativeDragYieldIsControllerOwned, failures);
        Run("Deferred NAS P0 does not block reachable idle verification", DeferredP0AllowsP4Admission, failures);
        Run("First virtual export creates a verified missing destination", FirstVirtualExportDestination, failures);
        Run("Newly deferred NAS P0 does not interrupt running verification", DeferredP0DoesNotPreemptP4, failures);
        Run("Manual P0 package may await nested read while older P0 is queued", NestedPackageCatalogReadDoesNotDeadlockLifo, failures);
        Run("Preempted manual scan waits for requested file mutation then resumes", ManualMutationOvertakesYieldingManualScan, failures);
        Run("Foreground contact waiter inherits queued background commit priority", ContactCommitPriorityInheritance, failures);
        Run("Newest manual package runs first, older packages resume at their saved step", DynamicPackagesResumeLifo, failures);
        Run("Newer manual source probes hold older manual package resumption", NewerManualProbeSuspendsOlderPackage, failures);
        Run("Canceled scanner resumes enumeration instead of starting again", ScannerCheckpointRetainsEnumeration, failures);
        Run("Durable first-import checkpoints survive restart without unsafe pruning", DurableInitialImportRestartSafe, failures);
        Run("Restart resumes within unfinished directory after last committed image", DurableFileCursorRestartSafe, failures);
        Run("Unreadable photo is catalogued; cursor advances and no automatic re-scan is scheduled", SkippedImageAdvancesDurableCursor, failures);
        Run("All ordinary scans resume inside a directory after a process restart",
            RegularScanRestartSafe, failures);
        Run("Manual scans retain a first-pass cursor per directory across separate jobs while background checks changes",
            FirstPassDirectorySurvivesJobs, failures);
        Run("First import continues at the saved pending directory after deleting the job",
            ImportFrontierSurvivesIndependentJobs, failures);
        Run("Catalog-owned import reconciles changed and missing files across job identities",
            CatalogOwnedDirectoryReconciliation, failures);
        Run("Database maintenance drains catalog work without enqueuing a job",
            DatabaseMaintenancePauseDrainsCatalogWork, failures);
        Run("Gallery presentation does not yield or block a catalog job",
            GalleryPresentationDoesNotCompeteWithCatalogJobs, failures);
        Run("Changed monitoring invalidates old scan without implicit restart", SourceChangeRejectsOldScanCheckpoint, failures);
        Run("Yield while waiting for image lock does not count same file twice", ScannerYieldBeforeSourceLockDoesNotDoubleCount, failures);
        Run("Newer scans preserve older checkpoints without stale pruning", ScanEpochSupersessionRetainsCursor, failures);
        Run("Canceled source-lock waiter releases its scheduler lane", SourceLockWaitCanYield, failures);
        Run("Two-endpoint source locks serialize opposite transfers", PairedSourceLocksAreOrdered, failures);
        Run("Interactive work starts while noninterruptible background blocks", SchedulerInteractiveWaitsForSafeBoundary, failures);
        Run("Visible originals and Explorer enumeration survive blocked durable P0",
            ForegroundUiReadsIgnoreSchedulerBlock, failures);
        Run("Viewer work does not wait for blocked catalog", SchedulerViewerReadIsIndependent, failures);
        Run("Catalog reads do not wait behind blocked background scans", SchedulerCatalogReadIsIndependent, failures);
        Run("Startup browse projection is visible beside blocked or deferred durable P0 without admitting P4",
            StartupBrowseReadSurvivesDurableP0, failures);
        Run("User scan can start despite uninterruptible background I/O", SchedulerManualScanWaitsForSafeBoundary, failures);
        Run("Explicit manual scan waits for initial import safe boundary", SchedulerManualWaitsForInitialImportBoundary, failures);
        Run("Running durable first import yields to manual Tag P0 and resumes", InitialImportYieldsToManualTag, failures);
        Run("Scheduler announces a running manual write before any file callback", SchedulerPublishesRunningManualState, failures);
        Run("Manual and interactive source probes bypass blocked background probes", SchedulerManualBypassesBlockedSourceProbe, failures);
        Run("Read-only folder-tree probe does not stop durable background image import", ReadOnlyFolderProjectionNeverBlocksInitialImport, failures);
        Run("Canceled all-folders toggle immediately retires queued scheduler probe", CanceledAllFoldersScopeRetiresQueuedProbe, failures);
        Run("Manual folder creation preempts and safely resumes network scan", SchedulerManualFolderCreateYieldsScan, failures);
        Run("Canceled queued thumbnail page is re-requestable", CanceledQueuedThumbnailPageCanBeReloaded, failures);
        Run("Root removal proceeds despite noninterruptible scan work", FolderRemovalWaitsForSafeBoundary, failures);
        Run("Source locks serialize one photo without globally blocking other photos", SourceFileLocksAreScoped, failures);
        Run("Running user work yields to interactive work", SchedulerInteractivePreemptsUserWork, failures);
        Run("A yielding catalog owner finishes its dependent catalog step before another owner", SchedulerNestedCatalogStepSharesOwner, failures);
        Run("Enqueue does not synchronously check source validity on UI thread", SchedulerEnqueueDoesNotProbeSource, failures);
        Run("Rename reconciles the catalog", RenameMustReconcile, failures);
        Run("Failed image decoding does not block safe rename pruning", DecodeFailureStillReconcilesKnownMissingPaths, failures);
        Run("Excluded subtree has no catalog or gallery entries", ExcludedSubtreeIsRemoved, failures);
        Run("Re-inclusion after atomic exclusion restores original catalog through scan", ReincludeAfterExclusionRestoresCatalogOnScan, failures);
        Run("Nested folder inclusion preserves catalog and scanner traversal",
            NestedFolderRulesPreserveIncludedImages, failures);
        Run("Source generation survives remove and re-add", SourceGenerationSurvivesReAdd, failures);
        Run("User-added empty root is immediately persisted and resumes initial import after restart", NewlyAddedFolderInitialImportSurvivesRestart, failures);
        Run("Folder manager changes are atomic on OK with no staged side effects", FolderManagerSelectionCommitsAtomically, failures);
        Run("Narrowing any monitored root preserves covered photo IDs, thumbnails and tags",
            ManagerRootNarrowingPreservesCatalog, failures);
        Run("Changed exclusion advances source generation", ExclusionAdvancesGeneration, failures);
        Run("Nested monitored root owns exclusion decision", NestedMonitoredRootOwnsExclusion, failures);
        Run("Structural scan resolves registered scopes and aggregates actual verification", StructuralScanScopes, failures);
        Run("Old exclusion cleanup cannot delete newer same-path exclusion", OldExclusionGenerationDoesNotPrune, failures);
        Run("Watcher delete defers cache compaction", WatcherDeletionDefersCacheMaintenance, failures);
        Run("Compacted pack file names are never reused", CompactedPackNamesAreNeverReused, failures);
        Run("Cache compaction yields to manual deletion and retains later requests", MaintenanceCompactionDoesNotBlockManualDeletion, failures);
        Run("Pack append during compaction retains newly indexed bytes", ConcurrentAppendDuringCompactionKeepsBothImages, failures);
        Run("Scan reconciliation defers physical cache compaction", ScanReconciliationDefersCacheMaintenance, failures);
        Run("Manual removal passes slow scan preparation without stale commit", ManualRemovalOvertakesScanReconciliationPreparation, failures);
        Run("Stale scan batch rolls back", StaleScanBatchRollsBack, failures);
        Run("Stale scan cleanup preserves images", StaleScanCleanupPreservesImages, failures);
        Run("Older background scan cannot prune a newer manual scan", OldBackgroundScanDoesNotPruneManualResults, failures);
        Run("Stale watcher delete cannot overwrite newer folder decision", StaleWatcherDeleteIsRejected, failures);
        Run("Stale cache writer cannot overwrite a newer image version", StaleCacheWriteDoesNotReplaceCurrent, failures);
        Run("Stale cache completion cannot clear a newer repair job", StaleCacheCompletionPreservesRepairJob, failures);
        Run("Source change in final scan progress rejects stale pruning", StaleScanFinalProgressRejectsPruning, failures);

        Run("Missing thumbnail tier is scheduled for repair", MissingThumbnailIsRepaired, failures);
        Run("Externally deleted image is pruned", DeletedFileIsPruned, failures);
        Run("Deletion-only scan signals gallery refresh", DeletionOnlyScanMarksCatalogChanged, failures);
        Run("Catalog-backed selection drops deleted photos but retains uncached photos", SelectionUsesCatalogNotThumbs, failures);
        Run("Unavailable root never deletes catalog", UnavailableRootKeepsCatalog, failures);
        Run("Missing thumbnail tier is rebuilt", MissingThumbnailCanRebuild, failures);
        Run("Repeated browse index keeps decoded thumbnail pages", IdenticalIndexRetainsPage, failures);
        Run("Manual thumbnail rebuild updates one image without evicting its neighbors", TargetedThumbnailRebuildRetainsNeighbor, failures);
        Run("New discoveries import before inventory completion; same-stamp replacement rebuilds content", ImmediateInventoryAndFingerprint, failures);
        Run("Image edit publication preserves tags, face identity and analysis revision", ImageEditPreservesAnnotations, failures);
        Run("External tag discovery is additive and isolated from image publication", ExternalTagsAreAdditive, failures);
        Run("Unified refresh streams changed and new files at root and child scope", UnifiedDirectoryRefresh, failures);
        Run("Large unchanged directory never enters source processing", LargeUnchangedDirectoryDifference, failures);
        Run("Combined directory inventory streams files and child directories", CombinedDirectoryInventory, failures);
        Run("Network image snapshot hashes once and retains original EXIF identity", ScanSourceSnapshotRegression, failures);
        Run("Streaming refresh persists completed directory receipts", DurableStreamingRefresh, failures);
        Run("Per-folder gallery sorting preserves tree order for all six sort fields", PerFolderSortAllFields, failures);
        Run("Gallery sorting reads EXIF capture date, file dates, size and original dimensions from one index", GallerySortUsesCatalogMetadata, failures);
        Run("External Topaz result supports an in-workspace crop before explicit Save without touching original",
            ExternalWorkspaceEditKeepsOriginalAndScope, failures);
        Run("Moved images reuse their decoded pixels without blanking unrelated folders", ChangedIndexRetainsUnmodifiedImages, failures);
        Run("Targeted image lookup and folder counts match full catalog", SingleImageCatalogProjectionMatchesFullIndex, failures);
        Run("Exclusion service removes and re-includes folder", ExclusionServiceRoundTrip, failures);
        Run("Exclusion and catalog removal rollback atomically", ExclusionCommitRollback, failures);
        Run("Restart repairs legacy split-phase exclusions", LegacyExclusionRecovery, failures);
        Run("Canceled scan preserves catalog", CanceledScanPreservesCatalog, failures);
        Run("Cancellation in final progress cannot prune catalog", FinalProgressCancellationPreservesCatalog, failures);
        Run("Source disappearing after enumeration never deletes catalog", SourceLossAfterEnumerationPreservesCatalog, failures);
        Run("Repeated folder monitor disconnect and reconnect preserves catalog", RepeatedMonitorReconnectPreservesCatalog, failures);
        Run("Faulted file watcher is rebuilt after an Error event", FaultedWatcherIsRebuilt, failures);
        Run("Individual watcher file events never scan their entire parent", WatcherFileEventsStayTargeted, failures);
        Run("Automatic package batch discard is atomic and respects the catalog write gate", AutomaticPackageBatchDiscardRegression, failures);
        Run("Automatic admission rejects only obsolete watcher notices", AutomaticAdmissionRegression, failures);
        Run("Folder copies report only verified file progress and replay safely", FolderCopyProgressRegression, failures);
        Run("Progressive folder copy publishes an owned empty root and only complete files", ProgressiveFolderCopyRegression, failures);
        Run("Verified move retires only the published file and preserves interrupted sources", VerifiedSingleMoveRegression, failures);
        Run("Move verification reports closed files and resumes partial cleanup safely", FolderMoveVerificationProgress, failures);
        Run("Removed copy target retires its exact receipt, never an existing or unreachable target", RemovedCopyTargetRegression, failures);
        Run("Direct folder creation protects collisions and recovers legacy copy stages", CopyConsolidationRegression.DirectCreation, failures);
        Run("Late watcher notices cannot recreate a retired root's queue", CopyConsolidationRegression.RetiredWatcherAdmission, failures);
        Run("Failed copy remains actionable after scheduler restart and retries same identity", CopyConsolidationRegression.FailureProjection, failures);
        Run("Physical folder deletion retires catalog and path state without excluding recreation", PhysicalFolderDeleteRecreationRegression, failures);
        Run("Legacy physical deletion repair requires exact completed receipt and preserves newer exclusions", LegacyPhysicalDeleteRepairRegression, failures);
        Run("Sharing violations are deferred and retried with the same durable identity", FileLockRetryRegression, failures);
        Run("Image save/delete/rename dependencies preserve file order without blocking unrelated work", ImageFileDependencyRegression, failures);
        Run("Automatic deferred identities do not immediately become runnable", AutomaticRetryReadinessRegression, failures);
        Run("Missing directories and their descendants require reachable ancestor evidence", SourcePresenceWithinRootRegression, failures);
        Run("GPS bad-file attempts are durable, bounded and resolvable", GpsWriteFailuresSurviveRestart, failures);
        Run("New tag edit supersedes old errors and discard restores source projection", TagWriteFailureSupersededAndDiscarded, failures);
        Run("Canceled reconciliation never commits deletions", CanceledReconciliationPreservesCatalog, failures);
        Run("Partial folder scan preserves siblings", PartialScanPreservesSibling, failures);
        Run("Nonrecursive scan preserves unseen descendants", NonrecursiveScanPreservesDescendants, failures);
        Run("Renamed directory reconciles entire subtree", RenamedDirectoryReconciles, failures);
        Run("Scan respects excluded subtree", ExcludedSubtreeNeverReappears, failures);
        Run("Modified source refreshes browse cache", ModifiedSourceRefreshesCache, failures);
        Run("Repeated reconciliation is idempotent", RepeatedReconciliationIsIdempotent, failures);
        Run("JPEG tag write and removal persist in original", JpegTagRoundTrip, failures);
        Run("Overlapping Tag packages merge latest revision and clear folder pending marker", StaleTagRevisionDoesNotLeavePendingMarker, failures);
        Run("Catalog cleanup has indexed pack and root lookups", CatalogCleanupIndexesExist, failures);
        Run("Unicode JPEG keyword leaves pixels untouched", JpegUnicodeTagPreservesPixels, failures);
        Run("EXIF fields survive tag write and removal", JpegExifFieldsSurviveTags, failures);
        Run("Filename capture date changes only native metadata and retains the catalog thumbnail", CaptureDateFromFilenameRoundTrip, failures);
        Run("Partial capture dates round trip through XMP without inventing timestamps", PartialCaptureDates, failures);
        Run("Structural ExifTool errors are not transient failures", () =>
        {
            if (!ExifToolKeywordWriter.IsStructuralFailure("Error: Truncated ExifIFD directory - file.jpg") ||
                !ExifToolKeywordWriter.IsStructuralFailure("Error: Bad format (65535) for IFD0 entry 8") ||
                ExifToolKeywordWriter.IsStructuralFailure("Error: Error renaming temporary file"))
                throw new Exception("Native structural error classification failed.");
        }, failures);
        Run("Gallery quarter turns compose with every EXIF orientation", () =>
        {
            for (int orientation = 1; orientation <= 8; orientation++)
            {
                var right = ExifOrientation.RotateQuarterTurns(orientation, 1);
                if (ExifOrientation.RotateQuarterTurns(right, -1) != orientation ||
                    ExifOrientation.RotateQuarterTurns(orientation, 4) != orientation)
                    throw new Exception("Quarter turns did not cancel.");
            }
            if (ExifOrientation.RotateQuarterTurns(1, 1) != 6 ||
                ExifOrientation.RotateQuarterTurns(1, -1) != 8 ||
                ExifOrientation.RotateQuarterTurns(2, 1) != 7)
                throw new Exception("EXIF rotation direction is incorrect.");
        }, failures);
        Run("JPEG gallery rotation preserves compressed picture and EXIF dates", GalleryRotationPreservesBytes, failures);
        Run("External metadata transfer preserves rendered EXIF/XMP orientation and dimensions", ExternalResultGeometryPreserved, failures);
        Run("Edited candidate discards foreign EXIF and XMP in JPEG and transparent PNG, including C2PA JUMBF", EditedCandidateMetadataReplaced, failures);
        Run("JPEG EXIF orientation 6/8 is honored by viewer without altering original", JpegExifOrientationViewer, failures);
        Run("Viewer uses decoded EXIF axes at original pixel size", ViewerDecodedGeometry, failures);
        Run("RAW preview applies container orientation exactly once", RawPreviewOrientation, failures);
        Run("Edge-aware luminance/chroma denoise and unsharp mask preserve real edges, alpha and preview parity",
            SpatialToneQualityTests.Run, failures);
        Run("Scanner exposes committed image folders before scan completion", ScannerPublishesFoldersIncrementally, failures);
        Run("Scan progress previews come from committed local thumbnails, never NAS originals", ScanProgressUsesLocalThumbnails, failures);
        Run("RAW camera extensions participate in the existing scan pipeline", RawFormatsRecognized, failures);
        Run("Tag edit draft preserves independent images and counts across selections", MultiImageTagDraftStaysAcrossSelections, failures);
        Run("Per-image tag batch records one atomic local intent transaction", PerImageTagBatchCommitsAtomically, failures);
        Run("EXIF catalog stores complete tags and GPS with no cache rebuild on backfill", ExifCatalogRoundTrip, failures);
        Run("RAW GPS assignment persists through EXIF refresh without touching RAW bytes",
            RawGpsCatalogOverridePreservesSource, failures);
        Run("GPS edit writes originals, verifies metadata and never creates sidecars", JpegGpsEditRoundTrip, failures);
        Run("PNG GPS and relocation preserve native pixels and proven EXIF identity", GpsPngAndRelocation, failures);
        Run("JPEG tag prototype adds, removes and preserves original image bytes", JpegTagRewritePrototypeRoundTrip, failures);
        Run("User JPEG benchmark checks Tags and GPS together and cleans test copies",
            JpegTagBenchmarkCreatesOnlyVerifiedCopies, failures);
        Run("JPEG prototype adds/removes Tags and GPS while preserving EXIF and compressed pixels",
            JpegTagAndGpsPrototypeRoundTrip, failures);
        Run("Optimized original JPEG Tag and GPS writes atomically replace only verified JPEGs",
            JpegOriginalWriterRoundTrip, failures);
        Run("PNG with JPEG suffix retains actual image data during metadata writes",
            DisguisedPngMetadataRoundTrip, failures);
        Run("Naming two faces on one image preserves both face identities and all cached tiers",
            SequentialFaceNamingKeepsThumbnails, failures);
        Run("Explicit multiple face IDs in one photo and BMP decoder repair", SamePhotoFacesAndBmpRepair, failures);
        Run("MPF dual-image JPEG staging retains second picture, offset and HDR payload during Tag/GPS edits",
            MpfStagedWriterPreservesBothImages, failures);
        Run("MPF reconstruction changes only two proven index fields and refuses ambiguity",
            MpfIndexRepairRegression, failures);
        Run("Existing JPEG orientation is patched without rebuilding damaged EXIF", ExistingOrientationPatchRegression, failures);
        Run("Asynchronous journal admission preserves submission order", OrderedAsyncAdmissionRegression, failures);
        Run("Original write policy parks verified integrity failures without repeating native edits", OriginalWriteFailurePolicyRegression, failures);
        Run("Common EXIF publication rejects stale imported and edited revisions", SharedExifPublicationRegression, failures);
        Run("Adaptive Tag/GPS timeouts track real throughput per source without probes",
            AdaptiveMetadataWriteTimeoutIsolatedAndBounded, failures);
        Run("Explorer gallery selection: ctrl, shift range and live review Ctrl+A", GalleryExplorerSelection, failures);
        Run("Shared source revision policy distinguishes local, legacy and network stamps", ()=>
        {
            if(!SourceRevisionPolicy.Matches(true,12,34,56,12,34,78)||
               SourceRevisionPolicy.Matches(false,12,34,56,12,34,78)||
               !SourceRevisionPolicy.Matches(false,12,34,null,12,34,78)||
               SourceRevisionPolicy.Matches(false,12,34,null,12,34,78,requireKnownCreation:true)||
               SourceRevisionPolicy.Matches(true,12,34,56,13,34,56)||
               SourceRevisionPolicy.Matches(true,12,34,56,12,35,56))
                throw new Exception("Source revision comparison changed the inventory contract.");
        }, failures);
        Run("Gallery identity survives sidebar width change", GalleryAnchorSurvivesWidthChange, failures);
        Run("Thumbnail resizing retains image anchor across folder boundaries", ResizeThumbnailPreservesImageAnchor, failures);
        Run("Thumbnail spacing preview and cancel retain current image", SpacingPreviewRetainsImageAnchor, failures);
        Run("Collapsing unrelated photo folder retains visible photo", CollapsedFolderKeepsVisibleImage, failures);
        Run("Hidden folder gap requests only visible thumbnail intervals", HiddenGalleryGapStaysSparse, failures);
        Run("Navigating a hidden folder expands its real tree ancestors", SelectedFolderExpandsTreeAncestors, failures);
        Run("Tag search saves original folder focus only once", TagSearchRetainsOriginalNavigation, failures);
        Run("Tag filter round trip restores image and selection", TagSearchGalleryRoundTrip, failures);
        Run("Old sidebar results cannot overwrite multi-selection or newer view", SidebarAsyncResultsRespectRequest, failures);
        Run("Older asynchronous gallery refresh cannot overwrite newer result", AsyncGalleryRefreshLatestWins, failures);
        Run("500000-image gallery reaches last photo", LargeGalleryLastImageReachable, failures);
        Run("Multiple selected images synchronize tag index", MultiImageTagSearchStaysConsistent, failures);
        Run("Comma/semicolon Tag queries require every distinct keyword", MultiTagAndSearchRequiresAllTags, failures);
        Run("Concurrent scan and exclusion never repopulate deleted catalog", ConcurrentExclusionScan, failures);
        Run("Monitored folder detaches catalog before physical cache cleanup", FolderRemovalDefersPhysicalCleanup, failures);
        Run("Successful recursive scan clears obsolete nested failures", RecursiveScanResolvesOldFolderErrors, failures);
        Run("New watcher work survives an in-progress scan", PendingScanWorkSurvivesCompletion, failures);
        Run("Folder activity propagates upward only and green checks require verified scans",
            FolderStatusDistinguishesVerifiedAndRunning, failures);
        Run("Database backup/restore remaps selected roots, discards jobs, preserves cached bytes and safely resets",
            DatabaseMaintenanceRoundTrip, failures);
        if (ExclusionTestScheduler.IsValueCreated)
            ExclusionTestScheduler.Value.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"RESULT: catalog regression suite complete, {failures.Count} failed");
        return failures.Count == 0 ? 0 : 1;
    }

    private static void DatabaseMaintenanceRoundTrip()
    {
        var folder = Path.Combine(Path.GetTempPath(),
            "PCasa-DatabaseMaintenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var data = Path.Combine(folder, "data");
            var first = Path.Combine(folder, "PhotosA");
            var second = Path.Combine(folder, "PhotosB");
            var remapped = Path.Combine(folder, "AfterRestore");
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            Directory.CreateDirectory(remapped);
            Directory.CreateDirectory(data);
            var original = Path.Combine(first, "photo.jpg");
            File.WriteAllBytes(original, [1, 3, 5, 7]); // never touched by PCasa maintenance
            var cacheDir = Path.Combine(data, "thumbnails");
            var packs = Path.Combine(data, "browse-cache");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(packs);
            // Real thumbnails are nested in hash buckets, not flat files.
            var bucket = Path.Combine(cacheDir, "81");
            Directory.CreateDirectory(bucket);
            var restoredThumb = Path.Combine(bucket,
                "812d6849ba08937c49fbb96406d00410dd465e6dc387b2bf85c01d4599abcdef.jpg");
            File.WriteAllBytes(restoredThumb, [2, 4, 6]);
            File.WriteAllBytes(Path.Combine(packs, "pack.bin"), [5, 4, 3, 2, 9, 8, 7]);
            File.WriteAllText(Path.Combine(data, "appearance.json"), "KEEP-SETTINGS");

            var catalog = new LocalDatabase(Path.Combine(data, "pcasa.db"));
            catalog.Initialize();
            var roots = new FolderRepository(catalog);
            roots.Add(first);
            roots.Add(second);
            var a = roots.GetAll().Single(x => string.Equals(
                x.LocalPath, first, StringComparison.OrdinalIgnoreCase));
            var b = roots.GetAll().Single(x => string.Equals(
                x.LocalPath, second, StringComparison.OrdinalIgnoreCase));
            using (var connection = catalog.OpenConnection())
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO photo_folders(monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                    VALUES($root,$local,$canonical,'PhotosA','2026-11-04T00:00:00Z');
                    INSERT INTO images(folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                        modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    VALUES($root,(SELECT id FROM photo_folders WHERE monitored_folder_id=$root),
                        $image,$image,'photo.jpg','.jpg',4,12345,1,1,$thumb,'2026-11-04T00:00:00Z');
                    INSERT INTO pending_tag_edits(image_id,tag,desired_present,revision,updated_utc)
                    VALUES((SELECT id FROM images),'unfinished',1,1,'2026-11-04T00:00:00Z');
                    INSERT INTO original_write_failures(kind,image_id,package_key,file_path,attempts,last_error,last_attempt_utc)
                    VALUES('tags',(SELECT id FROM images),'old-job',$image,1,'offline','2026-11-04T00:00:00Z');
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    SELECT id,'KeepMe',12345 FROM images;
                    INSERT INTO face_analysis(image_id,model_key,pixel_fingerprint,completed_utc)
                    SELECT id,'test',X'010203','2026-11-04T00:00:00Z' FROM images;
                    INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                    SELECT id,128,'pack.bin',0,4,1,1,12345 FROM images;
                    """;
                cmd.Parameters.AddWithValue("$root", a.Id);
                cmd.Parameters.AddWithValue("$local", first);
                cmd.Parameters.AddWithValue("$canonical", a.CanonicalPath);
                cmd.Parameters.AddWithValue("$image", original);
                cmd.Parameters.AddWithValue("$thumb", restoredThumb);
                cmd.ExecuteNonQuery();
            }

            // Excluded roots must not leave image records or private cached bytes in the restored profile.
            var excludedThumb = Path.Combine(cacheDir, "excluded.jpg");
            File.WriteAllBytes(excludedThumb, [9, 8, 7, 6]);
            using (var connection = catalog.OpenConnection())
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO photo_folders(monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                    VALUES($root,$local,$canonical,'PhotosB','2026-11-04T00:00:00Z');
                    INSERT INTO images(folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                        modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    VALUES($root,(SELECT id FROM photo_folders WHERE monitored_folder_id=$root),
                        $image,$image,'excluded.jpg','.jpg',4,12345,1,1,$thumb,'2026-11-04T00:00:00Z');
                    INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                    SELECT id,'ExcludedTag',12345 FROM images WHERE folder_id=$root;
                    INSERT INTO thumbnail_entries(image_id,tier,pack_file,byte_offset,byte_length,pixel_width,pixel_height,source_modified_utc_ticks)
                    SELECT id,128,'pack.bin',4,3,1,1,12345 FROM images WHERE folder_id=$root;
                    """;
                cmd.Parameters.AddWithValue("$root", b.Id);
                cmd.Parameters.AddWithValue("$local", second);
                cmd.Parameters.AddWithValue("$canonical", b.CanonicalPath);
                cmd.Parameters.AddWithValue("$image", Path.Combine(second, "excluded.jpg"));
                cmd.Parameters.AddWithValue("$thumb", excludedThumb);
                cmd.ExecuteNonQuery();
            }

            // The previous restore build already stored flattened paths in
            // real user catalogs. Folder previews must recover such paths
            // immediately, without asking the user to restore again.
            var flattened = Path.Combine(cacheDir, Path.GetFileName(restoredThumb));
            if (!string.Equals(ThumbnailCache.ResolveExistingLocalPath(
                    flattened, cacheDir), restoredThumb,
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Existing flattened folder thumbnail path was not recoverable.");
            if (ThumbnailCache.ResolveExistingLocalPath(
                    Path.Combine(cacheDir, "invalid.jpg"), cacheDir) is not null)
                throw new Exception("Invalid thumbnail path unexpectedly resolved.");

            var work = new DatabaseMaintenance(data);
            // A backup taken under another Windows profile must retain the
            // bucket suffix; never flatten to the hash filename.
            var oldProfile = Path.Combine(@"C:\\Users\\OtherUser\\AppData\\Local\\PCasa",
                "thumbnails", "81", Path.GetFileName(restoredThumb));
            if (!string.Equals(DatabaseMaintenance.RehomeThumbnailPath(
                    oldProfile, cacheDir), restoredThumb,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(DatabaseMaintenance.RehomeThumbnailPath(
                    Path.Combine(@"C:\\Legacy\\thumbnails", "saved.jpg"), cacheDir),
                    Path.Combine(cacheDir, "saved.jpg"),
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Restored thumbnail path lost directory hierarchy.");
            var archive = Path.Combine(folder, "backup.pcasa.zip");
            var progressEvents = new List<DatabaseBackupProgress>();
            work.Backup(archive, new InlineProgress<DatabaseBackupProgress>(
                value => progressEvents.Add(value)));
            if (progressEvents.Count < 3 ||
                !progressEvents.Any(x => x.Phase == "SQLite-Sicherung erstellen") ||
                !progressEvents.Any(x => x.Phase == "Datenbank archivieren") ||
                !progressEvents.Any(x => x.Phase == "Vorschaudaten archivieren") ||
                !progressEvents.Any(x => x.Phase == "Sicherungsarchiv prüfen") ||
                progressEvents[^1].Phase != "Sicherung abgeschlossen" ||
                progressEvents[^1].TotalBytes <= 0 ||
                progressEvents[^1].ProcessedBytes != progressEvents[^1].TotalBytes)
                throw new Exception("Backup does not publish real staged byte/file progress.");
            var listed = work.InspectBackup(archive);
            if (listed.Count != 2)
                throw new Exception("Backup did not retain both monitored roots.");
            if (!File.Exists(archive) || new FileInfo(archive).Length < 100)
                throw new Exception("Backup archive was not published.");

            // A contradictory mapping must be rejected BEFORE replacing the
            // active database, including when two roots resolve to one path.
            var collision = listed.Select(x => new DatabaseMaintenance.FolderChoice(
                x.Id, x.LocalPath, x.CanonicalPath, remapped, true)).ToArray();
            var rejected = false;
            try { work.Restore(archive, collision); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected || work.ReadSummary().Roots != 2)
                throw new Exception("Invalid remapping modified the live catalog.");

            var choices = listed.Select(x => new DatabaseMaintenance.FolderChoice(
                x.Id, x.LocalPath, x.CanonicalPath,
                x.Id == a.Id ? remapped : x.LocalPath,
                x.Id == a.Id)).ToArray();
            work.Reset(); // empty destination for archive-only remapping
            var restoreProgress = new List<DatabaseMaintenanceOperationProgress>();
            work.Restore(archive, choices,
                new InlineProgress<DatabaseMaintenanceOperationProgress>(
                    value => restoreProgress.Add(value)));
            if (!restoreProgress.Any(x =>
                    x.Phase == "Datenbank und Vorschaudaten entpacken" &&
                    x.Total > 0 && x.Completed == x.Total) ||
                !restoreProgress.Any(x =>
                    x.Phase == "Datenbank und Cache sicher austauschen") ||
                restoreProgress[^1].Phase != "Wiederherstellung abgeschlossen")
                throw new Exception("Restore did not report actual staged extraction and publication.");
            var summary = work.ReadSummary();
            if (summary.Images != 1 || summary.Roots != 1 ||
                summary.OpenWrites != 0 || summary.OpenTasks != 0)
                throw new Exception("Restore lost indexed photos or retained pending work.");

            using (var restored = catalog.OpenConnection())
            using (var query = restored.CreateCommand())
            {
                query.CommandText =
                    "SELECT local_path,canonical_path,modified_utc_ticks,thumbnail_path FROM images LIMIT 1;";
                using var reader = query.ExecuteReader();
                if (!reader.Read() ||
                    !string.Equals(reader.GetString(0),
                        Path.Combine(remapped, "photo.jpg"),
                        StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(reader.GetString(1),
                        Path.Combine(remapped, "photo.jpg"),
                        StringComparison.OrdinalIgnoreCase) ||
                    reader.GetInt64(2) != 0 ||
                    !string.Equals(reader.GetString(3),
                        restoredThumb,
                        StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(reader.GetString(3)))
                    throw new Exception("Path remap or deferred metadata refresh was incorrect.");
            }
            if (File.Exists(excludedThumb)) throw new Exception("Excluded root preview was restored.");
            if (!File.ReadAllBytes(restoredThumb)
                    .SequenceEqual(new byte[] { 2, 4, 6 }) ||
                File.Exists(Path.Combine(packs, "pack.bin")) ||
                !File.ReadAllBytes(Directory.GetFiles(packs, "compact-*.pack").Single())
                    .SequenceEqual(new byte[] { 5, 4, 3, 2 }) ||
                !File.ReadAllBytes(original).SequenceEqual(new byte[] { 1, 3, 5, 7 }))
                throw new Exception("Restore changed original image or damaged cached bytes.");

            // Change the central-directory CRC without changing compressed
            // data. .NET 10's default extractor would accept those bytes.
            var damagedCache = Path.Combine(folder, "damaged-cache.pcasa.zip");
            var damagedCatalog = Path.Combine(folder, "damaged-catalog.pcasa.zip");
            var unsupportedCache = Path.Combine(folder, "unsupported-cache.pcasa.zip");
            void DamageEntry(string target, string name, bool unsupported = false)
            {
                var bytes = File.ReadAllBytes(archive);
                for (int i = 0; i + 46 < bytes.Length; i++)
                {
                    if (bytes[i] != 0x50 || bytes[i + 1] != 0x4b ||
                        bytes[i + 2] != 1 || bytes[i + 3] != 2) continue;
                    int nameLength = bytes[i + 28] | bytes[i + 29] << 8;
                    if (i + 46 + nameLength > bytes.Length ||
                        System.Text.Encoding.UTF8.GetString(bytes, i + 46, nameLength) != name)
                        continue;
                    if (unsupported)
                    {
                        bytes[i + 10] = 99;
                        bytes[i + 11] = 0;
                    }
                    else bytes[i + 16] ^= 0x80;
                    File.WriteAllBytes(target, bytes);
                    return;
                }
                throw new Exception("Test ZIP entry not found: " + name);
            }
            DamageEntry(damagedCache, "browse-cache/pack.bin");
            DamageEntry(unsupportedCache, "browse-cache/pack.bin", unsupported: true);
            DamageEntry(damagedCatalog, "pcasa.db");
            foreach (var corrupt in new[] { damagedCache, unsupportedCache, damagedCatalog })
            {
                var entryName = corrupt == damagedCatalog ? "pcasa.db" : "browse-cache/pack.bin";
                var rejectedEntry = false;
                try { work.Restore(corrupt, choices, rebuildDamagedPreviews: corrupt == damagedCatalog); }
                catch (InvalidDataException ex) { rejectedEntry = ex.Message.Contains(entryName); }
                if (!rejectedEntry || work.ReadSummary().Images != 1 ||
                    !File.Exists(restoredThumb) || Directory.GetFiles(packs, "compact-*.pack").Length != 1)
                    throw new Exception("Corrupt ZIP entry modified live catalog or lacked diagnostics.");
            }
            if (!work.Restore(unsupportedCache, choices, rebuildDamagedPreviews: true))
                throw new Exception("Approved cache-only rescue was not reported.");
            using (var rescued = catalog.OpenConnection())
            using (var query = rescued.CreateCommand())
            {
                query.CommandText = """
                    SELECT (SELECT COUNT(*) FROM image_tags WHERE keywords='KeepMe')
                        + (SELECT COUNT(*) FROM face_analysis)
                        + (SELECT COUNT(*) FROM images WHERE thumbnail_path='')
                        - (SELECT COUNT(*) FROM thumbnail_entries);
                    """;
                if (Convert.ToInt64(query.ExecuteScalar()) != 3 ||
                    work.ReadSummary().CacheBytes != 0 ||
                    !File.ReadAllBytes(original).SequenceEqual(new byte[] { 1, 3, 5, 7 }))
                    throw new Exception("Preview rescue lost catalog metadata or retained invalid cache.");
            }

            var optimizeProgress = new List<DatabaseMaintenanceOperationProgress>();
            var optimization=work.Optimize(new InlineProgress<DatabaseMaintenanceOperationProgress>(
                value => optimizeProgress.Add(value)));
            if(optimization.DatabaseBefore<=0||optimization.DatabaseAfter<=0||optimization.ElapsedTicks<0||
               optimization.After!=work.ReadSummary().DatabaseBytes||
               optimization.Freed!=optimization.Before-optimization.After)
                throw new Exception("Optimization did not measure actual database/WAL bytes.");
            if (!optimizeProgress.Any(x =>
                    x.Phase == "Datenbank komprimieren (VACUUM)") ||
                optimizeProgress[^1].Phase != "Optimierung abgeschlossen")
                throw new Exception("Optimize did not report its real SQLite stages.");
            var resetProgress = new List<DatabaseMaintenanceOperationProgress>();
            work.Reset(new InlineProgress<DatabaseMaintenanceOperationProgress>(
                value => resetProgress.Add(value)));
            if (!resetProgress.Any(x =>
                    x.Phase == "Katalog und Cache sicher zurücksetzen") ||
                resetProgress[^1].Phase != "Zurücksetzen abgeschlossen")
                throw new Exception("Reset did not report its catalog replacement.");
            var empty = work.ReadSummary();
            if (empty.Images != 0 || empty.Roots != 0 || empty.OpenTasks != 0 ||
                empty.CacheBytes != 0 ||
                File.ReadAllText(Path.Combine(data, "appearance.json")) != "KEEP-SETTINGS" ||
                !File.ReadAllBytes(original).SequenceEqual(new byte[] { 1, 3, 5, 7 }))
                throw new Exception("Reset touched originals/settings or retained catalog data.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static void DurablePackageRejectsDynamicSteps()
    {
        var package = new SchedulerTaskPackage("test:durable:dynamic");
        package.AddStep(_ => Task.CompletedTask);
        // Production owns this internal callback; bind it reflectively here
        // instead of widening the scheduler's public API just for a test.
        typeof(SchedulerTaskPackage).GetProperty("OnStepCompleted",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!
            .SetValue(package, (Action<int>)(_ => { }));
        var rejected = false;
        try { package.InsertNext(_ => Task.CompletedTask); }
        catch (InvalidOperationException) { rejected = true; }
        if (!rejected || package.TotalSteps != 1)
            throw new Exception("Durable package accepted unjournaled dynamic steps.");
    }

    private static void PortableXmpRoundTrip()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"portable.jpg");
        WriteJpeg(path);
        using var writer=new ExifToolKeywordWriter.Session{ForceStagedJpegWrites=true};
        using var reader=new ImageExifReader();
        var identity=PortableMediaRelations.NewIdentity();
        string[] values=["https://example.test/related",PortableMediaRelations.Asset(identity),
            PortableMediaRelations.Relation("uuid:0123456789abcdef0123456789abcdef",false)];
        writer.Write(path,["Existing Tag"]);
        var originalTime=File.GetLastWriteTimeUtc(path);
        writer.WritePortableRelations(path,values,CancellationToken.None);
        var actual=PortableMediaRelations.Values(reader.Read(path).Json);
        if(!actual.ToHashSet(StringComparer.Ordinal).SetEquals(values) ||
            PortableMediaRelations.Identity(actual)!=identity ||
            File.GetLastWriteTimeUtc(path)==originalTime)
            throw new Exception("Portable XMP relation or new timestamp was not published.");
        writer.Write(path,["Existing Tag","New Tag"]);
        if(!PortableMediaRelations.Values(reader.Read(path).Json).ToHashSet(StringComparer.Ordinal).SetEquals(values) ||
            !writer.ReadSnapshot(path,CancellationToken.None).Xmp.Contains("New Tag"))
            throw new Exception("Tag edit changed the portable metadata.");
    }

    private static void PortableRelationsSecondCatalog()
    {
        using var sandbox=new Sandbox();
        // Separate source and development folders, like the real RAW/JPG
        // workflow. JPEG is a portable fixture for the unchanged SHA endpoint.
        var rawFolder=Path.Combine(sandbox.Images,"originals");
        var jpgFolder=Path.Combine(sandbox.Images,"developed");
        Directory.CreateDirectory(rawFolder);Directory.CreateDirectory(jpgFolder);
        var original=Path.Combine(rawFolder,"source.jpg");
        var output=Path.Combine(jpgFolder,"output.jpg");
        WriteJpeg(original);WriteJpeg(output);
        // Distinct bytes: SHA identities must resolve uniquely, as for RAW.
        using var writer=new ExifToolKeywordWriter.Session{ForceStagedJpegWrites=true};
        writer.Write(output,["Output"]);
        var rawHash=ContentHashService.HashFile(original,CancellationToken.None);
        var sourceStamp=File.GetLastWriteTimeUtc(original);
        var (db,root,scanner)=sandbox.Prepare();
        var secondDb=new LocalDatabase(Path.Combine(Path.GetDirectoryName(sandbox.Images)!,"second.db"));
        secondDb.Initialize();
        var secondFolders=new FolderRepository(secondDb);secondFolders.Add(sandbox.Images);
        var secondRoot=secondFolders.GetAll().Single();
        var secondScanner=new FolderScanner(new ImageCatalogRepository(secondDb),new ThumbnailCache(),
            secondFolders,new BrowseThumbnailProfileRepository(secondDb));
        scanner.Scan(root);secondScanner.Scan(secondRoot);
        var index=new ImageCatalogRepository(secondDb);
        var sourceId=index.GetImageId(FolderScanner.ResolveCanonicalFullPath(secondRoot,original))!.Value;
        var outputId=index.GetImageId(FolderScanner.ResolveCanonicalFullPath(secondRoot,output))!.Value;
        var oldStamp=File.GetLastWriteTimeUtc(output);
        writer.WritePortableRelations(output,[PortableMediaRelations.Asset(PortableMediaRelations.NewIdentity()),
            PortableMediaRelations.Relation(PortableMediaRelations.HashIdentity(Convert.ToHexString(rawHash))!,false)],CancellationToken.None);
        if(File.GetLastWriteTimeUtc(output)==oldStamp)
            throw new Exception("New XMP revision was invisible to the other catalog.");
        var relations=new MediaDerivationRepository(secondDb);
        if(secondScanner.ScanDirectory(secondRoot,rawFolder,false).Updated!=0||
            relations.Related(outputId).Any(x=>x.ImageId==sourceId))
            throw new Exception("An unchanged source-only scan must not invent a relation or rehash the RAW.");
        var updates=new HashSet<long>();bool committed=false;
        void Observe(IReadOnlyCollection<long> ids)
        {
            updates.UnionWith(ids);
            committed=relations.Related(outputId).Any(x=>x.ImageId==sourceId&&x.IsSource);
        }
        CatalogChanges.DerivationsChanged+=Observe;
        try{secondScanner.ScanDirectory(secondRoot,jpgFolder,false);}
        finally{CatalogChanges.DerivationsChanged-=Observe;}
        if(!relations.Related(outputId).Any(x=>x.ImageId==sourceId&&x.IsSource))
            throw new Exception("Ordinary developed-folder scan did not reconstruct the portable hash relationship.");
        if(!committed||!updates.SetEquals([sourceId,outputId]))
            throw new Exception("Cross-folder RAW and JPG badges were not published after the verified commit.");
        if(secondScanner.Scan(secondRoot).Updated!=0)
            throw new Exception("Unchanged catalog did unnecessary import work.");
        if(File.GetLastWriteTimeUtc(original)!=sourceStamp||
            !ContentHashService.HashFile(original,CancellationToken.None).SequenceEqual(rawHash))
            throw new Exception("Portable linking changed its source.");
    }

    private static void OriginalPreviewReleasesFile()
    {
        using var sandbox=new Sandbox();
        var original=Path.Combine(sandbox.Images,"mutable.jpg");
        var replacement=Path.Combine(sandbox.Images,"replacement.jpg");
        WriteJpeg(original);WriteJpeg(replacement);
        var token=CancellationToken.None;
        var dimensions=VipsImageSource.ReadDimensions(original);
        using var preview=VipsImageSource.LoadDisplayThumbnail(original,original,32,32,token);
        var info=new PhotoViewerImageInfo(1,original,Path.GetFileName(original),dimensions.Width,dimensions.Height);
        var viewer=PhotoViewerImageLoader.LoadVerified(info,64,token).Bitmap;
        var editor=EditableImageFormats.DecodeForEdit(original);
        // Keep the real decoded objects alive while opening and replacing the
        // original. Disposing or forcing GC first would hide a leaked handle.
        using(var exclusive=new FileStream(original,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            if(exclusive.Length==0)throw new Exception("Original is empty.");
        File.Replace(replacement,original,null);
        if(preview.Width!=32||viewer.PixelWidth!=64||editor.PixelWidth!=64)
            throw new Exception("Decoded previews became invalid after publication.");
        GC.KeepAlive(viewer);GC.KeepAlive(editor);
    }

    private static void Alpha246PreviewAndNames()
    {
        var transparent=BitmapSource.Create(2,1,96,96,PixelFormats.Bgra32,null,
            new byte[]{20,30,40,0,20,30,40,255},8);
        var opaque=BitmapSource.Create(2,1,96,96,PixelFormats.Bgra32,null,
            new byte[]{20,30,40,255,20,30,40,255},8);
        if(!PngTransparency.HasTransparency(transparent)||PngTransparency.HasTransparency(opaque))
            throw new Exception("PNG shadow eligibility does not distinguish visible alpha.");
        if(PCasa.App.MainWindow.RenameExtension("a.JPEG","jpeg","JPG")!=".JPG"||
            PCasa.App.MainWindow.RenameExtension("a.png","jpeg","jpg")!=".png"||
            PCasa.App.MainWindow.RenameExtension("a.jpeg","","")!=".jpeg")
            throw new Exception("Extension matching or preservation failed.");
        try
        {
            _=PCasa.App.MainWindow.RenameExtension("a.jpeg",".jpeg","jpg");
            throw new Exception("Dotted extension accepted.");
        }
        catch(FormatException){}
    }

    private static void CancelFolderMoveRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            var source=Path.Combine(sandbox.Images,"move-source");
            var target=Path.Combine(sandbox.Images,"move-target");
            Directory.CreateDirectory(source);
            var remaining=Path.Combine(source,"remaining.bin");
            File.WriteAllBytes(remaining,new byte[]{1,2});
            var key="folder:move:"+Guid.NewGuid().ToString("N");
            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,false,CancellationToken.None);
            var moved=Path.Combine(target,"moved.bin");
            File.WriteAllBytes(moved,new byte[]{3,4});
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var journal=DurablePackageJournal.OpenExisting(db);
            journal.Put(key,"folder-move-v1",System.Text.Json.JsonSerializer.Serialize(new{Source=source,Target=target}),
                SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            var rename=new CatalogRenameService(db);
            rename.PrepareDirectoryRename(key,source,target,source,target);
            var other="folder:move:"+Guid.NewGuid().ToString("N");
            rename.PrepareDirectoryRename(other,source+"-other",target+"-other",source+"-other",target+"-other");
            // Mirror MainWindow's normal initialization, including the independent child journal.
            var transfers=new DurableGalleryTransferJournal(db);
            var child=new GalleryTransferReceipt(remaining,Path.Combine(target,"remaining.bin"),
                true,false,42,17,null,key+":0","planned");
            var unrelated=new GalleryTransferReceipt(Path.Combine(source+"-other","other.bin"),
                Path.Combine(target+"-other","other.bin"),true,false,43,18,null,other+":0","planned");
            transfers.Prepare(key,0,child);
            transfers.EnsureRelocationIntent(child);
            transfers.Advance(key,0,"planned","executing");
            transfers.Prepare(other,0,unrelated);
            transfers.EnsureRelocationIntent(unrelated);
            transfers.Advance(other,0,"planned","executing");
            if(journal.CancelFolderMove(key))throw new Exception("Unsettled job could be canceled.");
            if(!transfers.OwnsRelocationIntent(child.RelocationId!))
                throw new Exception("Unsettled job lost its relocation intent.");
            int count=0;
            scheduler.ReconcileCanceledFolderMove=record=>
            {
                if(record.Key!=key||record.State!="paused")throw new Exception("Job not settled.");
                FolderTreeCopyService.FinishCanceledMoveTarget(target,key,true);
                count++;
            };
            if(!await scheduler.DeleteDurableTaskAsync(key)||count!=1||
                journal.Pending().Any(row=>row.Key==key)||rename.PendingRenames().Any(row=>row.Id==key)||
                !rename.PendingRenames().Any(row=>row.Id==other)||
                new ImageCatalogRepository(db).PendingRelocationIds().Contains(child.RelocationId!)||
                !new ImageCatalogRepository(db).PendingRelocationIds().Contains(unrelated.RelocationId!)||
                !File.Exists(remaining)||!File.Exists(moved)||
                Directory.EnumerateFiles(target).Any(path=>path.EndsWith(".receipt",StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Canceled move lost data or retired the wrong receipt.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void CommittedGalleryDelta()
    {
        BrowseThumbnailIndexEntry Row(long id,long folder,string name,long size)
            => new(id,folder,96,"test.pack",0,100,96,96,name,FileSize:size);
        var original=Row(1,30,"Original.jpg",100);
        var unrelated=Row(2,30,"Other.jpg",200);
        var removed=Row(5,30,"Gone.jpg",300);
        var otherFolder=Row(3,40,"Another.jpg",1);
        var copy=Row(4,30,"Original-Kopie.jpg",900);
        var folders=new Dictionary<long,int>{{30,0},{40,1}};
        var sort=new GallerySortOptions(GallerySortField.Size,false);
        var baseline=new[]{original,unrelated,removed,otherFolder};
        var replacement=unrelated with {HasGps=true};
        var changed=new HashSet<long>{2,4,5};
        var merged=GalleryFolderOrdering.MergeCommitted(baseline,changed,new[]{copy,replacement},folders,sort);
        if(!merged.SequenceEqual(new[]{original,replacement,copy,otherFolder}))
            throw new Exception("Targeted mutation lost an unrelated row, a new copy, or a deletion.");
        var mappings=new Dictionary<long,long>{{4,1},{3,1}};
        var display=GalleryFolderOrdering.PlaceCopiesBesideSources(merged,mappings);
        if(!display.SequenceEqual(new[]{original,copy,replacement,otherFolder}))
            throw new Exception("A new copy was not beside the original or crossed a folder boundary.");
        var filtered=merged.Where(x=>x.ImageId!=1).ToArray();
        if(!GalleryFolderOrdering.PlaceCopiesBesideSources(filtered,mappings).SequenceEqual(filtered))
            throw new Exception("Copy adjacency overrode the active filter.");
        if(!merged.SequenceEqual(new[]{original,replacement,copy,otherFolder}))
            throw new Exception("Display adjacency mutated canonical ordering.");
    }

    private static void PngAlphaBrowseCache()
    {
        var root=Path.Combine(Path.GetTempPath(),"pcasa-png-alpha-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source=Path.Combine(root,"alpha.png");
            var bitmap=BitmapSource.Create(128,128,96,96,PixelFormats.Bgra32,null,
                Enumerable.Range(0,128*128).SelectMany(i=>new byte[]{20,100,200,(byte)(i%128<64?0:255)}).ToArray(),128*4);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using(var output=File.Create(source))encoder.Save(output);
            var cache=new VipsThumbnailCache(Path.Combine(root,"thumbs"));
            var info=new FileInfo(source);
            var preview=cache.CreateOrUpdate(source,source,info.Length,info.LastWriteTimeUtc.Ticks);
            if(Path.GetExtension(preview.Path)!=".png")throw new Exception("PNG cache did not get its alpha-aware format.");
            using var store=new PackedThumbnailStore(Path.Combine(root,"packs"));
            foreach(var tier in store.PrepareTiers(preview.Path,new BrowseThumbnailProfile(new[]{48,96})))
            {
                using var input=new MemoryStream(tier.Bytes);
                var decoded=BitmapFrame.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
                var rgba=new FormatConvertedBitmap(decoded,PixelFormats.Bgra32,null,0);
                var pixel=new byte[4];
                rgba.CopyPixels(new System.Windows.Int32Rect(1,1,1,1),pixel,4,0);
                if(pixel[3]!=0)throw new Exception("Packed PNG lost original transparency.");
                rgba.CopyPixels(new System.Windows.Int32Rect(rgba.PixelWidth-2,1,1,1),pixel,4,0);
                if(pixel[3]!=255)throw new Exception("Packed PNG lost opaque pixels.");
            }
        }
        finally{Directory.Delete(root,true);}
    }

    private static void DevelopmentLinkAndExternalEditBoundaries()
    {
        var root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"pcasa-link-test"));
        var raw=Path.Combine(root,"raw");var jpg=Path.Combine(root,"jpg");
        var source=Path.Combine(raw,"DSC001.ARW");
        var output=Path.Combine(jpg,"dsc001.jpg");
        if(!PCasa.App.MainWindow.DevelopmentPairMatchesSelection(source,output,raw,jpg)||
            PCasa.App.MainWindow.DevelopmentPairMatchesSelection(source,Path.Combine(jpg,"sub","dsc001.jpg"),raw,jpg)||
            PCasa.App.MainWindow.DevelopmentPairMatchesSelection(Path.Combine(raw,"other.ARW"),output,raw,jpg)||
            PCasa.App.MainWindow.DevelopmentPairMatchesSelection(source,source,raw,raw))
            throw new Exception("Development selection admitted a moved, renamed, nested or identical file.");
        if(!PCasa.App.MainWindow.ExternalSaveBlocksImage(ExternalEditDecision.Save,17,17)||
            PCasa.App.MainWindow.ExternalSaveBlocksImage(ExternalEditDecision.Save,17,18)||
            PCasa.App.MainWindow.ExternalSaveBlocksImage(ExternalEditDecision.SaveCopy,17,17))
            throw new Exception("External file admission blocked an unaffected image.");
    }

    private static void IndependentExternalClaim()
    {
        using var sandbox=new Sandbox();
        var first=Path.Combine(sandbox.Images,"first.jpg");
        var second=Path.Combine(sandbox.Images,"second.jpg");
        WriteJpeg(first);WriteJpeg(second);
        using var isolated=ExternalEditTransaction.UseTestDirectory(Path.Combine(sandbox.Images,"exchange"));
        var session=ExternalEditTransaction.Begin(first);
        var info=new FileInfo(session.BackupPath);
        var claimed=ExternalEditTransaction.ClaimAcceptedResult(session,info.FullName,info.Length,info.LastWriteTimeUtc,
            "external:commit:"+Guid.NewGuid().ToString("N"));
        var expected=File.ReadAllBytes(claimed.BackupPath);
        ExternalEditTransaction.FinishPublished(session);
        var next=ExternalEditTransaction.Begin(second);
        if(next.Id==session.Id||!File.ReadAllBytes(claimed.BackupPath).SequenceEqual(expected))
            throw new Exception("New session lost the accepted private result.");
        ExternalEditTransaction.CleanupAcceptedResult(claimed);
        if(ExternalEditTransaction.FindPending()?.Id!=next.Id||!File.Exists(next.BackupPath))
            throw new Exception("Cleaning previous accepted publication cleared newer editor.");
        ExternalEditTransaction.Commit(next,null,ExternalEditDecision.Cancel);
    }

    private static void ExternalExchangeOwnership()
    {
        using var sandbox=new Sandbox();
        var (db,_,_)=sandbox.Prepare();
        var journal=new DurablePackageJournal(db);
        void Put(string key,string type,string payload) =>
            journal.Put(key,type,payload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        Put("single","external-commit-v1","{}");
        if(!journal.HasSharedExternalWrites())throw new Exception("Unpublished single save lost its exchange fence.");
        journal.SetState("single","deferred",1);
        if(journal.HasSharedExternalWrites()||!journal.Pending().Any(row=>row.Key=="single"))
            throw new Exception("Catalog-only remainder incorrectly owns the exchange or was discarded.");
        Put("independent-single","external-commit-v1","{\"IndependentWorkspace\":true}");
        if(journal.HasSharedExternalWrites())throw new Exception("Independent single save fenced the exchange.");
        Put("raw","external-batch-commit-v1","{\"IndependentWorkspace\":true}");
        if(journal.HasSharedExternalWrites())throw new Exception("Independent RAW publication fenced unrelated use.");
        Put("batch","external-batch-commit-v1","{}");
        journal.SetState("batch","deferred",1);
        if(!journal.HasSharedExternalWrites())throw new Exception("Shared batch workspace was released too early.");
        journal.SetState("batch","completed");
        if(journal.HasSharedExternalWrites())throw new Exception("Completed batch still owns the exchange.");
    }

    private static void StartupRecoverySkipsLivePackage()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, _, _) = sandbox.Prepare();
            var journal = new DurablePackageJournal(database);
            const string oldKey = "test:startup-recovered";
            const string liveKey = "test:startup-live";
            const string type = "test-startup-v1";
            journal.Put(oldKey, type, "{}", SchedulerPriority.Background,
                SchedulerWorkKind.Catalog);
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var duplicateFactoryCalls = 0;
            scheduler.RegisterDurablePackageType(type, (key, _) =>
            {
                if (key == liveKey) Interlocked.Increment(ref duplicateFactoryCalls);
                var restored = new SchedulerTaskPackage(key);
                restored.AddStep(_ =>
                {
                    recovered.TrySetResult();
                    return Task.CompletedTask;
                });
                return restored;
            });
            var live = new SchedulerTaskPackage(liveKey);
            live.AddStep(async token =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            });
            var completion = scheduler.EnqueueDurablePackageAsync(live, type,
                "{}", SchedulerPriority.ManualAction);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (scheduler.RecoverDurablePackages().Count != 0 || duplicateFactoryCalls != 0)
                    throw new Exception("Startup recovery reconstructed a package accepted in this process.");
            }
            finally { release.TrySetResult(); }
            await completion.WaitAsync(TimeSpan.FromSeconds(10));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (scheduler.Snapshot().Count(x => x.Key == liveKey) != 1 ||
                !journal.RecentCompleted().Any(x => x.Key == liveKey))
                throw new Exception("Live package did not keep its single completed identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DurableTransferRetryPreservesPriority()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, _, _) = sandbox.Prepare();
            const string key = "test:durable-offline";
            await using (var scheduler = new PCasaScheduler())
            {
                scheduler.EnableDurablePackages(database);
                scheduler.RegisterDurablePackageType("test-offline-v1", (id, _) =>
                    new SchedulerTaskPackage(id));
                var package = new SchedulerTaskPackage(key);
                package.AddStep(_ => throw new DurablePackageRetryException("NAS offline"));
                var deferred = false;
                try
                {
                    await scheduler.EnqueueDurablePackageAsync(package,
                        "test-offline-v1", "{}", SchedulerPriority.ManualAction);
                }
                catch (DurablePackageRetryException) { deferred = true; }
                if (!deferred)
                    throw new Exception("Offline durable package was not deferred.");
                // A deferred P0 is NOT runnable until the retry deadline.
                // The journal retains its intent while unrelated jobs proceed.
                var ranAutomatic = 0;
                var automaticBackground = scheduler.EnqueueAsync(
                    "test:background-behind-deferred-tag",
                    SchedulerPriority.Background,
                    _ => { Interlocked.Increment(ref ranAutomatic); return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.CatalogScan);
                var automaticInventory = scheduler.EnqueueAsync(
                    "test:inventory-behind-deferred-tag",
                    SchedulerPriority.UserAction,
                    _ => { Interlocked.Increment(ref ranAutomatic); return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.CatalogScan);
                var automaticInitialImport = scheduler.EnqueueAsync(
                    "test:first-import-behind-deferred-tag",
                    SchedulerPriority.Background,
                    _ => { Interlocked.Increment(ref ranAutomatic); return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.InitialImport);
                await Task.WhenAll(automaticBackground, automaticInventory,
                    automaticInitialImport).WaitAsync(TimeSpan.FromSeconds(10));
                if (ranAutomatic != 3)
                    throw new Exception(
                        "A deferred manual P0 blocked otherwise runnable scan work.");
                var ranManual = false;
                await scheduler.EnqueueAsync("test:independent-manual",
                    SchedulerPriority.ManualAction,
                    _ => { ranManual = true; return Task.CompletedTask; })
                    .WaitAsync(TimeSpan.FromSeconds(10));
                if (!ranManual)
                    throw new Exception("Deferred P0 package blocked newer manual work.");
            }
            var saved = new DurablePackageJournal(database).Pending();
            if (saved.Count != 1 || saved[0].Key != key ||
                saved[0].Priority != SchedulerPriority.ManualAction ||
                saved[0].CompletedSteps != 0 || saved[0].State != "deferred")
                throw new Exception("Deferred package lost its priority or resume position.");

            await using (var restarted = new PCasaScheduler())
            {
                restarted.EnableDurablePackages(database);
                var executed = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseManual = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                restarted.RegisterDurablePackageType("test-offline-v1", (id, _) =>
                {
                    var resumed = new SchedulerTaskPackage(id);
                    resumed.AddStep(async token =>
                    {
                        executed.TrySetResult();
                        await releaseManual.Task.WaitAsync(token);
                    });
                    return resumed;
                });
                if (restarted.RecoverDurablePackages().Count != 0)
                    throw new Exception("Offline durable package was not reconstructed.");
                await executed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var automaticRan = false;
                var automaticCompletion = restarted.EnqueueAsync(
                    "test:resume-after-p0-journal-completes",
                    SchedulerPriority.Background,
                    _ => { automaticRan = true; return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.CatalogScan);
                await Task.Delay(150);
                if (automaticRan || automaticCompletion.IsCompleted)
                    throw new Exception(
                        "Background scan started before resumed P0 finished.");
                releaseManual.TrySetResult();
                await automaticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
                if (!automaticRan)
                    throw new Exception(
                        "Background scan never resumed after P0 journal acknowledgement.");
                // Step execution precedes the final ledger acknowledgement.
                // Dispose is shutdown (a safe yield), not a completion barrier
                // for work that has not yet finished committing its result.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (new DurablePackageJournal(database).Pending().Count > 0 &&
                       DateTime.UtcNow < deadline)
                    await Task.Delay(20);
                if (new DurablePackageJournal(database).Pending().Count != 0)
                    throw new Exception("Resumed offline package was not acknowledged.");
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DeferredManualRetryWithinSameSession()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, _, _) = sandbox.Prepare();
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            const string key = "tags:retry-without-restart";
            var firstStepCalls = 0;
            var failingStepCalls = 0;
            var finished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SchedulerTaskPackage Recipe(string id)
            {
                var package = new SchedulerTaskPackage(id);
                package.AddStep(_ =>
                {
                    Interlocked.Increment(ref firstStepCalls);
                    return Task.CompletedTask;
                });
                package.AddStep(_ =>
                {
                    if (Interlocked.Increment(ref failingStepCalls) == 1)
                        throw new DurablePackageRetryException("Temporary NAS disconnect");
                    finished.TrySetResult();
                    return Task.CompletedTask;
                });
                return package;
            }
            scheduler.RegisterDurablePackageType("test-cyclic-tags-v1",
                (id, _) => Recipe(id));
            scheduler.RecoverDurablePackages();
            var firstFailed = false;
            try
            {
                await scheduler.EnqueueDurablePackageAsync(Recipe(key),
                    "test-cyclic-tags-v1", "{}", SchedulerPriority.ManualAction);
            }
            catch (DurablePackageRetryException) { firstFailed = true; }
            if (!firstFailed)
                throw new Exception("Test write did not defer.");
            var saved = new DurablePackageJournal(database).Pending().Single();
            if (saved.State != "deferred" || saved.CompletedSteps != 1)
                throw new Exception("Deferred write lost its confirmed step cursor.");
            var scanRan = false;
            await scheduler.EnqueueAsync("automatic-during-tag-retry",
                SchedulerPriority.Background, _ =>
                {
                    scanRan = true;
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.CatalogScan)
                .WaitAsync(TimeSpan.FromSeconds(5));
            if (!scanRan)
                throw new Exception("Deferred write still blocked automatic scanning.");
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(13));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (new DurablePackageJournal(database).Pending().Count != 0 &&
                   DateTime.UtcNow < deadline)
                await Task.Delay(25);
            if (firstStepCalls != 1 || failingStepCalls != 2 ||
                new DurablePackageJournal(database).Pending().Count != 0)
                throw new Exception(
                    "Cyclic retry repeated a completed step or did not acknowledge success.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void PermanentDurableFailureWaitsForExplicitRetry()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (database,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            const string key="test:parked-recipe", type="test-parked-v1";
            int first=0,second=0;
            SchedulerTaskPackage Recipe(string id,string payload)
            {
                var pkg=new SchedulerTaskPackage(id);
                pkg.AddStep(_=>{Interlocked.Increment(ref first);return Task.CompletedTask;});
                pkg.AddStep(_=>
                {
                    if(Interlocked.Increment(ref second)==1)
                        throw new InvalidDataException("Synthetic persistent format error");
                    return Task.CompletedTask;
                });
                return pkg;
            }
            scheduler.RegisterDurablePackageType(type,Recipe);
            scheduler.RecoverDurablePackages();
            try
            {
                await scheduler.EnqueueDurableRecipeAsync(key,type,"{}",SchedulerPriority.ManualAction);
                throw new Exception("The test recipe did not fail.");
            }
            catch(InvalidDataException){}
            var journal=new DurablePackageJournal(database);
            var saved=journal.Pending().Single(row=>row.Key==key);
            if(saved.State!="deferred"||saved.RetryAfterUtc is not null||
                saved.CompletedSteps!=1||journal.DueDeferredKeys().Contains(key)||
                journal.ActivateDueDeferred(key) is not null)
                throw new Exception("Permanent failure became automatically runnable.");
            using(var db=database.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="SELECT retry_attempts FROM scheduler_packages WHERE package_key=$key";
                cmd.Parameters.AddWithValue("$key",key);
                if(Convert.ToInt64(cmd.ExecuteScalar())!=1)
                    throw new Exception("The same execution failure was recorded twice.");
            }
            await scheduler.EnqueueAsync("test:unrelated-after-park",
                SchedulerPriority.Idle,_=>Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            if(!scheduler.RetryDurableTask(key))
                throw new Exception("Explicit retry could not reactivate the parked recipe.");
            var deadline=DateTime.UtcNow.AddSeconds(10);
            while(journal.Pending().Any(row=>row.Key==key)&&DateTime.UtcNow<deadline)
                await Task.Delay(20);
            if(journal.Pending().Any(row=>row.Key==key)||first!=1||second!=2)
                throw new Exception("Retry lost the accepted cursor or duplicated execution.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void AsyncRecipeAdmission()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, _, _) = sandbox.Prepare();
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            const string type = "test-async-admission-v1";
            const string key = "test:async-admission";
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.RegisterDurablePackageType(type, (id, _) =>
            {
                var package = new SchedulerTaskPackage(id);
                package.AddStep(async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
                return package;
            });
            Task<Task> acceptance;
            using (db.EnterCatalogWrite())
            {
                acceptance = scheduler.AdmitDurableRecipeAsync(key, type, "{}", SchedulerPriority.ManualAction);
                if (await Task.WhenAny(acceptance, Task.Delay(150)) == acceptance)
                    throw new Exception("Recipe was accepted through a blocked write gate.");
            }
            try
            {
                var completion = await acceptance.WaitAsync(TimeSpan.FromSeconds(10));
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (completion.IsCompleted || !new DurablePackageJournal(db).Pending().Any(x => x.Key == key))
                    throw new Exception("Admission and execution were not separate milestones.");
                release.TrySetResult();
                await completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { release.TrySetResult(); }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ScopedCreatedDirectoryPrune()
    {
        using var sandbox=new Sandbox();
        var (db,root,_)=sandbox.Prepare();
        var folders=new FolderRepository(db);
        var gone=Path.Combine(root.LocalPath,"AI");
        var nested=Path.Combine(gone,"child");
        var sibling=Path.Combine(root.LocalPath,"AI-extra");
        var kept=Path.Combine(root.LocalPath,"kept");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(sibling);
        Directory.CreateDirectory(kept);
        foreach(var path in new[]{gone,nested,sibling,kept})
            folders.RegisterCreatedDirectory(root.Id,path);
        Directory.Delete(gone,true);
        Directory.Delete(sibling);
        var removed=folders.PruneMissingCreatedDirectories(root.Id,root.LocalPath,
            restrictToSubtree:gone);
        if(!removed.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]{gone,nested}))
            throw new Exception("Targeted missing child refresh pruned wrong registrations.");
        var remaining=folders.GetCreatedDirectories().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(!remaining.Contains(sibling)||!remaining.Contains(kept)||remaining.Contains(gone))
            throw new Exception("Scoped reconciliation changed a sibling or retained the deleted directory.");
        if(folders.PruneMissingCreatedDirectories(root.Id,root.LocalPath,restrictToSubtree:kept).Count!=0)
            throw new Exception("A real empty directory was incorrectly removed.");
    }

    private static void CreatedDirectoryPruneAdmission()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, root, _) = sandbox.Prepare();
            var folders = new FolderRepository(db);
            var gone = Path.Combine(root.LocalPath, "gone-created");
            var kept = Path.Combine(root.LocalPath, "kept-created");
            Directory.CreateDirectory(gone);
            Directory.CreateDirectory(kept);
            folders.RegisterCreatedDirectory(root.Id, gone);
            folders.RegisterCreatedDirectory(root.Id, kept);
            Directory.Delete(gone);
            Task<IReadOnlyList<string>> pruning;
            using (db.EnterCatalogWrite())
            {
                pruning = Task.Run(() => folders.PruneMissingCreatedDirectories(root.Id, root.LocalPath));
                if (await Task.WhenAny(pruning, Task.Delay(150)) == pruning)
                    throw new Exception("Created-directory pruning bypassed shared admission.");
            }
            var removed = await pruning.WaitAsync(TimeSpan.FromSeconds(10));
            if (!removed.SequenceEqual(new[]{gone}, StringComparer.OrdinalIgnoreCase) ||
                !folders.GetCreatedDirectories().Contains(kept, StringComparer.OrdinalIgnoreCase) ||
                folders.GetCreatedDirectories().Contains(gone, StringComparer.OrdinalIgnoreCase))
                throw new Exception("Created-directory reconciliation removed the wrong registration.");
            if (folders.PruneMissingCreatedDirectories(root.Id, gone).Count != 0)
                throw new Exception("Unavailable scan root must never prune.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void InitializationWriteAdmission()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            var reopened=new LocalDatabase(db.DatabasePath);
            async Task BlocksUntilRelease(Action initialize)
            {
                var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task work;
                using(db.EnterCatalogWrite())
                {
                    work=Task.Run(()=>{entered.TrySetResult();initialize();});
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if(await Task.WhenAny(work,Task.Delay(150))==work)
                        throw new Exception("Schema or transfer journal bypassed the common gate.");
                }
                await work.WaitAsync(TimeSpan.FromSeconds(15));
            }
            await BlocksUntilRelease(()=>reopened.Initialize());
            await BlocksUntilRelease(()=>{_=new DurableGalleryTransferJournal(reopened);});
            await BlocksUntilRelease(()=>{_=new SchedulerTaskOrderStore(reopened);});
            var order=new SchedulerTaskOrderStore(reopened);
            await BlocksUntilRelease(()=>order.NormalizeLegacyJobPriorities());
            await BlocksUntilRelease(()=>{_=order.ReleaseStartupPauses();});
            await BlocksUntilRelease(()=>{_=order.SetPaused("test:pause",true);});
            await BlocksUntilRelease(()=>{_=order.SetPaused("test:pause",false);});
            await BlocksUntilRelease(()=>{_=order.PromoteNow("test:promote");});
            await BlocksUntilRelease(()=>{_=order.ClearPromotion("test:promote");});
            await BlocksUntilRelease(()=>{_=order.ReorderGroup(new[]{new SchedulerTaskOrderItem("test:a",SchedulerPriority.Idle),new SchedulerTaskOrderItem("test:b",SchedulerPriority.Idle)},new[]{"test:b"},"test:a");});
            using var connection=reopened.OpenConnection();
            using var command=connection.CreateCommand();
            command.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('images','gallery_transfer_receipts');";
            if(Convert.ToInt32(command.ExecuteScalar())!=2)
                throw new Exception("Schema initialization did not complete after admission.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void MixedWriteAdmission()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            const string type="test-mixed-admission-v1";
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.RegisterDurablePackageType(type,(key,_)=>{
                var package=new SchedulerTaskPackage(key);
                package.AddStep(token=>release.Task.WaitAsync(token));
                return package;
            });
            Task<Task> first,middle,last;
            using(db.EnterCatalogWrite())
            {
                first=scheduler.AdmitDurableRecipeAsync("mixed:first",type,"{}",SchedulerPriority.ManualAction);
                middle=scheduler.AdmitSessionWriteAsync("mixed:session",token=>release.Task.WaitAsync(token));
                last=scheduler.AdmitDurableRecipeAsync("mixed:last",type,"{}",SchedulerPriority.ManualAction);
            }
            try
            {
                var completions=await Task.WhenAll(first,middle,last).WaitAsync(TimeSpan.FromSeconds(10));
                var rows=new DurablePackageJournal(db).Pending().Where(row=>row.Key.StartsWith("mixed:")).ToDictionary(row=>row.Key);
                if(rows.Count!=2||rows["mixed:first"].QueueOrder-rows["mixed:last"].QueueOrder!=2)
                    throw new Exception("Session admission did not consume the intermediate manual sequence.");
                if(completions.Any(task=>task.IsCompleted))
                    throw new Exception("Admission waited for or duplicated execution.");
                release.TrySetResult();
                await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally{release.TrySetResult();}
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ShutdownCompoundCopyRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            const string type="shutdown-compound-copy-test",key="shutdown:compound-copy";
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int writes=0;
            SchedulerTaskPackage Build(string id,bool block)
            {
                var package=new SchedulerTaskPackage(id);
                var checkpoint=(Action)typeof(SchedulerTaskPackage).GetMethod("YieldAtCheckpoint",
                    System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
                    .CreateDelegate(typeof(Action),package);
                package.AddStep(async token=>
                {
                    for(int i=0;i<2;i++)
                    {
                        checkpoint();token.ThrowIfCancellationRequested();
                        var receipt=Path.Combine(sandbox.Images,"copy-receipt-"+i+".bin");
                        if(File.Exists(receipt))continue;
                        if(i==0&&block)
                        {
                            entered.TrySetResult();
                            await release.Task.WaitAsync(token);
                        }
                        File.WriteAllText(receipt,"verified");
                        Interlocked.Increment(ref writes);
                    }
                });
                return package;
            }
            var journal=new DurablePackageJournal(db);
            await using(var first=new PCasaScheduler())
            {
                first.EnableDurablePackages(db);
                first.RegisterDurablePackageType(type,(id,_)=>Build(id,true));
                var completion=await first.AdmitDurableRecipeAsync(key,type,"{}",SchedulerPriority.ManualAction);
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    first.BeginGracefulShutdown();
                    var drain=first.PrepareGracefulShutdownAsync();
                    if(drain.IsCompleted)throw new Exception("Shutdown bypassed in-flight file.");
                    release.TrySetResult();
                    await drain.WaitAsync(TimeSpan.FromSeconds(10));
                    try{await completion.WaitAsync(TimeSpan.FromSeconds(10));}
                    catch(OperationCanceledException){}
                    var row=journal.Pending().Single(r=>r.Key==key);
                    if(row.State!="queued"||row.CompletedSteps!=0||writes!=1)
                        throw new Exception("Shutdown did not park at first durable file receipt.");
                }
                finally{release.TrySetResult();}
            }
            await using(var restarted=new PCasaScheduler())
            {
                restarted.EnableDurablePackages(db);
                restarted.RegisterDurablePackageType(type,(id,_)=>Build(id,false));
                if(restarted.RecoverDurablePackages().Count!=0)
                    throw new Exception("Compound copy could not resume.");
                var deadline=DateTime.UtcNow.AddSeconds(10);
                while(journal.CompletedPayload(key) is null&&DateTime.UtcNow<deadline)
                    await Task.Delay(25);
                if(journal.CompletedPayload(key) is null||writes!=2)
                    throw new Exception("Recovery repeated or skipped a committed file.");
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ShutdownAdmissionRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            const string type="shutdown-admission-test";
            int executed=0;
            scheduler.RegisterDurablePackageType(type,(key,_)=>{
                var package=new SchedulerTaskPackage(key);
                package.AddStep(token=>{Interlocked.Increment(ref executed);return Task.CompletedTask;});
                return package;
            });
            Task<Task> accepted,rejected;
            Task drain;
            using(db.EnterCatalogWrite())
            {
                accepted=scheduler.AdmitDurableRecipeAsync("shutdown:accepted",type,"{}",SchedulerPriority.ManualAction);
                scheduler.BeginGracefulShutdown();
                drain=scheduler.PrepareGracefulShutdownAsync();
                rejected=scheduler.AdmitDurableRecipeAsync("shutdown:rejected",type,"{}",SchedulerPriority.ManualAction);
                if(drain.IsCompleted||!rejected.IsCanceled)
                    throw new Exception("Shutdown bypassed admission drain or admitted new work.");
            }
            var completion=await accepted.WaitAsync(TimeSpan.FromSeconds(10));
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            try{await completion.WaitAsync(TimeSpan.FromSeconds(10));}
            catch(OperationCanceledException){}
            var rows=new DurablePackageJournal(db).Pending();
            if(executed!=0||!rows.Any(r=>r.Key=="shutdown:accepted")||rows.Any(r=>r.Key=="shutdown:rejected"))
                throw new Exception("Shutdown lost accepted work or executed/replayed a rejected request.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SharedWriteAdmission()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,root,_)=sandbox.Prepare();
            var reopened=new LocalDatabase(db.DatabasePath);
            var journal=new DurablePackageJournal(reopened);
            const string key="test:write-admission";
            journal.Put(key,"test","{}",SchedulerPriority.Background,SchedulerWorkKind.Catalog);
            var path=Path.Combine(sandbox.Images,"Admission");
            using var session=new ImageCatalogRepository(db).CreateScanSession();
            session.GetOrCreatePhotoFolder(root.Id,path,path,"Admission");
            var started=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer=Task.Run(()=>
            {
                started.SetResult(true);
                journal.SetState(key,"running",1);
            });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if(await Task.WhenAny(writer,Task.Delay(150))==writer)
                    throw new Exception("Journal bypassed the active catalog transaction.");
                var snapshot=await Task.Run(()=>journal.Pending().Single(r=>r.Key==key))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if(snapshot.CompletedSteps!=0)
                    throw new Exception("A reader observed the uncommitted journal step.");
            }
            finally { session.RollbackPending(); }
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
            if(journal.Pending().Single(r=>r.Key==key).CompletedSteps!=1)
                throw new Exception("Journal could not commit after catalog rollback.");

            // Cancellation while waiting for admission must not leak a lease.
            using var cancellation=new CancellationTokenSource();
            Task blocked;
            using(db.EnterCatalogWrite())
            {
                var entered=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                blocked=Task.Run(()=>
                {
                    using var pending=new ImageCatalogRepository(reopened)
                        .CreateScanSession(cancellationToken:cancellation.Token);
                    entered.SetResult(true);
                    pending.GetOrCreatePhotoFolder(root.Id,path,path,"Admission");
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancellation.Cancel();
                try
                {
                    await blocked.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("Canceled writer entered the catalog.");
                }
                catch(OperationCanceledException) { }
            }
            await Task.Run(()=>
            {
                using var pending=new ImageCatalogRepository(reopened).CreateScanSession();
                pending.GetOrCreatePhotoFolder(root.Id,path,path,"Admission");
                pending.FlushPending();
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check().GetAwaiter().GetResult();
    }

    private static void PromotionCompletionAdmission()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (database,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            const string ordinary="test:ordinary", promoted="test:one-shot";
            using(database.EnterCatalogWrite())
            {
                if(!scheduler.CompleteTaskPromotionAsync(ordinary).IsCompletedSuccessfully)
                    throw new Exception("Unpromoted completion waited for the catalog writer.");
            }
            if(!scheduler.PromoteTaskNow(promoted))
                throw new Exception("Promotion was not installed.");
            var store=new SchedulerTaskOrderStore(database);
            if(!store.ReadPromoted().Contains(promoted)||
                scheduler.EffectiveTaskPlacement(promoted,SchedulerPriority.Idle,123).Priority!=SchedulerPriority.ManualAction)
                throw new Exception("One-shot promotion was not persisted.");
            Task completion;
            using(database.EnterCatalogWrite())
            {
                completion=scheduler.CompleteTaskPromotionAsync(promoted);
                if(completion.IsCompleted)
                    throw new Exception("Real promotion bypassed the catalog admission gate.");
                var placement=await Task.Run(()=>scheduler.EffectiveTaskPlacement(promoted,
                    SchedulerPriority.Idle,123)).WaitAsync(TimeSpan.FromSeconds(5));
                if(placement.Priority!=SchedulerPriority.ManualAction)
                    throw new Exception("Scheduler state changed before durable promotion retirement.");
            }
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
            var restored=scheduler.EffectiveTaskPlacement(promoted,SchedulerPriority.Idle,123);
            if(restored.Priority!=SchedulerPriority.Idle||restored.QueueOrder!=123||
                store.ReadPromoted().Contains(promoted))
                throw new Exception("Promotion did not restore the original placement.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void OfflineSourceGateCoalescesQueries()
    {
        // A transport error still requires retry if the share reconnected
        // before the next availability check; a missing file is not that error.
        var disconnected=new IOException("Transport",unchecked((int)0x80070040u));
        if(!SourceAvailabilityGate.IsTransientNetworkError(new IOException("Enumeration",disconnected))||
           SourceAvailabilityGate.IsTransientNetworkError(new FileNotFoundException())||
           SourceAvailabilityGate.IsTransientNetworkError(new IOException("Sharing",unchecked((int)0x80070020u))))
            throw new Exception("Network interruption classification lost the nested Win32 error.");
        // This is deliberately deterministic and does not depend on whether
        // the GitHub runner has an actual mapped S: drive.
        var now = new DateTimeOffset(2026, 10, 28, 15, 0, 0, TimeSpan.Zero);
        var sProbes = 0;
        var cProbes = 0;
        var remoteIsOnline = false;
        var gate = new SourceAvailabilityGate(root =>
        {
            if (root.StartsWith("S:", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sProbes);
                return remoteIsOnline;
            }
            Interlocked.Increment(ref cProbes);
            return true;
        }, () => now, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        for (var i = 0; i < 2_000; i++)
        {
            var file = $@"S:\\Archive\\{i / 20}\\photo-{i}.jpg";
            if (gate.CanAccess(file))
                throw new Exception("Offline NAS was reported reachable.");
        }
        if (sProbes != 1)
            throw new Exception($"2,000 offline images triggered {sProbes} root probes.");
        if (!gate.CanAccess(@"C:\\Pictures\\local.jpg") || cProbes != 1)
            throw new Exception("Offline NAS held a reachable local source hostage.");
        now += TimeSpan.FromSeconds(25);
        if (gate.CanAccess(@"S:\\Archive\\other.jpg") || sProbes != 1)
            throw new Exception("NAS cooldown triggered another expensive probe.");

        // A returning VPN is detected by the ONE periodic root probe.
        remoteIsOnline = true;
        now += TimeSpan.FromSeconds(6);
        if (!gate.CanAccess(@"S:\\Archive\\reconnected.jpg") || sProbes != 2)
            throw new Exception("Source failed to reconnect after its cooldown.");
        for (var i = 0; i < 100; i++)
        {
            if (!gate.CanAccess($@"S:\\Archive\\New\\{i}.jpg"))
                throw new Exception("Healthy source was wrongly suppressed.");
        }
        if (sProbes != 2)
            throw new Exception("Healthy source was probed per image.");

        // A single missing file on a healthy source must not poison the
        // entire root; error-confirmation is also rate-limited.
        if (!gate.CheckAfterSourceError(@"S:\\Archive\\missing.jpg"))
            throw new Exception("Missing individual image disabled its drive.");
        for (var i = 0; i < 100; i++)
            if (!gate.CheckAfterSourceError($@"S:\\Archive\\missing-{i}.jpg"))
                throw new Exception("A missing file disabled a reachable share.");
        if (sProbes != 3)
            throw new Exception("One hundred errors repeated the network root probe.");

        // Production defaults must rediscover a returning NAS within the
        // 10-second offline cadence. All files sharing S: reuse one gate.
        var quickNow = now;
        var quickCalls = 0;
        var quickOnline = false;
        var quick = new SourceAvailabilityGate(_ =>
        {
            quickCalls++;
            return quickOnline;
        }, () => quickNow);
        if (quick.CanAccess(@"S:\Archive\one.jpg") || quickCalls != 1)
            throw new Exception("Default gate did not detect the offline source.");
        quickOnline = true;
        quickNow += TimeSpan.FromSeconds(9);
        if (quick.CanAccess(@"S:\Archive\two.jpg") || quickCalls != 1)
            throw new Exception("Default NAS probe repeated before ten seconds.");
        quickNow += TimeSpan.FromSeconds(1);
        if (!quick.CanAccess(@"S:\Archive\three.jpg") || quickCalls != 2)
            throw new Exception("Default gate delayed confirmed NAS recovery.");
        if (!quick.CanAccess(@"S:\Archive\four.jpg") || quickCalls != 2)
            throw new Exception("Healthy NAS was probed separately for each image.");
    }

    private static void LegacyTagRecoveryMigrationPreservesIntents()
    {
        using var sandbox = new Sandbox();
        var image = Path.Combine(sandbox.Images, "legacy-recovery.jpg");
        WriteJpeg(image);
        var (database, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Cannot seed a legacy recovery image.");
        var id = new ImageCatalogRepository(database).GetImageId(image)
            ?? throw new Exception("Legacy recovery image was not indexed.");
        var tags = new ImageTagRepository(database);
        if (tags.QueueTagEdit(new[] { id }, "legacy-unconfirmed-tag", false) != 1)
            throw new Exception("Could not queue the pending original tag.");
        var journal = new DurablePackageJournal(database);
        const string key = "tags:recover:legacy-migration";
        // Reproduce the user's actual stuck state: saved cursor 314/828,
        // an offline NAS source and a newer manual scan in the same ledger.
        var old = journal.Put(key, "tag-recovery-v1",
            System.Text.Json.JsonSerializer.Serialize(
                Enumerable.Repeat(id, 828).ToArray()),
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.SetState(key, "running", 314);
        journal.Defer(key, 314, "NAS offline");
        var scan = journal.Put("catalog:scan:newer", "manual-folder-scan-v1",
            "{}", SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
        if (journal.UpgradeLegacyTagRecovery() != 1 ||
            journal.UpgradeLegacyTagRecovery() != 0)
            throw new Exception("Versioned Tag migration was not idempotent.");
        var saved = journal.Pending().Single(p => p.Key == key);
        var savedScan = journal.Pending().Single(p => p.Key == scan.Key);
        if (saved.Type != "tag-recovery-v2" || saved.Payload != "{}" ||
            saved.CompletedSteps != 0 || saved.State != "queued" ||
            saved.Priority != old.Priority || saved.Sequence != old.Sequence ||
            saved.WorkKind != old.WorkKind || saved.Key != old.Key ||
            savedScan.Sequence != scan.Sequence ||
            tags.PendingEditsForImage(id).Count != 1)
            throw new Exception(
                "Migrating old 314/828 recovery lost a pending intent, " +
                "changed LIFO order, or discarded its persisted identity.");
    }

    // Actual user-visible failure: a deferred NAS scan says "Wartet",
    // yet the taskmanager reports that P4 catalog verification is running.
    // The *same durable journal* must participate in admission.
    private static void NestedPackageCatalogReadDoesNotDeadlockLifo()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var olderStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var childStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var uiChildStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var resumedOlder = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var older = scheduler.EnqueueAsync("p0:older-transfer",
                SchedulerPriority.ManualAction, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        olderStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    resumedOlder.TrySetResult();
                }, workKind: SchedulerWorkKind.Catalog);
            await olderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var newer = scheduler.EnqueueAsync("p0:newer-transfer",
                SchedulerPriority.ManualAction, async token =>
                {
                    token.ThrowIfCancellationRequested();
                    // Mimic the WPF Dispatcher hop by explicitly dropping
                    // ExecutionContext. Parent identity MUST still propagate
                    // via parentKey and not depend on AsyncLocal inheritance.
                    Task dependent;
                    using (ExecutionContext.SuppressFlow())
                    {
                        dependent = Task.Run(() => scheduler.EnqueueAsync(
                            "p1:gallery-publish-child",
                            SchedulerPriority.Interactive, async token =>
                            {
                                childStarted.TrySetResult();
                                // Keep the nested step active across multiple
                                // controller ticks. An older yielding P0 must
                                // not preempt its newer P0 owner's publication.
                                await Task.Delay(450, token);
                            }, workKind: SchedulerWorkKind.CatalogRead,
                            parentKey: "p0:newer-transfer"));
                    }
                    await dependent;
                    // A separate WPF callback that has lost AsyncLocal still
                    // becomes an owned publication step via the explicit scope.
                    Task uiDependent;
                    using (ExecutionContext.SuppressFlow())
                    {
                        uiDependent = Task.Run(() =>
                            scheduler.ExecuteDependentStepAsync(
                                "p0:newer-transfer",
                                () => scheduler.EnqueueAsync(
                                    "p1:gallery-publish-from-dispatcher",
                                    SchedulerPriority.Interactive, async token =>
                                    {
                                        uiChildStarted.TrySetResult();
                                        await Task.Delay(450, token);
                                    }, workKind: SchedulerWorkKind.CatalogRead)));
                    }
                    await uiDependent;
                }, workKind: SchedulerWorkKind.Catalog);
            await childStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await uiChildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await newer.WaitAsync(TimeSpan.FromSeconds(5));
            await older.WaitAsync(TimeSpan.FromSeconds(5));
            if (!resumedOlder.Task.IsCompleted || attempts != 2)
                throw new Exception("Older manual package did not resume after nested publication.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DeferredP0DoesNotPreemptP4()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, root, _) = sandbox.Prepare();
            _ = new SchedulerTaskOrderStore(db);
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var idle = scheduler.EnqueueAsync("test:already-running-p4",
                SchedulerPriority.Idle, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        started.TrySetResult();
                        await finish.Task.WaitAsync(token);
                    }
                }, workKind: SchedulerWorkKind.CatalogScan);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var journal = new DurablePackageJournal(db);
            const string p0 = "test:arriving-nas-offline";
            journal.Put(p0, "manual-folder-scan-v1",
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Directory = root.LocalPath,
                    MonitoredRootId = root.Id
                }), SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
            journal.Defer(p0, 0, "Quelle vorübergehend offline",
                TimeSpan.FromMinutes(30));
            scheduler.RecoverDurablePackages();
            try
            {
                await Task.Delay(500);
                if (scheduler.Snapshot().Any(x => x.Key == "test:already-running-p4" &&
                    x.State == SchedulerJobState.YieldRequested) || attempts != 1)
                    throw new Exception("Deferred NAS work interrupted reachable verification.");
                if (!journal.Pending().Any(x => x.Key == p0 && x.State == "deferred"))
                    throw new Exception("Deferred task identity was lost.");
            }
            finally { finish.TrySetResult(); }
            await idle.WaitAsync(TimeSpan.FromSeconds(8));
            if (attempts != 1)
                throw new Exception("Unrelated deferred task forced an inventory restart.");
            journal.Cancel(p0);
        }
        Check().GetAwaiter().GetResult();
    }

    private static void NativeDragYieldIsControllerOwned()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var initial = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var bg = scheduler.EnqueueAsync("test:native-drag-background",
                SchedulerPriority.Background, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        initial.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    else resumed.TrySetResult();
                }, workKind: SchedulerWorkKind.CatalogScan);
            await initial.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (scheduler.BeginNativeDragInteraction())
            {
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < until &&
                       !scheduler.Snapshot().Any(x =>
                           x.Key == "test:native-drag-background" &&
                           x.State is SchedulerJobState.YieldRequested or
                               SchedulerJobState.Queued))
                    await Task.Delay(25);
                if (!scheduler.Snapshot().Any(x =>
                    x.Key == "test:native-drag-background" &&
                    x.State is SchedulerJobState.YieldRequested or
                        SchedulerJobState.Queued))
                    throw new Exception("Controller did not preempt background on native drag.");
                if (resumed.Task.IsCompleted)
                    throw new Exception("Background resumed before the drag ended.");
            }
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await bg.WaitAsync(TimeSpan.FromSeconds(5));
            if (attempts != 2)
                throw new Exception("Controller lost background job continuity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void FirstVirtualExportDestination()
    {
        var top=Path.Combine(Path.GetTempPath(),"pcasa-virtual-export-"+Guid.NewGuid().ToString("N"));
        try
        {
            var nested=Path.Combine(top,"ConvertedFolders","Album");
            FolderTreeCopyService.EnsureUnlinkedDirectory(nested);
            FolderTreeCopyService.EnsureUnlinkedDirectory(nested);
            if(!Directory.Exists(nested))throw new Exception("Missing destination was not created.");
            var file=Path.Combine(top,"file");
            File.WriteAllText(file,"original");
            try
            {
                FolderTreeCopyService.EnsureUnlinkedDirectory(Path.Combine(file,"child"));
                throw new Exception("File accepted as folder.");
            }
            catch(IOException){}
            if(File.ReadAllText(file)!="original")throw new Exception("Existing file changed.");
        }
        finally{if(Directory.Exists(top))Directory.Delete(top,true);}
    }

    private static void DeferredP0AllowsP4Admission()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, root, _) = sandbox.Prepare();
            var journal = new DurablePackageJournal(db);
            _ = new SchedulerTaskOrderStore(db);
            const string key = "test:manual-nas-deferred";
            journal.Put(key, "manual-folder-scan-v1",
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Directory = root.LocalPath,
                    MonitoredRootId = root.Id
                }), SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
            journal.Defer(key, 0, "Quelle vorübergehend offline",
                TimeSpan.FromMinutes(30));
            if (journal.HasRunnableNonIdleTasks() ||
                !journal.Pending().Any(x => x.Key == key && x.State == "deferred"))
                throw new Exception("Deferred P0 must remain in the journal without blocking idle work.");

            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var idleStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var idle = scheduler.EnqueueAsync("test:verify-idle",
                SchedulerPriority.Idle, _ =>
                {
                    idleStarted.TrySetResult();
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.CatalogScan);
            await idle.WaitAsync(TimeSpan.FromSeconds(5));
            if (!idleStarted.Task.IsCompleted ||
                !journal.Pending().Any(x => x.Key == key && x.State == "deferred"))
                throw new Exception("Idle verification blocked or discarded deferred NAS work.");
            journal.Cancel(key);
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerIdleVerifyOnlyWhenOtherWorkFinished()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var idleStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var idleResumed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var higherStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHigher = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var runs = 0;
            var idle = scheduler.EnqueueAsync("regression:idle-verify",
                SchedulerPriority.Idle, async token =>
                {
                    if (Interlocked.Increment(ref runs) == 1)
                    {
                        idleStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    else idleResumed.TrySetResult();
                }, workKind: SchedulerWorkKind.CatalogScan);
            await idleStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var higher = scheduler.EnqueueAsync("regression:user-catalog-job",
                SchedulerPriority.ManualAction, async token =>
                {
                    higherStarted.TrySetResult();
                    await releaseHigher.Task.WaitAsync(token);
                }, workKind: SchedulerWorkKind.Catalog);
            try
            {
                await higherStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                if (idleResumed.Task.IsCompleted)
                    throw new Exception("P4 catalog verification resumed while nonidle work ran.");
            }
            finally
            {
                releaseHigher.TrySetResult();
            }
            await higher.WaitAsync(TimeSpan.FromSeconds(5));
            await idleResumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await idle.WaitAsync(TimeSpan.FromSeconds(5));
            if (runs != 2)
                throw new Exception("P4 verification lost its yield/resume identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ManualNasReconnectOverridesDeferredDeadline()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, root, _) = sandbox.Prepare();
            var gateUp = false;
            var availability = new SourceAvailabilityGate(
                _ => Volatile.Read(ref gateUp),
                offlineInterval: TimeSpan.FromMilliseconds(50),
                onlineInterval: TimeSpan.FromMilliseconds(50));
            var journal = new DurablePackageJournal(database);
            const string key = "catalog:scan:reconnect-test";
            journal.Put(key, "manual-folder-scan-v1",
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Directory = root.LocalPath,
                    MonitoredRootId = root.Id
                }), SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
            journal.Defer(key, 0,
                "Quelle vorübergehend offline; später erneut prüfen: " +
                SourceAvailabilityGate.RootOf(root.LocalPath),
                TimeSpan.FromMinutes(30));
            await using var scheduler = new PCasaScheduler(availability);
            scheduler.EnableDurablePackages(database);
            var resumed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.RegisterDurablePackageType("manual-folder-scan-v1",
                (packageKey, _) =>
                {
                    var package = new SchedulerTaskPackage(packageKey);
                    package.AddStep(token =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!availability.CanAccess(root.LocalPath, token))
                            throw new DurablePackageRetryException(
                                "Quelle vorübergehend offline; später erneut prüfen: " +
                                SourceAvailabilityGate.RootOf(root.LocalPath));
                        resumed.TrySetResult();
                        return Task.CompletedTask;
                    });
                    return package;
                });
            scheduler.RecoverDurablePackages();
            await Task.Delay(100);
            if (resumed.Task.IsCompleted)
                throw new Exception("NAS package ran while simulated source was offline.");
            Volatile.Write(ref gateUp, true);
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (journal.Pending().Any(x => x.Key == key) && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            if (journal.Pending().Any(x => x.Key == key))
                throw new Exception("Reconnected package did not commit its original durable identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void RepeatedManualScanAdmission()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,root,_)=sandbox.Prepare();
            var folders=new FolderRepository(db);
            var journal=new DurablePackageJournal(db);
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var order=new System.Collections.Concurrent.ConcurrentQueue<string>();
            var aStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseA=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            const string a="catalog:complete-scan:test-a",b="catalog:complete-scan:test-b";
            SchedulerTaskPackage Make(string key)
            {
                var package=new SchedulerTaskPackage(key);
                package.AddStep(async token=>
                {
                    order.Enqueue(key);
                    if(key==a)
                    {
                        aStarted.TrySetResult();
                        await releaseA.Task.WaitAsync(token);
                    }
                });
                return package;
            }
            scheduler.RegisterDurablePackageType("manual-folder-scan-v1",(key,_)=>Make(key));
            string Payload(string path,bool ack=false)=>System.Text.Json.JsonSerializer.Serialize(new
            {
                Directory=path,MonitoredRootId=(long?)root.Id,
                RequirePendingInitialImport=false,AcknowledgeTargetedPending=ack
            });
            var initial=scheduler.AdmitOrPromoteManualScanAsync(Make("test-initial-duplicate"),
                Payload(root.LocalPath,true));
            var existingInitial=await initial;
            if(existingInitial.Created||existingInitial.Key!=$"initial:{root.Id}"||journal.Pending().Count!=0)
                throw new Exception("A pending first import became a second manual scan.");
            var directoryA=Path.Combine(root.LocalPath,"A");
            var directoryB=Path.Combine(root.LocalPath,"B");
            PCasaScheduler.ManualScanAdmission first,second;
            try
            {
                using(await scheduler.AcquireMaintenancePauseAsync())
                {
                    first=await scheduler.AdmitOrPromoteManualScanAsync(Make(a),Payload(directoryA));
                    second=await scheduler.AdmitOrPromoteManualScanAsync(Make(b),Payload(directoryB));
                    var again=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-a-duplicate"),
                        Payload(directoryA.ToLowerInvariant()+Path.DirectorySeparatorChar));
                    await again.Completion;
                    var nested=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-a-child"),
                        Payload(Path.Combine(directoryA,"child")));
                    await nested.Completion;
                    if(nested.Created||nested.Key!=a)
                        throw new Exception("Covered child scan created another durable identity.");
                    var rows=journal.Pending();
                    if(!first.Created||!second.Created||again.Created||again.Key!=a||rows.Count!=2||
                        !rows.Select(row=>row.Key).ToHashSet().SetEquals(new[]{a,b}))
                        throw new Exception("A -> B -> A created another durable identity.");
                    if(scheduler.EffectiveTaskPlacement(a,SchedulerPriority.ManualAction,0).QueueOrder>=
                        scheduler.EffectiveTaskPlacement(b,SchedulerPriority.ManualAction,rows.Single(row=>row.Key==b).QueueOrder).QueueOrder)
                        throw new Exception("Repeated request did not renew the existing LIFO rank.");
                    if(!await scheduler.PauseDurableTaskAsync(a))
                        throw new Exception("Scan A could not be paused.");
                    try{await first.Completion;}catch(OperationCanceledException){}
                    var resumed=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-a-paused-duplicate"),Payload(directoryA));
                    await resumed.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                    if(resumed.Created||resumed.Key!=a||
                        journal.Pending().Single(row=>row.Key==a).State!="queued")
                        throw new Exception("Repeated paused scan did not resume its original identity.");
                }
                await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var running=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-a-running-duplicate"),Payload(directoryA));
                await running.Completion;
                if(running.Created||running.Key!=a||!order.SequenceEqual(new[]{a})||journal.Pending().Count!=2)
                    throw new Exception("Repeating a running scan restarted it or changed the scope.");
            }
            finally{releaseA.TrySetResult();}
            await second.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var deadline=DateTime.UtcNow.AddSeconds(5);
            while(journal.Pending().Count!=0&&DateTime.UtcNow<deadline)await Task.Delay(20);
            if(journal.Pending().Count!=0||!order.SequenceEqual(new[]{a,b}))
                throw new Exception("Promoted A and distinct B did not finish in the correct order.");
            var fresh=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-a-fresh"),Payload(directoryA));
            await fresh.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            if(!fresh.Created||fresh.Key!="test-a-fresh")
                throw new Exception("A completed scan blocked a genuinely new request.");
            const string deferredKey="test-deferred-scan";
            var deferredPayload=Payload(Path.Combine(root.LocalPath,"C"));
            journal.Put(deferredKey,"manual-folder-scan-v1",deferredPayload,
                SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
            journal.Defer(deferredKey,0,"Test offline source",TimeSpan.FromMinutes(30));
            var retry=await scheduler.AdmitOrPromoteManualScanAsync(Make("test-deferred-duplicate"),deferredPayload);
            await retry.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            deadline=DateTime.UtcNow.AddSeconds(5);
            while(journal.Pending().Any(row=>row.Key==deferredKey)&&DateTime.UtcNow<deadline)
                await Task.Delay(20);
            if(retry.Created||retry.Key!=deferredKey||journal.Pending().Count!=0||
                order.Count(key=>key==deferredKey)!=1)
                throw new Exception("Deferred scan was duplicated or not retried on its original identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void LegacyManualScanConsolidation()
        =>LegacyManualScanConsolidationAsync().GetAwaiter().GetResult();

    private static async Task LegacyManualScanConsolidationAsync()
    {
        using var sandbox=new Sandbox();
        var (db,root,_)=sandbox.Prepare();
        var folders=new FolderRepository(db);
        var journal=new DurablePackageJournal(db);
        var path=Path.Combine(root.LocalPath,"A");
        const string oldKey="legacy-scan-with-receipt",dupKey="legacy-scan-duplicate",otherKey="legacy-distinct-child";
        string Payload(string directory)=>System.Text.Json.JsonSerializer.Serialize(new
        {
            Directory=directory,MonitoredRootId=(long?)root.Id,
            RequirePendingInitialImport=false,AcknowledgeTargetedPending=false
        });
        journal.Put(oldKey,"manual-folder-scan-v1",Payload(path),SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        var receipt=folders.BeginOrResumeRegularScan(oldKey,root.Id,path,root.CanonicalPath,
            beginManualEpoch:true,loadLegacyProgress:false,verifiedDirectoryReceipts:true);
        var generation=folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        if(!folders.SaveRegularScanFile(oldKey,path,"one.jpg",37,generation,receipt.Epoch))
            throw new Exception("Cannot establish valid legacy scan progress.");
        var duplicate=journal.Put(dupKey,"manual-folder-scan-v1",Payload(path.ToLowerInvariant()+Path.DirectorySeparatorChar),
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        journal.Put(otherKey,"manual-folder-scan-v1",Payload(Path.Combine(root.LocalPath,"B")),
            SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan);
        await using var scheduler=new PCasaScheduler();
        scheduler.EnableDurablePackages(db);
        var remaining=journal.Pending();
        if(!remaining.Select(row=>row.Key).ToHashSet().SetEquals(new[]{oldKey,otherKey})||
            remaining.Single(row=>row.Key==oldKey).QueueOrder!=duplicate.QueueOrder)
            throw new Exception("Startup retained a duplicate or lost the requested rank.");
        var resumed=folders.BeginOrResumeRegularScan(oldKey,root.Id,path,root.CanonicalPath,
            beginManualEpoch:true,loadLegacyProgress:true,verifiedDirectoryReceipts:true);
        if(resumed.Checked!=37||resumed.Epoch!=receipt.Epoch||
            !resumed.Cursors.TryGetValue(path,out var last)||last!="one.jpg")
            throw new Exception("Startup consolidation lost the original verified scan receipt.");
    }

    private static void RecoveredManualScanPrecedesOlderTags()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, _, _) = sandbox.Prepare();
            var journal = new DurablePackageJournal(database);
            journal.Put("tags:older-recovered", "test-tag-v1", "{}",
                SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
            journal.Put("catalog:complete-scan:newer-recovered", "test-scan-v1", "{}",
                SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            var tagStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var scanStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseScan = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.RegisterDurablePackageType("test-tag-v1", (key, _) =>
            {
                var package = new SchedulerTaskPackage(key);
                package.AddStep(_ =>
                {
                    tagStarted.TrySetResult();
                    return Task.CompletedTask;
                });
                return package;
            });
            scheduler.RegisterDurablePackageType("test-scan-v1", (key, _) =>
            {
                var package = new SchedulerTaskPackage(key);
                package.AddStep(async token =>
                {
                    scanStarted.TrySetResult();
                    await releaseScan.Task.WaitAsync(token);
                });
                return package;
            });
            try
            {
                if (scheduler.RecoverDurablePackages().Count != 0)
                    throw new Exception("Tag/scan recipes failed to reconstruct.");
                await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (tagStarted.Task.IsCompleted)
                    throw new Exception("The older Tag package bypassed the newer manual NAS scan.");
            }
            finally
            {
                releaseScan.TrySetResult();
            }
            await tagStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (new DurablePackageJournal(database).Pending().Count > 0 &&
                   DateTime.UtcNow < deadline)
                await Task.Delay(25);
            if (new DurablePackageJournal(database).Pending().Count != 0)
                throw new Exception("The resumed P0 package stack was not fully acknowledged.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DurableGalleryTransferReceiptSurvivesRestart()
    {
        using var sandbox = new Sandbox();
        var (database, _, _) = sandbox.Prepare();
        const string key = "gallery:file-transfer:test-restart";
        var first = new DurableGalleryTransferJournal(database);
        var recipe = new GalleryTransferReceipt(
            @"C:\images\source.jpg", @"C:\target\destination.jpg",
            true, false, 42, 17, null, "test-intent-replay-1", "planned");
        first.Prepare(key, 0, recipe);
        first.EnsureRelocationIntent(recipe);
        first.EnsureRelocationIntent(recipe);
        first.Advance(key, 0, "planned", "executing");

        // Recreate both the journal and the caller as if the app crashed.
        var restarted = new DurableGalleryTransferJournal(database);
        var saved = restarted.Get(key, 0);
        if (saved is null || saved.Phase != "executing" ||
            saved.SourceImageId != 17 || saved.TargetRootId != 42 ||
            saved.RelocationId != recipe.RelocationId ||
            !restarted.OwnsRelocationIntent(recipe.RelocationId!))
            throw new Exception("Gallery transfer receipt was not restored.");
        if (!new ImageCatalogRepository(database).PendingRelocationIds()
            .Contains(recipe.RelocationId!))
            throw new Exception("Transfer relocation intent was not preserved.");

        var collisionRejected = false;
        try
        {
            restarted.Prepare(key, 0, recipe with
            {
                Destination = @"C:\target\different.jpg"
            });
        }
        catch (InvalidOperationException) { collisionRejected = true; }
        if (!collisionRejected)
            throw new Exception("Gallery transfer receipt allowed target reassignment.");

        if(restarted.ReadIndexed(key).Count!=0)
            throw new Exception("Unfinished file was counted as an indexed receipt.");
        restarted.Advance(key, 0, "executing", "materialized");
        restarted.Advance(key, 0, "materialized", "indexed");
        var indexed=new DurableGalleryTransferJournal(database).ReadIndexed(key);
        if(indexed.Count!=1||!indexed.TryGetValue(0,out var completed)||
            completed!=(recipe with {Phase="indexed"}) ||
            restarted.ReadIndexed(key+":unrelated").Count!=0)
            throw new Exception("Bulk resume did not restore exactly the completed receipt.");
        if (new DurableGalleryTransferJournal(database)
            .MovedImageIds(key).SetEquals(new[] { 17L }) == false)
            throw new Exception("Committed move identity was lost.");
    }

    private static void LegacyGalleryTransferSafetyHold()
    {
        using var sandbox=new Sandbox();
        var (database,_,_)=sandbox.Prepare();
        var journal=new DurablePackageJournal(database);
        const string key="gallery:file-transfer:legacy";
        const string payload="{\"Sources\":[\"source.jpg\"],\"Destination\":\"target\",\"Move\":false}";
        journal.Put(key,"gallery-transfer-v1",payload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        journal.SetState(key,"running",3);
        journal.Put("tags:unrelated","tag-edit-v2","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        journal.Put("gallery:file-transfer:finished","gallery-transfer-v1",payload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        journal.SetState("gallery:file-transfer:finished","completed",4);
        var receipts=new DurableGalleryTransferJournal(database);
        var receipt=new GalleryTransferReceipt(@"C:\photos\source.jpg",@"C:\photos\source-Kopie.jpg",
            false,false,42,null,null,null,"planned");
        receipts.Prepare(key,0,receipt);
        if(journal.HoldLegacyGalleryTransfersOnce()!=1)
            throw new Exception("Safety migration did not hold exactly the unfinished transfer.");
        journal.ReleaseStartupPauses();
        var held=journal.Pending().Single(p=>p.Key==key);
        if(held.State!="paused"||held.CompletedSteps!=3||held.Payload!=payload||
           receipts.Get(key,0)?.Destination!=receipt.Destination||
           journal.Pending().Single(p=>p.Key=="tags:unrelated").State!="queued")
            throw new Exception("Legacy hold lost a cursor/receipt or blocked unrelated work.");
        var reopened=new DurablePackageJournal(new LocalDatabase(database.DatabasePath));
        if(reopened.HoldLegacyGalleryTransfersOnce()!=0)
            throw new Exception("Safety migration ran more than once.");
        reopened.ReleaseStartupPauses();
        if(reopened.Pending().Single(p=>p.Key==key).State!="paused")
            throw new Exception("Startup released an unverified legacy transfer.");
        var resumed=reopened.ResumePaused(key);
        if(resumed is null||resumed.State!="queued"||resumed.CompletedSteps!=3)
            throw new Exception("Explicit resume did not retain the checkpoint.");
        reopened.Put("gallery:file-transfer:new","gallery-transfer-v1",payload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        if(reopened.HoldLegacyGalleryTransfersOnce()!=0||
           reopened.Pending().Single(p=>p.Key=="gallery:file-transfer:new").State!="queued")
            throw new Exception("New transfers were unexpectedly held by the migration.");
    }

    private static void LegacyTransferProbesDoNotReplayOnStartup()
    {
        using var sandbox = new Sandbox();
        var (database, _, _) = sandbox.Prepare();
        const string firstIntent = "legacy:unresolved-transfer-1";
        const string secondIntent = "legacy:unresolved-transfer-2";
        var catalog = new ImageCatalogRepository(database);
        // These are legacy journal intents without a v2 gallery package.
        // They are data to inspect, not an instruction to launch new P0
        // work on every restart or to repeat a physical file operation.
        catalog.BeginRelocationIntent(firstIntent, 123,
            @"S:\originals\first.jpg", @"G:\destination\first.jpg", 10);
        catalog.BeginRelocationIntent(secondIntent, 124,
            @"S:\originals\second.jpg", @"G:\destination\second.jpg", 10);

        var journal = new DurablePackageJournal(database);
        var firstPayload = System.Text.Json.JsonSerializer.Serialize(firstIntent);
        var secondPayload = System.Text.Json.JsonSerializer.Serialize(secondIntent);
        journal.Put("gallery:reconcile-transfer:queued", "transfer-reconcile-v1",
            firstPayload, SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Put("gallery:reconcile-transfer:running", "transfer-reconcile-v1",
            secondPayload, SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.SetState("gallery:reconcile-transfer:running", "running", 0);
        journal.Put("gallery:reconcile-transfer:deferred", "transfer-reconcile-v1",
            firstPayload, SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Defer("gallery:reconcile-transfer:deferred", 0, "NAS unknown");
        // Real user-owned P0 operations may not be retired accidentally.
        journal.Put("gallery:file-transfer:real", "gallery-transfer-v1",
            "{\"Sources\":[\"source.jpg\"],\"Destination\":\"target\",\"Move\":true}",
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Put("catalog:complete-scan:real", "manual-folder-scan-v1",
            "{\"Directory\":\"S:\\\\Archives\"}",
            SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);

        if (journal.RetireLegacyTransferReconciliationPackages() != 3 ||
            journal.RetireLegacyTransferReconciliationPackages() != 0)
            throw new Exception("Legacy P0 repair probes were not retired once.");
        var remaining = new DurablePackageJournal(database).Pending();
        if (remaining.Count != 2 ||
            !remaining.Any(p => p.Key == "gallery:file-transfer:real") ||
            !remaining.Any(p => p.Key == "catalog:complete-scan:real") ||
            remaining.Any(p => p.Type == "transfer-reconcile-v1"))
            throw new Exception("Legacy probe migration retired a real user package.");
        var details = catalog.PendingRelocationDetails();
        if (details.Count != 2 ||
            details[0].OperationId != firstIntent ||
            details[1].OperationId != secondIntent ||
            details[0].SourcePath != @"S:\originals\first.jpg" ||
            details[1].DestinationPath != @"G:\destination\second.jpg")
            throw new Exception("Retiring P0 probes deleted the original move intents.");

        // Startup after a crash must not restart probes or discard intents.
        database.Initialize();
        if (new DurablePackageJournal(database)
                .RetireLegacyTransferReconciliationPackages() != 0 ||
            new ImageCatalogRepository(database).PendingRelocationIds().Count != 2 ||
            new DurablePackageJournal(database).DueDeferredKeys().Any(key =>
                key.StartsWith("gallery:reconcile-transfer:", StringComparison.Ordinal)))
            throw new Exception("Legacy reconciliation became runnable again on restart.");

        journal.SetState("gallery:reconcile-transfer:running", "completed", 1);
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM scheduler_packages
             WHERE package_type='transfer-reconcile-v1' AND state='failed'
               AND error LIKE '%manuell geprüft%';
            """;
        if (Convert.ToInt32(command.ExecuteScalar()) != 3)
            throw new Exception("Late callbacks resurrected a retired transfer probe.");
    }

    private static void DurableSchedulerPrioritySurvivesRestart()
    {
        using var sandbox = new Sandbox();
        var (database, _, _) = sandbox.Prepare();
        var journal = new DurablePackageJournal(database);
        journal.Put("older", "test-case", "{}", SchedulerPriority.ManualAction,
            SchedulerWorkKind.Catalog);
        journal.Put("background", "test-case", "{}",
            SchedulerPriority.Background, SchedulerWorkKind.CatalogScan);
        journal.Put("newer", "test-case", "{}", SchedulerPriority.ManualAction,
            SchedulerWorkKind.Catalog);
        journal.SetState("older", "running", 2);
        journal.SetState("newer", "running", 1);

        // A delayed checkpoint write must never rewind already durable work.
        journal.SetState("older", "running", 1);
        if (journal.Pending().Single(x => x.Key == "older").CompletedSteps != 2)
            throw new Exception("Delayed checkpoint rewound the durable cursor.");

        // Late writes from a retired worker cannot revive a terminal record.
        journal.Put("terminal", "test-case", "{}",
            SchedulerPriority.Background, SchedulerWorkKind.CatalogScan);
        journal.SetState("terminal", "completed", 0);
        journal.SetState("terminal", "running", 1);
        if (journal.Put("terminal", "test-case", "{}",
                SchedulerPriority.Background, SchedulerWorkKind.CatalogScan).State != "completed")
            throw new Exception("Late checkpoint reopened a completed package.");

        // A new journal instance simulates application restart.
        var restored = new DurablePackageJournal(database).Pending();
        // The task manager and executor must display the SAME order:
        // newest manual P0 package first unless the user moves it. This is
        // now persisted explicitly, rather than showing old insertion order.
        if (restored.Count != 3 ||
            restored[0].Key != "newer" ||
            restored[1].Key != "older" ||
            restored[2].Key != "background")
            throw new Exception("Durable journal lost manual P0 dispatch order.");
        if (restored[0].Priority != SchedulerPriority.ManualAction ||
            restored[0].CompletedSteps != 1 ||
            restored[1].CompletedSteps != 2)
            throw new Exception("Durable journal lost original priority or step cursors.");
        // Idempotent re-submission must retain the exact immutable recipe.
        var repeated = journal.Put("older", "test-case", "{}",
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        if (repeated.Priority != SchedulerPriority.ManualAction ||
            repeated.CompletedSteps != 2)
            throw new Exception("Duplicate package lost original cursor.");
        foreach (var conflicting in new (string Type, string Payload,
            SchedulerPriority Priority, SchedulerWorkKind Kind)[]
        {
            ("different-type", "{}", SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog),
            ("test-case", "different-payload", SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog),
            ("test-case", "{}", SchedulerPriority.Background, SchedulerWorkKind.Catalog),
            ("test-case", "{}", SchedulerPriority.ManualAction, SchedulerWorkKind.SourceProbe)
        })
        {
            var rejected = false;
            try
            {
                journal.Put("older", conflicting.Type, conflicting.Payload,
                    conflicting.Priority, conflicting.Kind);
            }
            catch (InvalidOperationException)
            {
                rejected = true;
            }
            if (!rejected)
                throw new Exception("Conflicting durable identity was accepted.");
        }
    }

    private static void DurableSchedulerCursorSurvivesRestart()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (database, _, _) = sandbox.Prepare();
            var firstStepCalls = 0;
            var enteredSecondStep = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SchedulerTaskPackage Build(string key, bool blockSecond)
            {
                var package = new SchedulerTaskPackage(key);
                package.AddStep(_ =>
                {
                    Interlocked.Increment(ref firstStepCalls);
                    return Task.CompletedTask;
                });
                package.AddStep(async token =>
                {
                    if (blockSecond)
                    {
                        enteredSecondStep.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                });
                return package;
            }

            await using (var original = new PCasaScheduler())
            {
                original.EnableDurablePackages(database);
                original.RegisterDurablePackageType("resume-test",
                    (key, _) => Build(key, true));
                var task = original.EnqueueDurablePackageAsync(
                    Build("durable:resume-test", true),
                    "resume-test", "{}", SchedulerPriority.ManualAction);
                await enteredSecondStep.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var saved = new DurablePackageJournal(database).Pending();
                if (saved.Count != 1 || saved[0].CompletedSteps != 1)
                    throw new Exception("Finished first step was not checkpointed.");
                // Dispose simulates a stopped application while step 2 runs.
            }

            await using (var restarted = new PCasaScheduler())
            {
                restarted.EnableDurablePackages(database);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                restarted.RegisterDurablePackageType("resume-test",
                    (key, _) =>
                    {
                        var package = Build(key, false);
                        package.AddStep(_ =>
                        {
                            finished.TrySetResult();
                            return Task.CompletedTask;
                        });
                        return package;
                    });
                var unresolved = restarted.RecoverDurablePackages();
                if (unresolved.Count != 0)
                    throw new Exception("Registered durable package was not restored.");
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
                // The step's signal fires before the scheduler writes its
                // final durable completion record. Wait for that commit before
                // disposing the database-backed worker.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                while (new DurablePackageJournal(database).Pending().Count > 0 &&
                       DateTime.UtcNow < deadline)
                    await Task.Delay(30);
                if (firstStepCalls != 1)
                    throw new Exception("Completed step was repeated after restart.");
            }
            var remaining = new DurablePackageJournal(database).Pending();
            if (remaining.Count != 0)
                throw new Exception("Finished recovered package stayed in durable queue.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void MetadataPhaseAndRemoteIsolation()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, _, _) = sandbox.Prepare();
            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();
            var package = new SchedulerTaskPackage("test:177:tag-phase");
            package.AddStep(async _ =>
            {
                order.Add("intent");
                entered.TrySetResult();
                await release.Task;
            });
            package.AddStep(_ =>
            {
                order.Add("original");
                return Task.CompletedTask;
            });
            scheduler.RegisterDurablePackageType("tag-edit-v2", (_, _) => package);
            var tag = scheduler.EnqueueDurablePackageAsync(package, "tag-edit-v2",
                "{}", SchedulerPriority.ManualAction);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var scan = scheduler.EnqueueAsync("test:177:new", SchedulerPriority.UserAction,
                    _ => { order.Add("new"); return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.CatalogScan);
                release.TrySetResult();
                await Task.WhenAll(tag, scan).WaitAsync(TimeSpan.FromSeconds(15));
                if (!order.SequenceEqual(new[]{"intent","original","new"}))
                    throw new Exception("Manual original metadata propagation did not outrank automatic image discovery.");
            }
            finally { release.TrySetResult(); }

            if (!SourceAvailabilityGate.IsFixedLocalPath(sandbox.Images)) return;
            var remoteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remoteRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remote = new SchedulerTaskPackage("test:177:remote");
            remote.AddStep(async token =>
            {
                using var scope = scheduler.EnterRemoteOriginalStep(@"\\test-nas\photos\blocked.jpg", token);
                if (scope is null) throw new Exception("Remote step did not retain an isolation lease.");
                remoteEntered.TrySetResult();
                await remoteRelease.Task; // Simulates a non-cancellable native write.
            });
            scheduler.RegisterDurablePackageType("test-remote-isolation-v1", (_, _) => remote);
            var remoteTask = scheduler.EnqueueDurablePackageAsync(remote, "test-remote-isolation-v1",
                "{}", SchedulerPriority.Background);
            try
            {
                await remoteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var local = scheduler.EnqueueAsync("test:177:local", SchedulerPriority.UserAction,
                    _ => Task.CompletedTask, workKind: SchedulerWorkKind.CatalogScan,
                    fixedLocalScope: sandbox.Images);
                await local.WaitAsync(TimeSpan.FromSeconds(10));
                if (remoteTask.IsCompleted) throw new Exception("Remote ownership was released prematurely.");
                if (!await scheduler.PauseDurableTaskAsync(remote.Key, waitForSettlement: false)
                    .WaitAsync(TimeSpan.FromSeconds(5)))
                    throw new Exception("Pause was not acknowledged.");
                if (scheduler.ResumeDurableTask(remote.Key))
                    throw new Exception("Paused original started again while its previous write was active.");
            }
            finally { remoteRelease.TrySetResult(); }
            try { await remoteTask.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DirectoryDiscoveryJoinsFilePackage()
    {
        using var sandbox = new Sandbox();
        var (db, root, _) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var directory = Path.Combine(sandbox.Images, "new");
        Directory.CreateDirectory(directory);
        var discovery = new BackgroundFolderChange(root.Id, directory,
            BackgroundFolderChangeKind.ScanDirectory, true);
        var first = folders.AcceptAutomaticChange("test:177:directory", discovery);
        var file = folders.AcceptAutomaticChange("test:177:file",
            new BackgroundFolderChange(root.Id, Path.Combine(directory,"a.jpg"),
                BackgroundFolderChangeKind.ScanFile, false));
        var nested = folders.AcceptAutomaticChange("test:177:nested",
            new BackgroundFolderChange(root.Id, Path.Combine(directory,"nested","b.jpg"),
                BackgroundFolderChangeKind.ScanFile, false));
        var members = folders.ReadFilePackage(root.Id,directory).Files;
        if (members.Count != 2 || !members.Any(x => x.Key == first.Key && x.Change.Recursive) ||
            !members.Any(x=>x.Key == file.Key))
            throw new Exception("Directory discovery did not join the exact file package.");
        var replacement = folders.AcceptAutomaticChange(first.Key, discovery);
        if (folders.CompleteFilePackageMember(root.Id,directory,first) ||
            !folders.CompleteFilePackageMember(root.Id,directory,replacement))
            throw new Exception("Superseded directory revision was acknowledged.");
        if (!folders.CompleteFilePackageMember(root.Id,directory,file) ||
            folders.ReadFilePackage(root.Id,directory).Files.Count != 0 ||
            folders.GetPendingAutomaticChange(nested.Key) is null)
            throw new Exception("Directory completion lost independent nested work.");
    }

    private static void RecursiveWatcherPackageOwnership()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var existingPhoto=Path.Combine(sandbox.Images,"existing.jpg");
        WriteJpeg(existingPhoto);scanner.ScanFile(root,existingPhoto);
        var existingId=new ImageCatalogRepository(db).GetImageId(existingPhoto);
        const string durableKey="207-upgrade-preserve";
        new DurablePackageJournal(db).Put(durableKey,"tag-edit-v2","{}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        var repo=new FolderRepository(db);
        var parent=Path.Combine(sandbox.Images,"new");
        var child=Path.Combine(parent,"child");
        var other=Path.Combine(sandbox.Images,"new-other");
        Directory.CreateDirectory(child);Directory.CreateDirectory(other);
        BackgroundFolderChange DirectoryNotice(string path)=>new(root.Id,path,
            BackgroundFolderChangeKind.ScanDirectory,true){Origins=AutomaticChangeOrigin.WatcherCreated};
        BackgroundFolderChange FileNotice(string path)=>new(root.Id,path,
            BackgroundFolderChangeKind.ScanFile,false,true){Origins=AutomaticChangeOrigin.WatcherChanged};
        // Actual watcher events may arrive child first, then recursive parent.
        var first=repo.AcceptAutomaticChange("207-child-file",FileNotice(Path.Combine(child,"a.jpg")));
        var nested=repo.AcceptAutomaticChange("207-child-dir",DirectoryNotice(child));
        var unrelated=repo.AcceptAutomaticChange("207-unrelated",FileNotice(Path.Combine(other,"b.jpg")));
        var ancestor=repo.AcceptAutomaticChange("207-parent",DirectoryNotice(parent));
        void AssertTree(FolderRepository current)
        {
            var members=current.ReadFilePackage(root.Id,parent).Files;
            if(members.Count!=3||members.Any(m=>FolderRepository.FilePackageDirectory(m.Change)!=parent)||
                current.ReadFilePackage(root.Id,child).Files.Count!=0||
                current.ReadFilePackage(root.Id,other).Files.Single().Revision!=unrelated.Revision||
                !members.Any(m=>m.Key==first.Key&&m.Revision==first.Revision&&m.Change.ForceExifRefresh)||
                !members.Any(m=>m.Key==nested.Key&&m.Revision==nested.Revision)||
                !members.Any(m=>m.Key==ancestor.Key&&m.Revision==ancestor.Revision))
                throw new Exception("Recursive ownership discarded, duplicated or changed durable receipts.");
        }
        AssertTree(repo);
        // Model the exact previous schema with its matching ready marker;
        // also test a falsely current ready marker without the owner column.
        foreach(var marker in new[]{"catalog-schema-ready-v28:","catalog-schema-ready-v30:"})
        {
            using(var sql=db.OpenConnection())using(var cmd=sql.CreateCommand())
            {
                cmd.CommandText="DROP INDEX idx_automatic_change_package; ALTER TABLE automatic_change_jobs DROP COLUMN package_directory;";
                cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version;";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($marker);";
                cmd.Parameters.AddWithValue("$marker",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(db.DatabasePath);
            db.Initialize();db.Initialize();
            repo=new FolderRepository(db);AssertTree(repo);
            if(existingId is null||new ImageCatalogRepository(db).GetImageId(existingPhoto)!=existingId||
               !new DurablePackageJournal(db).Pending().Any(row=>row.Key==durableKey))
                throw new Exception("Package ownership upgrade changed an existing image or durable job.");
        }
        var parentReceipt=repo.GetPendingAutomaticChange(ancestor.Key)!;
        if(!repo.CompleteFilePackageMember(root.Id,parent,parentReceipt))
            throw new Exception("Parent receipt did not acknowledge.");
        var late=repo.AcceptAutomaticChange("207-late",FileNotice(Path.Combine(child,"late.jpg")));
        if(FolderRepository.FilePackageDirectory(late.Change)!=parent)
            throw new Exception("A later file did not join the remaining persistent tree owner.");
        var replacement=repo.AcceptAutomaticChange(first.Key,first.Change);
        var old=repo.ReadFilePackage(root.Id,parent).Files.Single(r=>r.Key==first.Key);
        if(repo.CompleteFilePackageMember(root.Id,parent,first with {Change=old.Change})||
           !repo.CompleteFilePackageMember(root.Id,parent,replacement)||
           repo.ReadFilePackage(root.Id,parent).Files.Count!=2)
            throw new Exception("Recursive owner lost revision fencing or remaining receipts.");
        if(repo.DiscardFilePackages(new[]{(root.Id,parent)})!=2||
           repo.ReadFilePackage(root.Id,other).Files.Single().Revision!=unrelated.Revision)
            throw new Exception("Tree package discard affected an unrelated sibling.");
    }

    private static void SchedulerPriorityOrdering()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();
            var first = scheduler.EnqueueAsync("blocking", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var background = scheduler.EnqueueAsync("later-background", SchedulerPriority.Background,
                _ => { order.Add("background"); return Task.CompletedTask; });
            var user = scheduler.EnqueueAsync("user", SchedulerPriority.UserAction,
                _ => { order.Add("user"); return Task.CompletedTask; });
            release.TrySetResult();
            await Task.WhenAll(first, background, user).WaitAsync(TimeSpan.FromSeconds(5));
            if (!order.SequenceEqual(new[] { "user", "background" }))
                throw new Exception("Queued user action did not outrank background work.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerYieldsToUserAndResumes()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var background = scheduler.EnqueueAsync("long-background",
                SchedulerPriority.Background, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        started.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var userRan = false;
            var user = scheduler.EnqueueAsync("user", SchedulerPriority.Interactive,
                _ => { userRan = true; return Task.CompletedTask; });
            await user.WaitAsync(TimeSpan.FromSeconds(5));
            await background.WaitAsync(TimeSpan.FromSeconds(5));
            if (!userRan || attempts != 2 || background.IsCanceled)
                throw new Exception("Background job did not yield and resume.");
            if (scheduler.Snapshot().Single(x => x.Key == "long-background").State
                != SchedulerJobState.Completed)
                throw new Exception("Resumed operation was not recorded as completed.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DynamicPackagesResumeLifo()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var trace = new List<string>();
            var firstRunning = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRunning = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAttempts = 0;
            var secondAttempts = 0;

            var oldest = new SchedulerTaskPackage("test:package:oldest");
            oldest.AddStep(_ =>
            {
                trace.Add("oldest:first-step");
                return Task.CompletedTask;
            });
            oldest.AddStep(async token =>
            {
                if (Interlocked.Increment(ref firstAttempts) == 1)
                {
                    firstRunning.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                trace.Add("oldest:resumed");
            });
            var first = scheduler.EnqueuePackageAsync(
                oldest, SchedulerPriority.ManualAction);
            await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var second = new SchedulerTaskPackage("test:package:second");
            second.AddStep(async token =>
            {
                if (Interlocked.Increment(ref secondAttempts) == 1)
                {
                    secondRunning.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                trace.Add("second:resumed");
            });
            var middle = scheduler.EnqueuePackageAsync(
                second, SchedulerPriority.ManualAction);
            await secondRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var latest = new SchedulerTaskPackage("test:package:latest");
            latest.AddStep(_ =>
            {
                trace.Add("latest");
                return Task.CompletedTask;
            });
            var last = scheduler.EnqueuePackageAsync(
                latest, SchedulerPriority.ManualAction);

            await Task.WhenAll(first, middle, last).WaitAsync(TimeSpan.FromSeconds(10));
            var expected = new[]
            {
                "oldest:first-step", "latest",
                "second:resumed", "oldest:resumed"
            };
            if (!trace.SequenceEqual(expected) ||
                oldest.CompletedSteps != 2 ||
                second.CompletedSteps != 1 || latest.CompletedSteps != 1)
                throw new Exception(
                    "Manual LIFO order or completed-step checkpoint violated: " +
                    string.Join(", ", trace));
        }
        Check().GetAwaiter().GetResult();
    }

    private static void NewerManualProbeSuspendsOlderPackage()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var olderStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var probeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var trace = new List<string>();
            var attempts = 0;

            var older = new SchedulerTaskPackage("test:older-manual");
            older.AddStep(async token =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    olderStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                trace.Add("older resumed");
            });
            var olderTask = scheduler.EnqueuePackageAsync(
                older, SchedulerPriority.ManualAction);
            await olderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var newerTask = scheduler.EnqueueAsync(
                "test:newer-manual-probe", SchedulerPriority.ManualAction,
                async token =>
                {
                    probeStarted.TrySetResult();
                    await releaseProbe.Task.WaitAsync(token);
                    trace.Add("newer completed");
                }, workKind: SchedulerWorkKind.SourceProbe);
            try
            {
                await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                if (trace.Count != 0 || olderTask.IsCompleted)
                    throw new Exception("Older manual package resumed during newer source probe.");
            }
            finally { releaseProbe.TrySetResult(); }

            await Task.WhenAll(newerTask, olderTask).WaitAsync(TimeSpan.FromSeconds(10));
            if (!trace.SequenceEqual(["newer completed", "older resumed"]) ||
                attempts != 2)
                throw new Exception("Manual LIFO order crossed scheduler lane boundaries.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ScannerCheckpointRetainsEnumeration()
    {
        using var sandbox = new Sandbox();
        for (var i = 0; i < 3; i++)
        {
            var dir = Path.Combine(sandbox.Images, $"Folder-{i:D2}");
            Directory.CreateDirectory(dir);
            WriteJpeg(Path.Combine(dir, $"photo-{i:D2}.jpg"));
        }
        var (db, root, scanner) = sandbox.Prepare();
        using var resume = new FolderScanner.ScanResumeState();
        using var cancellation = new CancellationTokenSource();
        var interrupted = false;
        var callback = new InlineProgress<ScanProgress>(progress =>
        {
            if (interrupted || progress.DiscoveredPhotoFolderId is null) return;
            interrupted = true;
            cancellation.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, recursive: true,
                progress: callback, cancellationToken: cancellation.Token,
                resume: resume);
            throw new Exception("A scan ignored the explicit yield.");
        }
        catch (OperationCanceledException) when (interrupted) { }

        if (resume.CommittedFiles != 1 ||
            new ImageCatalogRepository(db).CountAll() != 1)
            throw new Exception("First image/scan cursor was not committed before yield.");

        var result = scanner.ScanDirectory(root, root.LocalPath, recursive: true,
            resume: resume);
        if (result.ImageFilesSeen != 3 ||
            new ImageCatalogRepository(db).CountAll() != 3)
            throw new Exception(
                "Resumed scan did not continue at its previous file; counted " +
                result.ImageFilesSeen);
    }


    private static void DurableFileCursorRestartSafe()
    {
        using var sandbox = new Sandbox();
        var directory = Path.Combine(sandbox.Images, "LongFolder");
        Directory.CreateDirectory(directory);
        for (var i = 0; i < 8; i++)
            WriteJpeg(Path.Combine(directory, $"image-{i:D3}.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        using var stop = new CancellationTokenSource();
        var first = new InlineProgress<ScanProgress>(p =>
        {
            if (p.DiscoveredPhotoFolderId is not null) stop.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, first,
                stop.Token, durableInitialImport: true);
            throw new Exception("Test scan did not interrupt mid-folder.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var repository = new FolderRepository(db);
        var state = repository.GetSourceState(root.CanonicalPath)!.Value;
        var epoch = repository.GetScanEpoch(root.CanonicalPath);
        var cursors = repository.GetInitialScanFileCursors(root.Id, state.Generation, epoch);
        if (!cursors.TryGetValue(directory, out var fileName) ||
            fileName != "image-000.jpg")
            throw new Exception("Last committed file cursor was not saved.");

        // The second scan must not read/index image zero again.
        // Removing an already processed file must NOT authorize its deletion
        // from a partial inventory that skipped it on restart.
        File.Delete(Path.Combine(directory, "image-000.jpg"));
        db.Initialize();
        var resumedScanner = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var resumed = resumedScanner.ScanDirectory(root, root.LocalPath, true,
            durableInitialImport: true);
        if (resumed.ImageFilesSeen != 7 || resumed.Failed != 0)
            throw new Exception($"Restart unnecessarily reread images: {resumed.ImageFilesSeen}.");
        if (new ImageCatalogRepository(db).CountAll() != 8)
            throw new Exception("Partial inventory removed an unseen earlier image.");
        if (repository.GetPendingInitialScans().Any(f => f.Id == root.Id))
            throw new Exception("Restarted first import remained pending.");
        resumedScanner.Scan(root);
        if (new ImageCatalogRepository(db).CountAll() != 7)
            throw new Exception("Later full inventory did not reconcile deleted image.");
    }

    private static void BoundedDiagnosticsRotateAndTrim()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "bounded-errors.log");
        var diagnostics = typeof(SourceAvailabilityGate).Assembly.GetType(
            "PCasa.App.Services.PCasaDiagnostics")
            ?? throw new Exception("Diagnostics writer not found.");
        var binding = System.Reflection.BindingFlags.NonPublic |
                      System.Reflection.BindingFlags.Static;
        var write = diagnostics.GetMethod("WriteEntryToPath", binding)
            ?? throw new Exception("Bounded diagnostic log writer missing.");
        const int capacity = 1024 * 1024;
        var message = new string('X', 16500);
        for (var i = 0; i < 224; i++)
            write.Invoke(null, [path, $"sample-{i:D4}: {message}"]);
        var files = new[] {
            path,
            Path.Combine(sandbox.Images, "bounded-errors.1.log"),
            Path.Combine(sandbox.Images, "bounded-errors.2.log")
        };
        if (files.Any(file => !File.Exists(file) ||
            new FileInfo(file).Length > capacity) ||
            files.Sum(file => new FileInfo(file).Length) > 3L * capacity)
            throw new Exception("Diagnostics exceeded its strict 3 MB archive limit.");
        if (!File.ReadAllText(path).Contains("sample-0223:"))
            throw new Exception("Rotating log lost most recent error.");

        var legacy = Path.Combine(sandbox.Images, "legacy.log");
        File.WriteAllText(legacy, string.Concat(
            Enumerable.Repeat("2020-01-01 [Old] " + message + "\n", 200)) +
            "2026-10-31 [Latest] marker\n");
        var trim = diagnostics.GetMethod("TrimOversizedFile", binding)
            ?? throw new Exception("Legacy log trimming method missing.");
        trim.Invoke(null, [legacy]);
        if (new FileInfo(legacy).Length > capacity ||
            !File.ReadAllText(legacy).EndsWith("2026-10-31 [Latest] marker\n"))
            throw new Exception("Old unbounded logs were not trimmed to the most recent content.");
    }

    private static void SkippedImageAdvancesDurableCursor()
    {
        using var sandbox = new Sandbox();
        var corruptDirectory = Path.Combine(sandbox.Images, "A-Broken");
        var goodDirectory = Path.Combine(sandbox.Images, "B-Good");
        Directory.CreateDirectory(corruptDirectory);
        Directory.CreateDirectory(goodDirectory);
        var corrupt = Path.Combine(corruptDirectory, "a-bad.jpg");
        File.WriteAllText(corrupt, "intentionally not a JPEG");
        WriteJpeg(Path.Combine(goodDirectory, "b-good.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        var repo = new FolderRepository(db);
        var state = repo.GetSourceState(root.CanonicalPath)!.Value;
        repo.CompleteInitialScan(root.Id, state.Generation,
            repo.GetScanEpoch(root.CanonicalPath));
        var key = $"manual:test:bad-photo:{root.Id}";
        using var stop = new CancellationTokenSource();
        var callback = new InlineProgress<ScanProgress>(p =>
        {
            if (p.DiscoveredPhotoFolderId is not null &&
                p.CurrentFile?.EndsWith("b-good.jpg", StringComparison.OrdinalIgnoreCase) == true)
                stop.Cancel(); // after committing the next valid photo
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, callback,
                stop.Token, durableScanKey:key);
            throw new Exception("Checkpoint test did not interrupt after valid image.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var saved = repo.BeginOrResumeRegularScan(key, root.Id,
            root.LocalPath, root.CanonicalPath, beginManualEpoch:false);
        if (saved.Checked != 2 ||
            !saved.Completed.Contains(corruptDirectory) ||
            !saved.Cursors.TryGetValue(goodDirectory, out var last) ||
            last != "b-good.jpg")
            throw new Exception(
                "One unreadable photo stopped the persistent cursor or blocked directory completion.");

        // Restart the scanner with no in-memory enumerator. The skipped
        // broken photo must not be re-read and a late successful image must
        // not trigger wholesale re-indexing of the completed directory.
        WriteJpeg(Path.Combine(goodDirectory, "c-new.jpg"));
        db.Initialize();
        var restarted = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var finished = restarted.ScanDirectory(root, root.LocalPath,
            recursive:true, durableScanKey:key);
        if (finished.ImageFilesSeen != 3 || finished.Failed != 0 ||
            new ImageCatalogRepository(db).CountAll() != 3)
            throw new Exception("Restart retried skipped photo or lost confirmed catalog records.");
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM scan_resume_jobs WHERE scan_key=$key;";
        cmd.Parameters.AddWithValue("$key", key);
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
            throw new Exception("Completed scan left behind an automatic retry receipt.");
    }

    private static void RegularScanRestartSafe()
    {
        using var sandbox = new Sandbox();
        var directory = Path.Combine(sandbox.Images, "LongCatalogFolder");
        Directory.CreateDirectory(directory);
        for (var i = 0; i < 9; i++)
            WriteJpeg(Path.Combine(directory, $"photo-{i:D4}.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var generation = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        // This test models an ORDINARY background reconciliation after the
        // root was imported previously. An open first-import receipt is
        // owned by the independent durable initial-import recovery path.
        if (!folders.CompleteInitialScan(root.Id, generation,
                folders.GetScanEpoch(root.CanonicalPath)))
            throw new Exception("Test root was not marked as previously imported.");

        // Two monitored roots must have a fair, persisted round order.
        // The root that finishes first cannot start over while the other
        // root has not yet reached the end, regardless of elapsed days.
        var otherPath = Path.Combine(
            Path.GetDirectoryName(sandbox.Images)!, "OtherPictures");
        Directory.CreateDirectory(otherPath);
        folders.Add(otherPath);
        var other = folders.GetAll().Single(row =>
            string.Equals(row.LocalPath, otherPath, StringComparison.OrdinalIgnoreCase));
        var otherGeneration = folders.GetSourceState(other.CanonicalPath)!.Value.Generation;
        if (!folders.CompleteInitialScan(other.Id, otherGeneration,
                folders.GetScanEpoch(other.CanonicalPath)))
            throw new Exception("Second root did not finish its initial import.");
        // A separate unfinished initial import is NOT a global barrier to
        // idle verification of other fully imported roots. That import may
        // be offline for days while those others remain reachable.
        var pendingPath = Path.Combine(
            Path.GetDirectoryName(sandbox.Images)!, "OfflineOrDelayedFirstImport");
        Directory.CreateDirectory(pendingPath);
        folders.Add(pendingPath);
        var firstImportPending = folders.GetAll().Single(row =>
            string.Equals(row.LocalPath, pendingPath,
                StringComparison.OrdinalIgnoreCase));
        if (!folders.GetPendingInitialScans().Any(row => row.Id == firstImportPending.Id))
            throw new Exception("Unfinished third root has no pending initial import.");

        var now = DateTime.UtcNow;
        var dueBefore = folders.GetDueRootReviewIds(now);
        if (!dueBefore.Contains(root.Id) || !dueBefore.Contains(other.Id) ||
            dueBefore.Contains(firstImportPending.Id))
            throw new Exception(
                "Pending import on an unrelated root blocked already-imported review roots.");

        var key = $"background:inventory:{root.Id}:{generation}:RescanRoot:True:{root.LocalPath}";
        using var stop = new CancellationTokenSource();
        var interrupted = false;
        var first = new InlineProgress<ScanProgress>(progress =>
        {
            if (interrupted || progress.DiscoveredPhotoFolderId is null)
                return;
            interrupted = true;
            stop.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, recursive: true,
                progress: first, cancellationToken: stop.Token,
                durableScanKey: key);
            throw new Exception("Regular inventory ignored cancellation.");
        }
        catch (OperationCanceledException) when (interrupted) { }
        var saved = folders.BeginOrResumeRegularScan(key, root.Id,
            root.LocalPath, root.CanonicalPath, beginManualEpoch: false);
        if (saved.Checked != 1 ||
            !saved.Cursors.TryGetValue(directory, out var fileName) ||
            fileName != "photo-0000.jpg")
            throw new Exception("Automatic inventory did not persist its last committed file.");
        if (folders.GetLastCompletedRootReview(root.Id) is not null)
            throw new Exception("An interrupted root scan was incorrectly marked complete.");
        // Both the taskmanager and floating progress presenter must use the
        // same immutable, confirmed number immediately after a restart.
        if (folders.GetConfirmedRegularScanCount(key) != 1 ||
            new FolderRepository(db).GetConfirmedRegularScanCount("unknown-scan") != 0)
            throw new Exception("Read-only progress was not tied to its durable scan receipt.");
        var pending = folders.GetPendingAutomaticInventories();
        if (pending.Count != 1 || pending[0].ScanKey != key ||
            pending[0].ScanRoot != root.LocalPath)
            throw new Exception("Startup recovery did not find the original unfinished root scan.");

        // Deleting a directory request must remove only its restart
        // identity, leaving both a different request and indexed photos.
        var firstChange = new BackgroundFolderChange(root.Id,
            Path.Combine(directory, "photo-0000.jpg"), BackgroundFolderChangeKind.ScanFile, false)
            {DiagnosticReason="Watcher.Created"};
        var secondChange = firstChange with { Path = Path.Combine(directory, "photo-0001.jpg"),
            DiagnosticReason="Watcher.Changed" };
        var accepted = folders.AcceptAutomaticChange("first", firstChange);
        var second = folders.AcceptAutomaticChange("second", secondChange);
        var latest = folders.AcceptAutomaticChange("first", firstChange with
            {ForceExifRefresh=true,DiagnosticReason="Watcher.Changed"});
        var reopened = new FolderRepository(db);
        var persisted = reopened.GetPendingAutomaticChanges();
        // Interruption or late publication resolves the newest accepted
        // revision without changing the original FIFO rank.
        var resumedReceipt = reopened.GetPendingAutomaticChange("first");
        if (resumedReceipt is null || resumedReceipt.Revision != latest.Revision ||
            resumedReceipt.Order != accepted.Order || !resumedReceipt.Change.ForceExifRefresh ||
            resumedReceipt.Change.Origins!=(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.WatcherChanged) ||
            persisted[1].Change.Origins!=AutomaticChangeOrigin.WatcherChanged ||
            reopened.GetPendingAutomaticChange("nonexistent") is not null)
            throw new Exception("Watcher retry did not resolve the current accepted receipt.");
        if (persisted.Count != 2 || persisted[0].Key != "first" ||
            latest.Order != accepted.Order || second.Order <= accepted.Order ||
            latest.Revision == accepted.Revision || !persisted[0].Change.ForceExifRefresh ||
            folders.RetireAutomaticChange("first", accepted.Revision) ||
            !folders.RetireAutomaticChange("first", latest.Revision) ||
            reopened.GetPendingAutomaticChange("first") is not null ||
            !folders.RetireAutomaticChange("second"))
            throw new Exception("Automatic FIFO acceptance, recovery or revision-safe acknowledgement failed.");

        // Legacy individual receipts form an exact-directory package.
        var f1=folders.AcceptAutomaticChange("file-package-1",firstChange);
        var f2=folders.AcceptAutomaticChange("file-package-2",secondChange);
        var nested=folders.AcceptAutomaticChange("file-package-nested",firstChange with
            {Path=Path.Combine(directory,"nested","photo.jpg")});
        var removed=folders.AcceptAutomaticChange("file-package-remove",firstChange with
            {Path=Path.Combine(directory,"removed.jpg"),Kind=BackgroundFolderChangeKind.RemovePath,
             Origins=AutomaticChangeOrigin.WatcherRemoved});
        var mixed=folders.ReadFilePackage(root.Id,directory);
        if(mixed.Files.Count!=3||mixed.Files.Single(f=>f.Key==removed.Key).Change.Kind!=BackgroundFolderChangeKind.RemovePath)
            throw new Exception("Removal did not join the existing exact-directory package.");
        folders.RetireAutomaticChange(removed.Key,removed.Revision);
        var initialPackage=folders.ReadFilePackage(root.Id,directory);
        if(initialPackage.Completed!=0||initialPackage.Files.Count!=2)
            throw new Exception("File package does not use exact directory membership.");
        var replacement=folders.AcceptAutomaticChange(f1.Key,firstChange with {ForceExifRefresh=true});
        if(folders.CompleteFilePackageMember(root.Id,directory,f1)||
            !folders.CompleteFilePackageMember(root.Id,directory,replacement))
            throw new Exception("File package acknowledged a superseded revision.");
        var resumedPackage=new FolderRepository(db).ReadFilePackage(root.Id,directory);
        if(resumedPackage.Completed!=1||resumedPackage.Order!=f1.Order||resumedPackage.Files.Single().Key!=f2.Key)
            throw new Exception("File package lost persistent per-file progress.");
        var extra=folders.AcceptAutomaticChange("file-package-extra",firstChange);
        var extended=folders.ReadFilePackage(root.Id,directory);
        if(extended.Completed!=1||extended.Files.Count!=2)
            throw new Exception("New files do not join the waiting package.");
        folders.FinishFilePackage(root.Id,directory,discard:true);
        if(folders.ReadFilePackage(root.Id,directory).Files.Count!=0||
            folders.GetPendingAutomaticChange(nested.Key) is null)
            throw new Exception("Deleting a package removed unrelated nested work.");
        folders.RetireAutomaticChange(nested.Key);
        // Final-member completion resets the persisted progress for a
        // subsequent, unrelated notification, even across a crash.
        var last=folders.AcceptAutomaticChange("file-package-final",firstChange with
            {Kind=BackgroundFolderChangeKind.RemovePath,Origins=AutomaticChangeOrigin.WatcherRemoved});
        if(!folders.CompleteFilePackageMember(root.Id,directory,last))
            throw new Exception("Final package member was not acknowledged.");
        var later=folders.AcceptAutomaticChange("file-package-later",firstChange);
        if(folders.ReadFilePackage(root.Id,directory).Completed!=0)
            throw new Exception("Completed package progress leaked into a later request.");
        folders.FinishFilePackage(root.Id,directory,discard:true);
        // Two observations of one path may be acknowledged in one transaction,
        // but the newer accepted revision must survive.
        var oldScan=folders.AcceptAutomaticChange("mixed-scan",firstChange);
        var oldRemove=folders.AcceptAutomaticChange("mixed-remove",firstChange with
            {Kind=BackgroundFolderChangeKind.RemovePath});
        var newScan=folders.AcceptAutomaticChange(oldScan.Key,firstChange with {ForceExifRefresh=true});
        if(folders.CompleteFilePackageMembers(root.Id,directory,new[]{oldScan,oldRemove})!=1||
           folders.GetPendingAutomaticChange(oldRemove.Key) is not null||
           folders.GetPendingAutomaticChange(newScan.Key)?.Revision!=newScan.Revision||
           folders.ReadFilePackage(root.Id,directory).Completed!=1)
            throw new Exception("Grouped completion acknowledged a newer revision or lost progress.");
        if(folders.CompleteFilePackageMembers(root.Id,directory,new[]{newScan})!=1||
           folders.ReadFilePackage(root.Id,directory).Completed!=0)
            throw new Exception("Grouped completion failed to reset the finished package.");
        try
        {
            folders.AcceptAutomaticChange("internal-stage",firstChange with
                {Path=Path.Combine(directory,".pcasa-metadata-"+Guid.NewGuid().ToString("N")+".jpg")});
            throw new Exception("Internal metadata stage accepted as a job.");
        }
        catch(ArgumentException) {}
        // Legacy rows predate the reserved-name admission rule.
        var obsoletePath=Path.Combine(directory,".pcasa-metadata-"+Guid.NewGuid().ToString("N")+".jpg");
        using(var sql=db.OpenConnection())using(var insert=sql.CreateCommand())
        {
            insert.CommandText="""
                INSERT INTO automatic_change_jobs(task_key,monitored_folder_id,local_path,kind,recursive,force_exif_refresh,revision,origin_mask)
                VALUES('old-stage',$root,$path,$kind,0,0,'legacy',0);
                """;
            insert.Parameters.AddWithValue("$root",root.Id);
            insert.Parameters.AddWithValue("$path",obsoletePath);
            insert.Parameters.AddWithValue("$kind",(int)BackgroundFolderChangeKind.RemovePath);
            insert.ExecuteNonQuery();
        }
        var legitimate=folders.AcceptAutomaticChange("legitimate-removal",firstChange with
            {Kind=BackgroundFolderChangeKind.RemovePath});
        var remaining=folders.RetireInternalAutomaticChanges(folders.GetPendingAutomaticChanges());
        if(remaining.Any(f=>f.Key=="old-stage")||folders.GetPendingAutomaticChange("old-stage") is not null||
           folders.GetPendingAutomaticChange(legitimate.Key)?.Revision!=legitimate.Revision)
            throw new Exception("Stage cleanup removed legitimate work or left a reserved receipt.");
        folders.RetireAutomaticChange(legitimate.Key,legitimate.Revision);

        var directoryKey = $"background:inventory:{root.Id}:{generation}:ScanDirectory:True:{directory}";
        folders.BeginOrResumeRegularScan(directoryKey, root.Id, directory,
            root.CanonicalPath, beginManualEpoch: false);
        var beforeDeletion = new ImageCatalogRepository(db).CountAll();
        folders.DeleteAutomaticDirectoryInventory(root.Id, directory);
        var surviving = new FolderRepository(db).GetPendingAutomaticInventories();
        if (surviving.Count != 1 || surviving[0].ScanKey != key ||
            new ImageCatalogRepository(db).CountAll() != beforeDeletion)
            throw new Exception("Deleted automatic request survived or changed catalog contents.");

        var obsoleteDir=Path.Combine(root.LocalPath,"vanished");
        var obsoleteKey=$"background:inventory:{root.Id}:{generation}:ScanDirectory:True:{obsoleteDir}";
        var notice=new BackgroundFolderChange(root.Id,obsoleteDir,BackgroundFolderChangeKind.ScanDirectory,true);
        var firstDirectoryNotice=folders.AcceptAutomaticChange("vanished-directory",notice);
        folders.BeginOrResumeRegularScan(obsoleteKey,root.Id,obsoleteDir,root.CanonicalPath,beginManualEpoch:false);
        var newerDirectoryNotice=folders.AcceptAutomaticChange(firstDirectoryNotice.Key,notice);
        if(folders.RetireAbsentDirectoryChange(firstDirectoryNotice.Key,firstDirectoryNotice.Revision,root.Id,obsoleteDir)||
           !folders.GetPendingAutomaticInventories().Any(x=>x.ScanKey==obsoleteKey)||
           folders.GetPendingAutomaticChange(newerDirectoryNotice.Key)?.Revision!=newerDirectoryNotice.Revision)
            throw new Exception("Obsolete directory acknowledgement removed a newer revision or cursor.");
        if(!folders.RetireAbsentDirectoryChange(newerDirectoryNotice.Key,newerDirectoryNotice.Revision,root.Id,obsoleteDir)||
           folders.GetPendingAutomaticChange(newerDirectoryNotice.Key) is not null||
           folders.GetPendingAutomaticInventories().Any(x=>x.ScanKey==obsoleteKey)||
           !folders.GetPendingAutomaticInventories().Any(x=>x.ScanKey==key)||
           new ImageCatalogRepository(db).CountAll()!=beforeDeletion)
            throw new Exception("Missing directory could be recovered again or unrelated data was removed.");

        // A partial directory inventory MUST NOT authorize deletion of the
        // photo that the new process skipped using its persisted cursor.
        File.Delete(Path.Combine(directory, "photo-0000.jpg"));
        db.Initialize();
        if (new FolderRepository(db).GetConfirmedRegularScanCount(key) != 1)
            throw new Exception("Restart discarded the confirmed UI progress count.");
        var nextProcess = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var resumed = nextProcess.ScanDirectory(root, root.LocalPath,
            recursive: true, durableScanKey: key);
        if (resumed.ImageFilesSeen != 9 || resumed.Failed != 0)
            throw new Exception("Restart lost the saved file cursor/count.");
        if (new ImageCatalogRepository(db).CountAll() != 9)
            throw new Exception("Resumed partial inventory deleted an unseen earlier image.");
        if (new FolderRepository(db).GetConfirmedRegularScanCount(key) != 0)
            throw new Exception("Completed scan left an obsolete progress counter.");
        var verified = new FolderRepository(db);
        if (verified.GetLastCompletedRootReview(root.Id) is not DateTime finished ||
            finished < now ||
            !verified.GetVerifiedDirectories(root.Id, generation)
                .ContainsKey(directory))
            throw new Exception("Completed full scan failed to record its root and directory dates.");
        var nextDue = verified.GetDueRootReviewIds(DateTime.UtcNow);
        if (!nextDue.SequenceEqual(new[] { other.Id, root.Id }))
            throw new Exception("Oldest completed folder must be next.");
        if (!verified.GetDueRootReviewIds(now.AddYears(1)).SequenceEqual(nextDue))
            throw new Exception("Clock change altered review order.");
        db.Initialize();
        if (!new FolderRepository(db).GetDueRootReviewIds(now).SequenceEqual(nextDue))
            throw new Exception("Restart lost persistent check sequence.");

        // An incomplete unrelated import must never block further checks.
        var otherEpoch = folders.GetScanEpoch(other.CanonicalPath);
        if (!verified.CompleteRootCheck(other.Id, otherGeneration, otherEpoch))
            throw new Exception("Valid review receipt rejected.");
        if (!verified.GetDueRootReviewIds(now).SequenceEqual(new[] { root.Id, other.Id }))
            throw new Exception("Completed review did not move behind older roots.");
        if (verified.CompleteRootCheck(root.Id, generation + 1,
                folders.GetScanEpoch(root.CanonicalPath)))
            throw new Exception("Superseded source advanced review order.");
        if (!verified.GetDueRootReviewIds(now).SequenceEqual(new[] { root.Id, other.Id }))
            throw new Exception("Failed review changed persistent order.");

        var pendingGeneration = folders.GetSourceState(
            firstImportPending.CanonicalPath)!.Value.Generation;
        if (!folders.CompleteInitialScan(firstImportPending.Id, pendingGeneration,
                folders.GetScanEpoch(firstImportPending.CanonicalPath)))
            throw new Exception("Pending third root failed its initial import.");
        if (!verified.GetDueRootReviewIds(now).SequenceEqual(
                new[] { root.Id, other.Id, firstImportPending.Id }))
            throw new Exception("Completed initial import was not assigned the newest check value.");

        // The verification service must not touch catalog/thumbnail data,
        // even when it finds missing or newly added originals.
        var addedPath = Path.Combine(directory, "new-review.jpg");
        WriteJpeg(addedPath);
        var beforeCheck = new ImageCatalogRepository(db).CountAll();
        var comparison = new CatalogInventoryCheck(db).Check(root,
            Array.Empty<string>(), Array.Empty<string>(), CancellationToken.None);
        if (!comparison.Changes.Any(c => c.Kind == BackgroundFolderChangeKind.ScanFile &&
                c.Path == addedPath) ||
            !comparison.Changes.Any(c => c.Kind == BackgroundFolderChangeKind.RemovePath &&
                c.Path == Path.Combine(directory, "photo-0000.jpg")) ||
            new ImageCatalogRepository(db).CountAll() != beforeCheck)
            throw new Exception("Metadata-only review missed differences or mutated the catalog.");
        if(comparison.Changes.Where(c=>c.Kind==BackgroundFolderChangeKind.RemovePath)
            .Any(c=>c.Origins!=AutomaticChangeOrigin.InventoryRemoved))
            throw new Exception("Inventory removal is missing its persistent cause.");
        // Detected differences must survive a process exit immediately
        // after acknowledging the review, before the UI receives them.
        var epoch = folders.GetScanEpoch(root.CanonicalPath);
        // Interrupt the actual P4 detector after a committed directory
        // boundary and reopen with a NEW in-memory cursor. A file added to
        // the already completed root belongs to the watcher/next round,
        // not to a hidden re-enumeration of that directory.
        using(var paused=new CancellationTokenSource())
        using(var cursor=new FolderScanner.ScanResumeState())
        {
            try
            {
                new CatalogInventoryCheck(db).CheckRoot(root,generation,epoch,[],[],paused.Token,cursor,
                    (_,path)=>
                    {
                        if(!string.Equals(path,FolderExclusionRules.Normalize(root.LocalPath),StringComparison.OrdinalIgnoreCase))return;
                        using var c=db.OpenConnection();using var q=c.CreateCommand();
                        q.CommandText="SELECT COUNT(*) FROM scan_review_frontier WHERE root_id=$id AND completed=1";
                        q.Parameters.AddWithValue("$id",root.Id);
                        if(Convert.ToInt32(q.ExecuteScalar())>0)paused.Cancel();
                    });
                throw new Exception("P4 frontier interruption was ignored.");
            }
            catch(OperationCanceledException) when(paused.IsCancellationRequested){}
        }
        var afterCheckpoint=Path.Combine(root.LocalPath,"after-review-checkpoint.jpg");
        WriteJpeg(afterCheckpoint);
        try
        {
            db.Initialize();
            using var recoveredReviewCursor=new FolderScanner.ScanResumeState();
            var recovered=new CatalogInventoryCheck(db).CheckRoot(root,generation,epoch,[],[],CancellationToken.None,recoveredReviewCursor);
            if(recovered.CheckedFiles!=comparison.CheckedFiles||
                !recovered.Changes.ToHashSet().SetEquals(comparison.Changes)||
                recovered.Changes.Where(c=>c.Kind==BackgroundFolderChangeKind.RemovePath)
                    .Any(c=>c.Origins!=AutomaticChangeOrigin.InventoryRemoved)||
                recovered.Changes.Any(x=>x.Path==afterCheckpoint))
                throw new Exception("P4 frontier did not resume its original directory inventory.");
        }
        finally{File.Delete(afterCheckpoint);}
        // A legacy EXIF audit is a one-time migration, not a startup
        // source scan. Its completion shares the ordinary P4 receipt.
        using(var c=db.OpenConnection())using(var q=c.CreateCommand())
        {
            q.CommandText="INSERT OR IGNORE INTO legacy_exif_audit_pending(root_id) VALUES($id)";
            q.Parameters.AddWithValue("$id",root.Id);q.ExecuteNonQuery();
        }
        var beforeReceipt = verified.GetDueRootReviewIds(now);
        if (verified.CompleteRootCheck(root.Id, generation + 1, epoch,
                comparison.Changes,finishLegacyExifAudit:true) is not null ||
            !verified.LegacyExifAuditPending(root.Id) ||
            verified.GetPendingAutomaticChanges().Count != 0 ||
            !verified.GetDueRootReviewIds(now).SequenceEqual(beforeReceipt))
            throw new Exception("Stale review accepted changes or advanced the check sequence.");
        try
        {
            verified.CompleteRootCheck(root.Id, generation, epoch,
                comparison.Changes.Append(comparison.Changes[0] with
                    { MonitoredFolderId = other.Id }).ToArray(),finishLegacyExifAudit:true);
            throw new Exception("Invalid review change was accepted.");
        }
        catch (ArgumentException) { }
        if (verified.GetPendingAutomaticChanges().Count != 0 ||
            !verified.LegacyExifAuditPending(root.Id) ||
            !verified.GetDueRootReviewIds(now).SequenceEqual(beforeReceipt))
            throw new Exception("Review transaction did not roll back all changes.");
        var committed = verified.CompleteRootCheck(root.Id, generation, epoch,
            comparison.Changes,finishLegacyExifAudit:true);
        if (committed is null || committed.Count != comparison.Changes.Count)
            throw new Exception("Completed review did not accept its discoveries.");
        using(var c=db.OpenConnection())using(var q=c.CreateCommand())
        {
            q.CommandText="SELECT COUNT(*) FROM scan_review_frontier WHERE root_id=$id";
            q.Parameters.AddWithValue("$id",root.Id);
            if(Convert.ToInt32(q.ExecuteScalar())!=0)
                throw new Exception("Completed review did not retire its frontier atomically.");
        }
        db.Initialize();
        var reopenedChanges = new FolderRepository(db).GetPendingAutomaticChanges();
        if (new FolderRepository(db).LegacyExifAuditPending(root.Id) ||
            reopenedChanges.Count != committed.Count ||
            !committed.All(job => reopenedChanges.Any(saved =>
                saved.Key == job.Key && saved.Revision == job.Revision)) ||
            verified.GetDueRootReviewIds(now).Last() != root.Id ||
            new ImageCatalogRepository(db).CountAll() != beforeCheck)
            throw new Exception("Review discoveries and completion did not persist together.");
        foreach (var job in committed)
            verified.RetireAutomaticChange(job.Key, job.Revision);
        // Restore the previous relative order for the retry checks below.
        if (!verified.CompleteRootCheck(other.Id, otherGeneration, otherEpoch) ||
            !verified.CompleteRootCheck(firstImportPending.Id, pendingGeneration,
                folders.GetScanEpoch(firstImportPending.CanonicalPath)))
            throw new Exception("Could not prepare the next verification sequence.");
        File.Delete(addedPath);
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                new CatalogInventoryCheck(db).Check(root, Array.Empty<string>(),
                    Array.Empty<string>(), canceled.Token);
                throw new Exception("Review ignored cancellation.");
            }
            catch (OperationCanceledException) { }
        }

        verified.DeferRootReview(root.Id, generation, now.AddSeconds(10));
        if (verified.GetDueRootReviewIds(now).Contains(root.Id) ||
            !verified.GetDueRootReviewIds(now).Contains(other.Id))
            throw new Exception("Unavailable root blocked another folder.");
        if (!verified.ReleaseRootReviewRetryOnReconnect(root.Id) ||
            verified.GetDueRootReviewIds(now).First() != root.Id)
            throw new Exception("Reconnect did not restore oldest root without advancing it.");

        // The completed inventory releases its checkpoint. A genuinely
        // NEW complete inventory must visit the whole directory and may
        // safely reconcile the removed photo.
        using (var connection = db.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM scan_resume_jobs WHERE scan_key=$key;";
            cmd.Parameters.AddWithValue("$key", key);
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
                throw new Exception("Completed ordinary scan left a stale receipt.");
        }
        var fresh = nextProcess.ScanDirectory(root, root.LocalPath,
            recursive: true, durableScanKey: key);
        if (fresh.ImageFilesSeen != 8 || fresh.Removed != 1 ||
            new ImageCatalogRepository(db).CountAll() != 8)
            throw new Exception("A new full inventory did not reconcile the deleted image.");
    }

    private static void CatalogOwnedDirectoryReconciliation()
    {
        using var sandbox = new Sandbox();
        var dir = Path.Combine(sandbox.Images, "Album");
        Directory.CreateDirectory(dir);
        var removed = Path.Combine(dir, "b.jpg");
        var changed = Path.Combine(dir, "c.jpg");
        WriteJpeg(removed);
        WriteJpeg(changed);
        var (db, root, scanner) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var first = scanner.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:catalog:first", catalogOwnedProgress: true);
        if (first.Updated != 2 ||
            folders.GetFolderImportState(root.Id) is not
                { CataloguedCount: 2, InitialImportComplete: true })
            throw new Exception("Catalog state was not committed by the import.");

        File.Delete(removed);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(-10));
        WriteJpeg(Path.Combine(dir, "a.jpg"));
        db.Initialize();
        var reopened = new FolderRepository(db);
        var scanner2 = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), reopened, new BrowseThumbnailProfileRepository(db));
        var next = scanner2.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:catalog:second", catalogOwnedProgress: true);
        if (next.Updated != 2 || next.Removed != 1 ||
            reopened.GetFolderImportState(root.Id)?.CataloguedCount != 2 ||
            reopened.CountCataloguedInDirectory(dir) != 2)
            throw new Exception("New job failed to reconcile catalog-owned file state.");
        // An old automatic directory receipt may still contain a filename
        // cursor that would hide a newly arrived earlier file. Its identity
        // is retained, but its old progress is deliberately ignored.
        var source = reopened.GetSourceState(root.CanonicalPath)!.Value;
        var automaticKey = $"background:inventory:{root.Id}:{source.Generation}:ScanDirectory:True:{dir}";
        var oldReceipt = reopened.BeginOrResumeRegularScan(automaticKey, root.Id,
            dir, root.CanonicalPath, beginManualEpoch: false);
        if (!reopened.SaveRegularScanFile(automaticKey, dir, "z.jpg", 999,
                source.Generation, oldReceipt.Epoch))
            throw new Exception("Could not seed legacy automatic receipt.");
        // A legacy directory marked complete is equally untrustworthy.
        // Migration must reset both the obsolete count and all such receipts.
        if (!reopened.CompleteRegularScanDirectory(automaticKey, dir, 999,
                source.Generation, oldReceipt.Epoch))
            throw new Exception("Could not seed legacy completed directory.");
        WriteJpeg(Path.Combine(dir, "0.jpg"));
        var recovered = scanner2.ScanDirectory(root, dir, true,
            durableScanKey: automaticKey, catalogOwnedProgress: true);
        if (recovered.Updated != 1 || recovered.ImageFilesSeen != 3 ||
            reopened.GetFolderImportState(root.Id)?.CataloguedCount != 3)
            throw new Exception("Automatic recovery trusted stale filename progress.");
        var repeated = scanner2.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:catalog:third", catalogOwnedProgress: true);
        if (repeated.Updated != 0 || repeated.Removed != 0 ||
            reopened.GetFolderImportState(root.Id)?.CataloguedCount != 3)
            throw new Exception("Unchanged images were reimported or folder count reset.");
    }

    private static void ImportFrontierSurvivesIndependentJobs()
    {
        using var sandbox = new Sandbox();
        var dirs = new[] { Path.Combine(sandbox.Images, "A"), Path.Combine(sandbox.Images, "B") };
        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(dir);
            WriteJpeg(Path.Combine(dir, "photo.jpg"));
        }
        var (db, root, scanner) = sandbox.Prepare();
        var repository = new FolderRepository(db);
        var generation = repository.GetSourceState(root.CanonicalPath)!.Value.Generation;
        using var stop = new CancellationTokenSource();
        string? done = null;
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.VerifiedDirectoryPath is string path && dirs.Contains(path,
                    StringComparer.OrdinalIgnoreCase))
            {
                done = path;
                stop.Cancel();
            }
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, progress, stop.Token,
                durableScanKey: "frontier:test:one", preferFirstPass: true,
                catalogOwnedProgress: true);
            throw new Exception("Expected interrupted import.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (done is null) throw new Exception("No completed directory was reported.");
        var remaining = dirs.Single(dir => !string.Equals(dir, done, StringComparison.OrdinalIgnoreCase));
        var saved = repository.GetImportFrontier(root.Id, generation, root.LocalPath);
        if (saved is null || !saved.SequenceEqual(new[] { remaining }, StringComparer.OrdinalIgnoreCase))
            throw new Exception("Pending frontier did not retain the exact next directory.");
        Directory.Move(done, done + "-moved");
        repository.DeletePendingFirstImport(root.Id);
        var fresh = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var resumed = fresh.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "frontier:test:two", preferFirstPass: true,
            catalogOwnedProgress: true);
        if (resumed.ImageFilesSeen != 1 || new ImageCatalogRepository(db).CountAll() != 2 ||
            repository.GetImportFrontier(root.Id, generation, root.LocalPath) is not { Length: 0 })
            throw new Exception("Independent job did not resume the saved directory frontier.");
    }

    private static void FirstPassDirectorySurvivesJobs()
    {
        using var sandbox = new Sandbox();
        var a = Path.Combine(sandbox.Images, "A-Existing");
        var b = Path.Combine(sandbox.Images, "B-Existing");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        var removed = Path.Combine(a, "photo-001.jpg");
        WriteJpeg(removed);
        WriteJpeg(Path.Combine(a, "photo-002.jpg"));
        WriteJpeg(Path.Combine(b, "photo-001.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var generation = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        folders.CompleteInitialScan(root.Id, generation,
            folders.GetScanEpoch(root.CanonicalPath));

        var initial = scanner.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:first-pass:one", preferFirstPass: true);
        if (initial.ImageFilesSeen != 3 ||
            new ImageCatalogRepository(db).CountAll() != 3)
            throw new Exception("Initial manual first pass did not import three photos.");
        var first = folders.GetDirectoryFirstPass(
            root.Id, generation, root.LocalPath);
        if (!first.Completed.Contains(a) || !first.Completed.Contains(b))
            throw new Exception("Completed directories lost their stable first-pass receipt.");

        // New job using the actual application flags must not revisit
        // catalogued files, even when the old job no longer exists.
        var interruptedDirectory = Path.Combine(sandbox.Images, "Partial");
        Directory.CreateDirectory(interruptedDirectory);
        var existingFile = Path.Combine(interruptedDirectory, "b.jpg");
        WriteJpeg(existingFile);
        scanner.ScanFile(root, existingFile);
        WriteJpeg(Path.Combine(interruptedDirectory, "a.jpg"));
        var continued = scanner.ScanDirectory(root, interruptedDirectory, true,
            durableScanKey: "manual:alpha65:continue", preferFirstPass: true,
            catalogOwnedProgress: true);
        if (continued.ImageFilesSeen != 1 || continued.Updated != 1 ||
            continued.Removed != 0 ||
            !folders.GetDirectoryFirstPass(root.Id, generation, root.LocalPath)
                .Completed.Contains(interruptedDirectory))
            throw new Exception("Actual import path revisited a confirmed file or lost directory state.");
        var frontier = folders.GetImportFrontier(root.Id, generation, interruptedDirectory);
        if (frontier is not { Length: 0 })
            throw new Exception("Completed import scope did not persist an empty traversal.");
        var noRepeat = scanner.ScanDirectory(root, interruptedDirectory, true,
            durableScanKey: "manual:alpha65:new-job", preferFirstPass: true,
            catalogOwnedProgress: true);
        if (noRepeat.ImageFilesSeen != 0)
            throw new Exception("New job reopened a completed first-pass directory.");
        // Isolate the original legacy-mode fixture from the extra files.
        Directory.Delete(interruptedDirectory, true);
        new CatalogRemovalService(db).RemovePath(root.Id, interruptedDirectory);

        // New photographs, changed photographs, and missing-file cleanup are
        // deliberately lower priority than finishing the already indexed
        // directory frontier. A new child directory is still traversed.
        File.Delete(removed);
        WriteJpeg(Path.Combine(a, "photo-003.jpg"));
        var c = Path.Combine(sandbox.Images, "C-Unread");
        Directory.CreateDirectory(c);
        WriteJpeg(Path.Combine(c, "photo-001.jpg"));
        db.Initialize(); // a fresh process uses the same persistent database
        var reopened = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var next = reopened.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:first-pass:two", preferFirstPass: true);
        if (next.ImageFilesSeen != 2 || next.Removed != 0 ||
            new ImageCatalogRepository(db).CountAll() != 5)
            throw new Exception(
                "New manual job must import ONLY new files in completed directories and new subfolders.");
        var repeated = reopened.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:first-pass:three", preferFirstPass: true);
        if (repeated.ImageFilesSeen != 0 ||
            new ImageCatalogRepository(db).CountAll() != 5)
            throw new Exception(
                "Completed first-pass markers reread previously catalogued images.");

        // Background verification does NOT use the fast first-pass hint.
        // It must eventually see late additions and physically removed files.
        var verification = reopened.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "background:first-pass:verify");
        if (verification.ImageFilesSeen != 4 || verification.Removed != 1 ||
            new ImageCatalogRepository(db).CountAll() != 4)
            throw new Exception("Lower-priority full background verification was suppressed.");

        // A changed folder selection/exclusion generation must invalidate all
        // old directory first-pass receipts (not just active job cursors).
        var hidden = Path.Combine(sandbox.Images, "D-Excluded");
        Directory.CreateDirectory(hidden);
        folders.SetExcluded(root.Id, hidden, true);
        var newerGeneration = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        if (newerGeneration == generation ||
            folders.GetDirectoryFirstPass(root.Id, newerGeneration,
                root.LocalPath).Completed.Count != 0)
            throw new Exception("Source-change fence retained obsolete first-pass state.");
        var afterChange = reopened.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: "manual:first-pass:after-source-change",
            preferFirstPass: true);
        if (afterChange.ImageFilesSeen != 4)
            throw new Exception("Changed source generation did not re-inventory its files.");

        // Migration: older incomplete manual scans have job-only receipts.
        // The next manual run must adopt those persisted receipts before
        // the previous job can be cleaned up by its original owner.
        using var oldSandbox = new Sandbox();
        var oldDir = Path.Combine(oldSandbox.Images, "Old");
        Directory.CreateDirectory(oldDir);
        for (var i = 0; i < 3; i++)
            WriteJpeg(Path.Combine(oldDir, $"photo-{i:000}.jpg"));
        var (oldDb, oldRoot, oldScanner) = oldSandbox.Prepare();
        using var stop = new CancellationTokenSource();
        var interrupted = false;
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (interrupted || p.DiscoveredPhotoFolderId is null) return;
            interrupted = true;
            stop.Cancel();
        });
        try
        {
            oldScanner.ScanDirectory(oldRoot, oldRoot.LocalPath, true,
                progress: progress, cancellationToken: stop.Token,
                durableScanKey: "manual:first-pass:legacy");
            throw new Exception("Legacy scan failed to stop after the first image.");
        }
        catch (OperationCanceledException) when (interrupted) { }
        oldDb.Initialize();
        var newScanner = new FolderScanner(new ImageCatalogRepository(oldDb),
            new ThumbnailCache(), new FolderRepository(oldDb),
            new BrowseThumbnailProfileRepository(oldDb));
        var migrated = newScanner.ScanDirectory(oldRoot, oldRoot.LocalPath, true,
            durableScanKey: "manual:first-pass:new-job", preferFirstPass: true);
        if (migrated.ImageFilesSeen != 2 ||
            new ImageCatalogRepository(oldDb).CountAll() != 3)
            throw new Exception(
                "A new manual job did not adopt the previous job's committed cursor.");
    }

    private static void DurableInitialImportRestartSafe()
    {
        using var sandbox = new Sandbox();
        var paths = Enumerable.Range(0, 3).Select(i =>
        {
            var dir = Path.Combine(sandbox.Images, $"Batch-{i:D2}");
            Directory.CreateDirectory(dir);
            var photo = Path.Combine(dir, $"photo-{i:D2}.jpg");
            WriteJpeg(photo);
            return photo;
        }).ToArray();
        var (db, root, scanner) = sandbox.Prepare();
        using var cancellation = new CancellationTokenSource();
        var discovered = 0;
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.DiscoveredPhotoFolderId is null) return;
            if (++discovered == 2) cancellation.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, progress,
                cancellation.Token, durableInitialImport: true);
            throw new Exception("First-import interruption was ignored.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

        var repository = new FolderRepository(db);
        var state = repository.GetSourceState(root.CanonicalPath)!.Value;
        var done = repository.GetCompletedInitialScanDirectories(
            root.Id, state.Generation, repository.GetScanEpoch(root.CanonicalPath));
        if (!done.Contains(Path.GetDirectoryName(paths[0])!) ||
            done.Contains(Path.GetDirectoryName(paths[1])!))
            throw new Exception("Directory completion was not checkpointed at a safe boundary.");

        // The completed directory is not re-inventoried by a restarted first
        // import. A file removed while PCasa was closed must NOT be pruned by
        // an incomplete/mixed inventory. A later full scan owns reconciliation.
        File.Delete(paths[0]);
        db.Initialize();
        var afterRestart = new FolderScanner(new ImageCatalogRepository(db),
            new ThumbnailCache(), new FolderRepository(db),
            new BrowseThumbnailProfileRepository(db));
        var result = afterRestart.ScanDirectory(root, root.LocalPath, true,
            durableInitialImport: true);
        if (result.Failed != 0 ||
            repository.GetPendingInitialScans().Any(folder => folder.Id == root.Id))
            throw new Exception("Restarted first import did not complete.");
        if (new ImageCatalogRepository(db).CountAll() != 3)
            throw new Exception("Restart accidentally deleted a checkpointed image.");
        afterRestart.Scan(root);
        if (new ImageCatalogRepository(db).CountAll() != 2)
            throw new Exception("Subsequent complete scan failed to reconcile missing file.");
    }

    private static void ScanEpochSupersessionRetainsCursor()
    {
        using var sandbox = new Sandbox();
        for (var i = 0; i < 3; i++)
            WriteJpeg(Path.Combine(sandbox.Images, $"kept-{i}.jpg"));
        var obsolete = Path.Combine(sandbox.Images, "obsolete.jpg");
        WriteJpeg(obsolete);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 4);
        File.Delete(obsolete);

        using var resume = new FolderScanner.ScanResumeState();
        using var interruption = new CancellationTokenSource();
        var paused = false;
        var progress = new InlineProgress<ScanProgress>(scan =>
        {
            if (paused || scan.CurrentFile is null || !scan.PreviewCommitted) return;
            paused = true;
            interruption.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, recursive: true,
                progress: progress, cancellationToken: interruption.Token, resume: resume);
            throw new Exception("Scanner ignored the requested checkpoint.");
        }
        catch (OperationCanceledException) when (paused) { }
        if (resume.CommittedFiles != 1)
            throw new Exception("Scanner checkpoint was not retained.");

        var folders = new FolderRepository(db);
        var sourceGeneration = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        var previousEpoch = folders.GetScanEpoch(root.CanonicalPath);
        if (folders.BeginManualScan(root.CanonicalPath) != previousEpoch + 1 ||
            folders.GetSourceState(root.CanonicalPath)!.Value.Generation != sourceGeneration)
            throw new Exception("Manual scan incorrectly invalidated source membership.");

        var resumed = scanner.ScanDirectory(root, root.LocalPath,
            recursive: true, resume: resume);
        if (resumed.ImageFilesSeen != 3 || resumed.Removed != 0)
            throw new Exception("Superseded scan restarted files or pruned using stale inventory.");
        Require(db, 4);

        var latest = scanner.Scan(root);
        if (latest.Removed != 1) 
            throw new Exception("Newest complete inventory failed to reconcile missing paths.");
        Require(db, 3);
    }

    private static void SourceChangeRejectsOldScanCheckpoint()
    {
        using var sandbox = new Sandbox();
        for (var i = 0; i < 3; i++)
            WriteJpeg(Path.Combine(sandbox.Images, $"source-{i}.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        using var resume = new FolderScanner.ScanResumeState();
        using var cancellation = new CancellationTokenSource();
        var interrupted = false;
        var callback = new InlineProgress<ScanProgress>(scan =>
        {
            if (interrupted || scan.CurrentFile is null || !scan.PreviewCommitted) return;
            interrupted = true;
            cancellation.Cancel();
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, callback,
                cancellation.Token, resume);
            throw new Exception("Scanner ignored the yield checkpoint.");
        }
        catch (OperationCanceledException) when (interrupted) { }
        if (resume.CommittedFiles != 1)
            throw new Exception("Expected one committed file before source change.");

        var excluded = Path.Combine(root.LocalPath, "excluded-later");
        Directory.CreateDirectory(excluded);
        new FolderRepository(db).SetExcluded(root.Id, excluded, true);
        var rejected = false;
        try { scanner.ScanDirectory(root, root.LocalPath, true, resume: resume); }
        catch (OperationCanceledException) { rejected = true; }
        if (!rejected || resume.CommittedFiles != 0)
            throw new Exception("Old source generation silently rescanned from zero.");
        scanner.Scan(root);
        Require(db, 3);
    }

    private static void ScannerYieldBeforeSourceLockDoesNotDoubleCount()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var photo = Path.Combine(sandbox.Images, "blocked-source.jpg");
            WriteJpeg(photo);
            var (db, root, scanner) = sandbox.Prepare();
            using var checkpoint = new FolderScanner.ScanResumeState();
            using var cancel = new CancellationTokenSource();
            var locked = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = Task.Run(() =>
            {
                lock (SourceFileLocks.ForPath(photo))
                {
                    locked.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                }
            });
            try
            {
                await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var worker = Task.Run(() =>
                    scanner.ScanDirectory(root, root.LocalPath, recursive: true,
                        cancellationToken: cancel.Token, resume: checkpoint));
                // The worker may still be enumerating. Cancellation before or
                // during Enter must preserve CurrentFile without counting it.
                await Task.Delay(50);
                cancel.Cancel();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("Scanner ignored an interrupted source lock.");
                }
                catch (OperationCanceledException) { }
            }
            finally
            {
                release.TrySetResult();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (checkpoint.CommittedFiles != 0)
                throw new Exception("Interrupted source was counted before commit.");
            var result = scanner.ScanDirectory(root, root.LocalPath, true,
                resume: checkpoint);
            if (result.ImageFilesSeen != 1 || result.Updated != 1)
                throw new Exception("Resumed source was skipped or counted twice.");
            Require(db, 1);
        }
        Check().GetAwaiter().GetResult();
    }

    private static void PairedSourceLocksAreOrdered()
    {
        static async Task Check()
        {
            var source = Path.Combine(Path.GetTempPath(), "pcasa-pair-" +
                Guid.NewGuid().ToString("N") + "-source.jpg");
            var target = source + "-target.jpg";
            using var token = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var firstReady = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Task.Run(() =>
            {
                using (SourceFileLocks.EnterPair(source, target, token.Token))
                {
                    firstReady.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }
            });
            try
            {
                await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var secondStarted = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var secondAcquired = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var second = Task.Run(() =>
                {
                    secondStarted.TrySetResult();
                    using (SourceFileLocks.EnterPair(target, source, token.Token))
                        secondAcquired.TrySetResult();
                });
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(100);
                if (secondAcquired.Task.IsCompleted)
                    throw new Exception("Destination was not locked with the source.");
                releaseFirst.TrySetResult();
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
                if (!secondAcquired.Task.IsCompleted)
                    throw new Exception("Paired gate acquisition did not resume.");
            }
            finally
            {
                releaseFirst.TrySetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SourceLockWaitCanYield()
    {
        static async Task Check()
        {
            var path = Path.Combine(Path.GetTempPath(),
                "pcasa-source-lock-" + Guid.NewGuid().ToString("N") + ".jpg");
            using var cancel = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = SourceFileLocks.ForPath(path);
            var holder = Task.Run(() =>
            {
                lock (gate)
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                }
            });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waiter = Task.Run(() =>
                {
                    waiting.TrySetResult();
                    using (SourceFileLocks.Enter(path, cancel.Token)) { }
                });
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancel.Cancel();
                try
                {
                    await waiter.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("A canceled lock waiter entered a held source.");
                }
                catch (OperationCanceledException) { }
            }
            finally
            {
                release.TrySetResult();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ManualMutationOvertakesYieldingManualScan()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var scanStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var order = new List<string>();
            var scan = scheduler.EnqueueAsync("manual-folder-scan",
                SchedulerPriority.ManualAction, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        scanStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    order.Add("scan resumed");
                }, workKind: SchedulerWorkKind.CatalogScan);
            await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var transfer = scheduler.EnqueueAsync("gallery:file-transfer:must-run-first",
                SchedulerPriority.ManualAction,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    order.Add("file moved");
                    scheduler.ReportProgress("gallery:file-transfer:must-run-first",
                        "Galerie aktualisiert", 1, 1);
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);
            await Task.WhenAll(scan, transfer).WaitAsync(TimeSpan.FromSeconds(5));
            if (!order.SequenceEqual(["file moved", "scan resumed"]) || attempts != 2)
                throw new Exception(
                    "The yielded manual scan re-entered ahead of the requested file mutation.");
            var jobs = scheduler.Snapshot();
            var mutation = jobs.Single(x => x.Key == "gallery:file-transfer:must-run-first");
            if (mutation.State != SchedulerJobState.Completed ||
                mutation.Phase != "Galerie aktualisiert")
                throw new Exception("Manual operation status/progress was not authoritative.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ContactCommitPriorityInheritance()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();
            int attempts=0, commits=0;
            var bulk = new SchedulerTaskPackage("test:bulk-tags");
            bulk.AddStep(async token =>
            {
                if(Interlocked.Increment(ref attempts)==1)
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan,token);
                }
                order.Add("bulk resumed");
            });
            var running=scheduler.EnqueuePackageAsync(bulk,SchedulerPriority.ManualAction);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            const string key="person:contact:test-priority";
            var contact=scheduler.EnqueueAsync(key,SchedulerPriority.Background,token=>
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref commits);
                order.Add("contact");
                return Task.CompletedTask;
            });
            if(contact.IsCompleted||!scheduler.ExpediteQueuedCatalogWork(key))
                throw new Exception("Foreground waiter could not promote queued contact commit.");
            await Task.WhenAll(running,contact).WaitAsync(TimeSpan.FromSeconds(5));
            if(!order.SequenceEqual(["contact","bulk resumed"])||commits!=1||attempts!=2)
                throw new Exception("Contact priority inheritance did not preserve safe LIFO resume.");
            var job=scheduler.Snapshot().Single(x=>x.Key==key);
            if(job.Priority!=SchedulerPriority.ManualAction||job.State!=SchedulerJobState.Completed)
                throw new Exception("Promoted contact lost its original scheduler identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerNestedCatalogStepSharesOwner()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var yieldRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();
            var attempts = 0;
            var owner = scheduler.EnqueueAsync("test:catalog-owner",
                SchedulerPriority.Background, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        using var registration = token.Register(() => yieldRequested.TrySetResult());
                        started.TrySetResult();
                        // A safe file boundary may have to complete a dependent
                        // catalog step even after the owner was asked to yield.
                        await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        await scheduler.EnqueueAsync("test:catalog-dependent",
                            SchedulerPriority.Background,
                            _ =>
                            {
                                order.Add("dependent");
                                return Task.CompletedTask;
                            }, workKind: SchedulerWorkKind.Catalog)
                            .WaitAsync(TimeSpan.FromSeconds(5));
                        token.ThrowIfCancellationRequested();
                        throw new Exception("Owner did not observe its requested yield.");
                    }
                    order.Add("resumed");
                }, workKind: SchedulerWorkKind.CatalogScan);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var competitor = scheduler.EnqueueAsync("test:catalog-competitor",
                SchedulerPriority.ManualAction, _ =>
                {
                    order.Add("competitor");
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);
            try
            {
                await yieldRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (competitor.IsCompleted)
                    throw new Exception("A different catalog owner crossed the safe boundary.");
            }
            finally { release.TrySetResult(); }
            await Task.WhenAll(owner, competitor).WaitAsync(TimeSpan.FromSeconds(10));
            if (attempts != 2 ||
                !order.SequenceEqual(["dependent", "competitor", "resumed"]))
                throw new Exception("Dependent catalog work did not preserve owner and queue order.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerInteractivePreemptsUserWork()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var firstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var user = scheduler.EnqueueAsync("bulk-tag-write", SchedulerPriority.UserAction,
                async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        firstRun.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                });
            await firstRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var interactiveRan = false;
            var interactive = scheduler.EnqueueAsync("delete-photo", SchedulerPriority.Interactive,
                _ => { interactiveRan = true; return Task.CompletedTask; });
            await Task.WhenAll(user, interactive).WaitAsync(TimeSpan.FromSeconds(5));
            if (!interactiveRan || attempts != 2)
                throw new Exception("Interactive work failed to preempt user bulk work.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerEnqueueDoesNotProbeSource()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = scheduler.EnqueueAsync("block", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var probes = 0;
            var first = scheduler.EnqueueAsync("same-generation", SchedulerPriority.Background,
                _ => Task.CompletedTask, () => { Interlocked.Increment(ref probes); return true; });
            var duplicate = scheduler.EnqueueAsync("same-generation", SchedulerPriority.Background,
                _ => throw new Exception("Coalesced work ran twice."));
            if (probes != 0 || !ReferenceEquals(first, duplicate))
                throw new Exception("Enqueue performed a synchronous source probe.");
            release.TrySetResult();
            await Task.WhenAll(blocker, first).WaitAsync(TimeSpan.FromSeconds(5));
            if (probes == 0) throw new Exception("Execution did not validate the source.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerInteractiveWaitsForSafeBoundary()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = scheduler.EnqueueAsync("blocked-smb", SchedulerPriority.Background,
                async _ => { started.TrySetResult(); await release.Task; });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var ran = false;
                var next = scheduler.EnqueueAsync("remove-folder",
                    SchedulerPriority.Interactive,
                    _ => { ran = true; return Task.CompletedTask; });
                await Task.Delay(400);
                if (ran || next.IsCompleted || worker.IsCompleted)
                    throw new Exception("A second catalog owner bypassed a noninterruptible safe boundary.");
                release.TrySetResult();
                await next.WaitAsync(TimeSpan.FromSeconds(5));
                if (!ran)
                    throw new Exception("Higher priority catalog operation did not run after the boundary.");
            }
            finally
            {
                release.TrySetResult();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerCatalogReadIsIndependent()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scanner = scheduler.EnqueueAsync("offline-network-scan", SchedulerPriority.Background,
                async _ =>
                {
                    started.TrySetResult();
                    await release.Task;
                });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var readCompleted = false;
                var competing = scheduler.EnqueueAsync("newer-user-job",
                    SchedulerPriority.ManualAction, _ => Task.CompletedTask);
                await scheduler.EnqueueAsync("gallery-catalog-read", SchedulerPriority.Interactive,
                    _ =>
                    {
                        readCompleted = true;
                        return Task.CompletedTask;
                    }, workKind: SchedulerWorkKind.CatalogRead).WaitAsync(TimeSpan.FromSeconds(5));
                if (!readCompleted || scanner.IsCompleted || competing.IsCompleted)
                    throw new Exception("UI catalog read waited behind a running or queued catalog job.");
            }
            finally
            {
                release.TrySetResult();
                await scanner.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void StartupBrowseReadSurvivesDurableP0()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var (db, root, _) = sandbox.Prepare();
            var journal = new DurablePackageJournal(db);
            _ = new SchedulerTaskOrderStore(db);
            const string deferredKey = "test:startup-offline-p0";
            journal.Put(deferredKey, "manual-folder-scan-v1",
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Directory = root.LocalPath,
                    MonitoredRootId = root.Id
                }), SchedulerPriority.ManualAction, SchedulerWorkKind.CatalogScan);
            journal.Defer(deferredKey, 0, "Quelle vorübergehend offline",
                TimeSpan.FromMinutes(30));

            await using var scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var manualStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseManual = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var manual = scheduler.EnqueueAsync("test:startup-active-p0",
                SchedulerPriority.ManualAction, async _ =>
                {
                    manualStarted.TrySetResult();
                    await releaseManual.Task;
                }, workKind: SchedulerWorkKind.CatalogScan);
            try
            {
                await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var idleStarted = false;
                var idle = scheduler.EnqueueAsync("test:startup-p4",
                    SchedulerPriority.Idle, _ =>
                    {
                        idleStarted = true;
                        return Task.CompletedTask;
                    }, workKind: SchedulerWorkKind.CatalogScan);
                // The old controller canceled this running view read every
                // 150 ms as soon as another P0 waited. Real SQLite index reads
                // can take longer and would then never publish the gallery.
                var viewStarted = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var rendered = false;
                var firstRead = scheduler.EnqueueAsync("catalog:initial-summary:test",
                    SchedulerPriority.Interactive, async token =>
                    {
                        viewStarted.TrySetResult();
                        await Task.Delay(700, token);
                        rendered = true;
                    }, workKind: SchedulerWorkKind.BrowseRead);
                await viewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var newerManual = scheduler.EnqueueAsync("test:startup-newer-p0",
                    SchedulerPriority.ManualAction, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.CatalogScan);
                await firstRead.WaitAsync(TimeSpan.FromSeconds(5));
                if (newerManual.IsCompleted)
                    throw new Exception("The queued P0 bypassed the occupied manual scan executor.");
                await scheduler.EnqueueAsync("catalog:gallery-index:test",
                    SchedulerPriority.Interactive, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.BrowseRead)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                var thumbnailLoaded = false;
                await scheduler.EnqueueAsync("thumb-page:startup-visible",
                    SchedulerPriority.UserAction, _ =>
                    {
                        thumbnailLoaded = true;
                        return Task.CompletedTask;
                    }, workKind: SchedulerWorkKind.ThumbnailRead)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (!rendered || !thumbnailLoaded ||
                    manual.IsCompleted || idleStarted || idle.IsCompleted)
                    throw new Exception(
                        "Startup gallery blocked by durable P0, interrupted P0, or admitted P4.");
            }
            finally
            {
                releaseManual.TrySetResult();
                if (!journal.Cancel(deferredKey))
                    throw new Exception("Deferred P0 fixture could not be canceled.");
            }
            await manual.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ForegroundUiReadsIgnoreSchedulerBlock()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var original = Path.Combine(sandbox.Images, "foreground.jpg");
            var folderWithoutImages = Path.Combine(sandbox.Images, "NotCatalogued");
            Directory.CreateDirectory(folderWithoutImages);
            WriteJpeg(original);

            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var running = scheduler.EnqueueAsync(
                "test:foreground-blocked-durable-P0", SchedulerPriority.ManualAction,
                async _ =>
                {
                    started.TrySetResult();
                    await release.Task;
                }, workKind: SchedulerWorkKind.CatalogScan);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                // A newer queued P0 can starve both the old viewer and
                // interactive Explorer SourceProbe through scheduler admission.
                var pending = scheduler.EnqueueAsync(
                    "test:foreground-waiting-P0", SchedulerPriority.ManualAction,
                    _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.CatalogScan);

                var foreground = new ForegroundReadService();
                using var cancel = new CancellationTokenSource(
                    TimeSpan.FromSeconds(8));
                var folders = foreground.ReadFoldersAsync(
                    sandbox.Images, cancel.Token);
                var image = new PhotoViewerImageInfo(1, original,
                    "foreground.jpg", 128, 128);
                var rendered = foreground.ReadViewerAsync(
                    original,
                    token => PhotoViewerImageLoader.Load(image, 128, token),
                    cancel.Token);
                await Task.WhenAll(folders, rendered)
                    .WaitAsync(TimeSpan.FromSeconds(8));
                if (rendered.Result.PixelWidth < 1 ||
                    !folders.Result.Any(path =>
                        string.Equals(path, folderWithoutImages,
                            StringComparison.OrdinalIgnoreCase)) ||
                    running.IsCompleted || pending.IsCompleted)
                    throw new Exception(
                        "Viewer or unindexed Explorer folder waited on a blocked " +
                        "durable scheduler package.");
            }
            finally
            {
                release.TrySetResult();
            }
            await running.WaitAsync(TimeSpan.FromSeconds(8));
        }
        Check().GetAwaiter().GetResult();
    }

    private static void DatabaseMaintenancePauseDrainsCatalogWork()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var scan = scheduler.EnqueueAsync("test:maintenance-scan",
                SchedulerPriority.Background, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        entered.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                        finally { yielded.TrySetResult(); }
                    }
                    else resumed.TrySetResult();
                }, workKind: SchedulerWorkKind.CatalogScan);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (await scheduler.AcquireMaintenancePauseAsync()
                .WaitAsync(TimeSpan.FromSeconds(5)))
            {
                if (!yielded.Task.IsCompleted || resumed.Task.IsCompleted)
                    throw new Exception("Maintenance overlapped or restarted a catalog scan.");
                await scheduler.EnqueueAsync("test:maintenance-gallery",
                    SchedulerPriority.Interactive, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.BrowseRead)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (resumed.Task.IsCompleted ||
                    scheduler.Snapshot().Any(job =>
                        job.WorkKind == SchedulerWorkKind.DatabaseBackup))
                    throw new Exception("Maintenance blocked gallery or appeared as a scheduler job.");
            }
            await scan.WaitAsync(TimeSpan.FromSeconds(5));
            if (attempts != 2 || !resumed.Task.IsCompleted)
                throw new Exception("Original scan did not resume after maintenance.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void GalleryPresentationDoesNotCompeteWithCatalogJobs()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var galleryRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var galleryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var review = scheduler.EnqueueAsync("test:review-gallery-independent",
                SchedulerPriority.Idle, async token =>
                {
                    Interlocked.Increment(ref attempts);
                    running.TrySetResult();
                    await release.Task.WaitAsync(token);
                }, workKind: SchedulerWorkKind.CatalogScan);
            try
            {
                await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var gallery = scheduler.EnqueueAsync("test:independent-gallery",
                    SchedulerPriority.Interactive, async token =>
                    {
                        galleryRunning.TrySetResult();
                        await galleryRelease.Task.WaitAsync(token);
                    }, workKind: SchedulerWorkKind.BrowseRead);
                // Admission of a presentation read is synchronous with
                // submission, even while the logical scheduler is occupied.
                // It must not wait for the next journal/controller probe.
                if (scheduler.Snapshot().Single(job =>
                        job.Key == "test:independent-gallery").State != SchedulerJobState.Running)
                    throw new Exception("Gallery admission still depends on scheduler arbitration.");
                await galleryRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var thumbnail = scheduler.EnqueueAsync("test:visible-thumb",
                    SchedulerPriority.Idle, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.ThumbnailRead);
                var catalogRead = scheduler.EnqueueAsync("test:visible-catalog",
                    SchedulerPriority.Idle, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.CatalogRead);
                var viewerRead = scheduler.EnqueueAsync("test:visible-original",
                    SchedulerPriority.Idle, _ => Task.CompletedTask,
                    workKind: SchedulerWorkKind.ViewerRead);
                var facePreview=scheduler.EnqueueAsync("test:visible-face-preview",SchedulerPriority.Interactive,
                    _=>Task.CompletedTask,workKind:SchedulerWorkKind.FacePreviewRead);
                await Task.WhenAll(thumbnail, catalogRead, viewerRead, facePreview)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(300);
                if (attempts != 1 || scheduler.Snapshot().Any(x =>
                    x.Key == "test:review-gallery-independent" &&
                    x.State == SchedulerJobState.YieldRequested))
                    throw new Exception("Independent presentation or catalog reads yielded the active inventory.");
                release.TrySetResult();
                await review.WaitAsync(TimeSpan.FromSeconds(5));
                await scheduler.EnqueueAsync("test:next-review", SchedulerPriority.Idle,
                    _ => Task.CompletedTask, workKind: SchedulerWorkKind.CatalogScan)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                galleryRelease.TrySetResult();
                await gallery.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { release.TrySetResult(); galleryRelease.TrySetResult(); }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerViewerReadIsIndependent()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var catalog = scheduler.EnqueueAsync("catalog-blocker", SchedulerPriority.Interactive,
                async _ => { started.TrySetResult(); await release.Task; });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var loaded = false;
                await scheduler.EnqueueAsync("viewer-original", SchedulerPriority.Interactive,
                    _ => { loaded = true; return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.ViewerRead).WaitAsync(TimeSpan.FromSeconds(5));
                if (!loaded || catalog.IsCompleted)
                    throw new Exception("Viewer read waited behind unrelated catalog work.");
                var faceLoaded=false;
                await scheduler.EnqueueAsync("face-preview-original",SchedulerPriority.Interactive,
                    _=>{faceLoaded=true;return Task.CompletedTask;},workKind:SchedulerWorkKind.FacePreviewRead)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if(!faceLoaded||catalog.IsCompleted)
                    throw new Exception("Face preview waited behind unrelated catalog work.");
                var firstProbe=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseProbe=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var probe=scheduler.EnqueueAsync("interactive-probe-before-face",SchedulerPriority.Interactive,
                    async token=>{firstProbe.TrySetResult();await releaseProbe.Task.WaitAsync(token);},
                    workKind:SchedulerWorkKind.SourceProbe);
                try
                {
                    await firstProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var pendingFace=scheduler.EnqueueAsync("face-after-interactive-probe",SchedulerPriority.Interactive,
                        _=>Task.CompletedTask,workKind:SchedulerWorkKind.FacePreviewRead);
                    releaseProbe.TrySetResult();
                    await Task.WhenAll(probe,pendingFace).WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally{releaseProbe.TrySetResult();}
            }
            finally
            {
                release.TrySetResult();
                await catalog.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void CanceledQueuedThumbnailPageCanBeReloaded()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = scheduler.EnqueueAsync("occupy-thumbnail-a", SchedulerPriority.UserAction,
                async token =>
                {
                    startedA.TrySetResult();
                    await release.Task.WaitAsync(token);
                }, workKind: SchedulerWorkKind.ThumbnailRead);
            var b = scheduler.EnqueueAsync("occupy-thumbnail-b", SchedulerPriority.UserAction,
                async token =>
                {
                    startedB.TrySetResult();
                    await release.Task.WaitAsync(token);
                }, workKind: SchedulerWorkKind.ThumbnailRead);
            try
            {
                await Task.WhenAll(startedA.Task, startedB.Task).WaitAsync(TimeSpan.FromSeconds(5));
                using var pages = new BrowseThumbnailPageCache(scheduler);
                pages.SetIndex(Enumerable.Range(0, 4096)
                    .Select(i => new BrowseThumbnailIndexEntry(
                        10000 + i, 1, 96, "__pcasa_missing_pack__.pack", 0, 1, 100, 100))
                    .ToArray());
                var old = pages.WarmRangeAsync(0, 31);
                pages.UpdateViewport(3200, 3231, 1); // cancel page 0 while still queued
                release.TrySetResult();
                await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
                await old.WaitAsync(TimeSpan.FromSeconds(10));

                // A canceled pre-start job must remove its placeholder from
                // the same page cache; otherwise a revisit never retries.
                var field = typeof(BrowseThumbnailPageCache).GetField("_pages",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)
                    ?? throw new Exception("Expected thumbnail page cache field missing.");
                var entries = field.GetValue(pages) as System.Collections.IDictionary
                    ?? throw new Exception("Thumbnail page storage missing.");
                if (entries.Contains(0))
                    throw new Exception("Canceled pending thumbnail page remained in cache.");
                await pages.WarmRangeAsync(0, 31).WaitAsync(TimeSpan.FromSeconds(10));
                if (!entries.Contains(0))
                    throw new Exception("Canceled thumbnail page cannot be requested again.");
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerManualScanWaitsForSafeBoundary()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var background = scheduler.EnqueueAsync("blocked-network-enumeration",
                SchedulerPriority.Background,
                async _ => { started.TrySetResult(); await release.Task; });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var ran = false;
                var next = scheduler.EnqueueAsync("manual-folder-scan",
                    SchedulerPriority.UserAction,
                    _ => { ran = true; return Task.CompletedTask; });
                await Task.Delay(400);
                if (ran || next.IsCompleted || background.IsCompleted)
                    throw new Exception("A second catalog owner bypassed a noninterruptible safe boundary.");
                release.TrySetResult();
                await next.WaitAsync(TimeSpan.FromSeconds(5));
                if (!ran)
                    throw new Exception("Higher priority catalog operation did not run after the boundary.");
            }
            finally
            {
                release.TrySetResult();
                await background.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerManualWaitsForInitialImportBoundary()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initial = scheduler.EnqueueAsync("initial-import:slow-nas",
                SchedulerPriority.UserAction,
                async _ => { started.TrySetResult(); await release.Task; });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var ran = false;
                var next = scheduler.EnqueueAsync("manual:chosen-directory",
                    SchedulerPriority.ManualAction,
                    _ => { ran = true; return Task.CompletedTask; });
                await Task.Delay(400);
                if (ran || next.IsCompleted || initial.IsCompleted)
                    throw new Exception("A second catalog owner bypassed a noninterruptible safe boundary.");
                release.TrySetResult();
                await next.WaitAsync(TimeSpan.FromSeconds(5));
                if (!ran)
                    throw new Exception("Higher priority catalog operation did not run after the boundary.");
            }
            finally
            {
                release.TrySetResult();
                await initial.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    // In a restored tag series the UI is registered before the durable
    // executor starts. Without this transition event it can display
    // "Warte auf Scheduler" indefinitely while the actual writer is busy.
    private static void SchedulerPublishesRunningManualState()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            const string key = "tags:restored-manual-without-file-progress";
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new System.Collections.Concurrent.ConcurrentQueue<SchedulerJobSnapshot>();
            scheduler.ProgressChanged += status =>
            {
                if (status.Key == key) observed.Enqueue(status);
            };
            var completion = scheduler.EnqueueAsync(key, SchedulerPriority.ManualAction,
                async token =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!observed.Any(status =>
                        status.State == SchedulerJobState.Running &&
                        status.CurrentPath is null))
                    throw new Exception(
                        "A manual worker started but the progress presenter was never told.");
            }
            finally
            {
                release.TrySetResult();
                await completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (!observed.Any(status => status.State == SchedulerJobState.Completed))
                throw new Exception("The scheduler did not publish manual completion.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void InitialImportYieldsToManualTag()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            // A long NAS import is already in progress BEFORE the manual
            // Tag operation arrives. The first run must be canceled at its
            // scheduler boundary, then the SAME job identity resumes.
            var initial = scheduler.EnqueueAsync(
                "initial-import:active-before-tags", SchedulerPriority.Background,
                async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        started.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                }, workKind: SchedulerWorkKind.InitialImport);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var wroteManualTag = false;
            await scheduler.EnqueueAsync(
                "tags:package:preempt-running-first-import",
                SchedulerPriority.ManualAction,
                _ =>
                {
                    wroteManualTag = true;
                    return Task.CompletedTask;
                }).WaitAsync(TimeSpan.FromSeconds(5));
            if (!wroteManualTag)
                throw new Exception("Manual P0 write never started.");
            await initial.WaitAsync(TimeSpan.FromSeconds(5));
            if (attempts != 2)
                throw new Exception(
                    "Running initial import was not canceled and resumed after manual P0.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerManualBypassesBlockedSourceProbe()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var bothStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;
            // Both automatic source-probe workers are held in an OS-like
            // noninterruptible call. Neither may consume foreground capacity.
            var blocked = Enumerable.Range(0, 2).Select(i => scheduler.RunAsync(
                $"blocked-smb-probe-{i}", SchedulerPriority.Background,
                _ =>
                {
                    if (Interlocked.Increment(ref count) == 2)
                        bothStarted.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    return true;
                }, workKind: SchedulerWorkKind.SourceProbe)).ToArray();
            try
            {
                await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var manualProbe = scheduler.RunAsync(
                    "manual-create-folder-probe", SchedulerPriority.ManualAction,
                    _ => true, workKind: SchedulerWorkKind.SourceProbe);
                var interactiveProbe = scheduler.RunAsync(
                    "interactive-expand-folder", SchedulerPriority.Interactive,
                    _ => true, workKind: SchedulerWorkKind.SourceProbe);
                var scan = scheduler.EnqueueAsync(
                    "manual-scan-during-probe", SchedulerPriority.ManualAction,
                    _ => Task.CompletedTask);
                await Task.WhenAll(manualProbe, interactiveProbe, scan)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (blocked.Any(task => task.IsCompleted))
                    throw new Exception(
                        "A foreground action completed only after background probe ended.");
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(blocked).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void ReadOnlyFolderProjectionNeverBlocksInitialImport()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var folderProbeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var finishFolderProbe = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // Model the user's optional folder-tree projection enumerating a
            // slow NAS. SourceProbe remains scheduler-owned but has NO authority
            // to interrupt the durable background catalog scanner.
            var projection = scheduler.RunAsync(
                "folder-tree:scope:readonly",
                SchedulerPriority.Interactive,
                token =>
                {
                    folderProbeStarted.TrySetResult();
                    finishFolderProbe.Task.GetAwaiter().GetResult();
                    token.ThrowIfCancellationRequested();
                    return true;
                }, workKind: SchedulerWorkKind.SourceProbe);
            try
            {
                await folderProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var scanRan = false;
                await scheduler.EnqueueAsync(
                    "catalog:durable-first-import",
                    SchedulerPriority.Background,
                    token =>
                    {
                        token.ThrowIfCancellationRequested();
                        scanRan = true;
                        return Task.CompletedTask;
                    }, workKind: SchedulerWorkKind.CatalogScan)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (!scanRan || projection.IsCompleted)
                    throw new Exception(
                        "Read-only folder visibility scan blocked catalog import.");
            }
            finally
            {
                finishFolderProbe.TrySetResult();
                await projection.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void CanceledAllFoldersScopeRetiresQueuedProbe()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            using var scopeCancellation = new CancellationTokenSource();
            var blockingProbeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBlockingProbe = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = scheduler.EnqueueAsync(
                "test:older-directory-probe", SchedulerPriority.Interactive,
                async _ =>
                {
                    blockingProbeStarted.TrySetResult();
                    await releaseBlockingProbe.Task;
                }, workKind: SchedulerWorkKind.SourceProbe);
            try
            {
                await blockingProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                const string scopedKey = "folder-tree:scope:disabled";
                var unexpectedlyExecuted = false;
                var queued = scheduler.EnqueueAsync(
                    scopedKey, SchedulerPriority.Interactive,
                    _ =>
                    {
                        unexpectedlyExecuted = true;
                        return Task.CompletedTask;
                    },
                    cancellationToken: scopeCancellation.Token,
                    workKind: SchedulerWorkKind.SourceProbe);
                if (!scheduler.Snapshot().Any(x =>
                    x.Key == scopedKey && x.State == SchedulerJobState.Queued))
                    throw new Exception("Dismissed folder probe was not queued.");

                scopeCancellation.Cancel();
                scheduler.CancelPending(scopedKey, SchedulerWorkKind.SourceProbe);
                try
                {
                    await queued.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("Canceled folder visibility job completed instead of being retired.");
                }
                catch (TaskCanceledException) { }

                if (unexpectedlyExecuted || scheduler.Snapshot().Any(x =>
                    x.Key == scopedKey && x.State != SchedulerJobState.Canceled))
                    throw new Exception("Dismissed folder projection stayed active in scheduler.");

                var importRan = false;
                await scheduler.EnqueueAsync(
                    "test:background-image-import", SchedulerPriority.Background,
                    _ => { importRan = true; return Task.CompletedTask; },
                    workKind: SchedulerWorkKind.CatalogScan)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (!importRan)
                    throw new Exception("Image import stalled behind abandoned folder visibility job.");
            }
            finally
            {
                releaseBlockingProbe.TrySetResult();
                await busy.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerManualFolderCreateYieldsScan()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var firstScanStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var scanHeld = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseManual = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var manualStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var scanPasses = 0;
            var scanResumedTooEarly = false;
            var scan = scheduler.EnqueueAsync("test:scan-before-new-folder",
                SchedulerPriority.Background, async token =>
                {
                    var pass = Interlocked.Increment(ref scanPasses);
                    if (pass == 1)
                    {
                        firstScanStarted.TrySetResult();
                        await scanHeld.Task.WaitAsync(token);
                    }
                    else if (!releaseManual.Task.IsCompleted)
                    {
                        scanResumedTooEarly = true;
                    }
                }, workKind: SchedulerWorkKind.CatalogScan);
            try
            {
                await firstScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var create = scheduler.EnqueueAsync("test:create-folder",
                    SchedulerPriority.ManualAction, async token =>
                    {
                        manualStarted.TrySetResult();
                        await releaseManual.Task.WaitAsync(token);
                    }, workKind: SchedulerWorkKind.SourceProbe);
                await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (scan.IsCompleted)
                    throw new Exception("Background scan vanished during folder creation.");
                if (!scheduler.Snapshot().Any(job =>
                    job.Key == "test:scan-before-new-folder" &&
                    job.State is SchedulerJobState.YieldRequested or SchedulerJobState.Queued))
                    throw new Exception("Manual network operation did not yield the scan.");
                releaseManual.TrySetResult();
                await Task.WhenAll(create, scan).WaitAsync(TimeSpan.FromSeconds(5));
                if (scanPasses < 2 || scanResumedTooEarly)
                    throw new Exception("Background scan resumed before manual folder creation finished.");
            }
            finally
            {
                releaseManual.TrySetResult();
                scanHeld.TrySetResult();
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void FolderRemovalWaitsForSafeBoundary()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var imagePath = Path.Combine(sandbox.Images, "original.jpg");
            WriteJpeg(imagePath);
            var (db, root, scanner) = sandbox.Prepare();
            scanner.Scan(root);
            Require(db, 1);

            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var background = scheduler.EnqueueAsync("network-scan", SchedulerPriority.Background,
                async _ => { started.TrySetResult(); await release.Task; });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var remove = scheduler.EnqueueAsync("remove-root", SchedulerPriority.Interactive,
                    _ =>
                    {
                        new FolderRepository(db).Remove(root.Id);
                        return Task.CompletedTask;
                    });
                await Task.Delay(400);
                if (remove.IsCompleted)
                    throw new Exception("Removal overlapped an active catalog owner.");
                Require(db, 1);
                release.TrySetResult();
                await remove.WaitAsync(TimeSpan.FromSeconds(5));
                Require(db, 0);
                if (!File.Exists(imagePath))
                    throw new Exception("Removing monitored folder touched original file.");
            }
            finally
            {
                release.TrySetResult();
                await background.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SourceFileLocksAreScoped()
    {
        var root = Path.Combine(Path.GetTempPath(), "pcasa-source-lock-regression");
        var gateA = SourceFileLocks.ForPath(Path.Combine(root, "A.jpg"));
        object? gateB = null;
        for (var index = 0; index < 4096; index++)
        {
            var candidate = SourceFileLocks.ForPath(Path.Combine(root, $"B-{index}.jpg"));
            if (!ReferenceEquals(candidate, gateA)) { gateB = candidate; break; }
        }
        if (gateB is null) throw new Exception("Every source shares one global gate.");

        lock (gateA)
        {
            // Other file paths must remain accessible on another thread.
            var unrelated = Task.Run(() =>
            {
                lock (gateB) { return true; }
            });
            if (!unrelated.Wait(TimeSpan.FromSeconds(5)) || !unrelated.Result)
                throw new Exception("Unrelated image IO blocked behind a source gate.");

            var sameFileEntered = Task.Run(() =>
            {
                var entered = Monitor.TryEnter(gateA);
                if (entered) Monitor.Exit(gateA);
                return entered;
            }).GetAwaiter().GetResult();
            if (sameFileEntered)
                throw new Exception("Concurrent readers/writers of the same image were not serialized.");
        }
    }

    private static void SchedulerRejectsStaleGeneration()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = scheduler.EnqueueAsync("block", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var current = true;
            var executed = false;
            var stale = scheduler.EnqueueAsync("stale", SchedulerPriority.Background,
                _ => { executed = true; return Task.CompletedTask; }, () => current);
            current = false;
            release.TrySetResult();
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
            try { await stale.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TaskCanceledException) { }
            if (executed || !stale.IsCanceled ||
                scheduler.Snapshot().Last().State != SchedulerJobState.Canceled)
                throw new Exception("Stale queued work was not canceled.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerStableScanIdentityAndRank()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var highStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var highRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0, laterCalls = 0;
            var scan = scheduler.EnqueueAsync("initial:stable", SchedulerPriority.UserAction, async token =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                else
                {
                    resumed.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
            }, workKind: SchedulerWorkKind.InitialImport, queueOrder: 100);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var duplicate = scheduler.EnqueueAsync("initial:stable", SchedulerPriority.UserAction,
                _ => throw new Exception("Duplicate running scan executed."),
                workKind: SchedulerWorkKind.CatalogScan, queueOrder: 100);
            if (!ReferenceEquals(scan, duplicate))
                throw new Exception("Running scan acquired a second scheduler identity.");
            var later = scheduler.EnqueueAsync("automatic:later", SchedulerPriority.UserAction,
                _ => { Interlocked.Increment(ref laterCalls); return Task.CompletedTask; },
                workKind: SchedulerWorkKind.CatalogScan, queueOrder: 101);
            var high = scheduler.EnqueueAsync("manual:high", SchedulerPriority.ManualAction, async token =>
            {
                highStarted.TrySetResult();
                await highRelease.Task.WaitAsync(token);
            });
            await highStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (attempts != 1 || laterCalls != 0 || resumed.Task.IsCompleted)
                throw new Exception("Interrupted scan or later peer overtook the higher-ranked owner.");
            highRelease.TrySetResult();
            await high.WaitAsync(TimeSpan.FromSeconds(5));
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (laterCalls != 0 || attempts != 2)
                throw new Exception("The resumed owner lost its original rank.");
            release.TrySetResult();
            await Task.WhenAll(scan, later).WaitAsync(TimeSpan.FromSeconds(5));
            if (attempts != 2 || laterCalls != 1 ||
                scheduler.Snapshot().Count(job => job.Key == "initial:stable") != 1)
                throw new Exception("The scheduler recreated or repeatedly interrupted a stable identity.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerProducerHandoffRank()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            using var oldCancellation = new CancellationTokenSource();
            using var newCancellation = new CancellationTokenSource();
            var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = scheduler.EnqueueAsync("initial:old", SchedulerPriority.UserAction, async token =>
            {
                oldStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }, cancellationToken: oldCancellation.Token, workKind: SchedulerWorkKind.InitialImport, queueOrder: 100);
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scheduler.TryRequestProducerHandoff("initial:old", new[]{
                    ("initial:old", SchedulerPriority.ManualAction, 1L),
                    ("initial:equal", SchedulerPriority.UserAction, 100L),
                    ("automatic:lower", SchedulerPriority.Background, 1L)}, oldCancellation) ||
                oldCancellation.IsCancellationRequested)
                throw new Exception("A producer interrupted itself or accepted a non-preceding rank.");
            if (!scheduler.TryRequestProducerHandoff("initial:old",
                new[]{("initial:new", SchedulerPriority.UserAction, 99L)}, oldCancellation))
                throw new Exception("A strictly preceding accepted import could not obtain the producer handoff.");
            try { await old.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            var next = scheduler.EnqueueAsync("initial:new", SchedulerPriority.UserAction, async token =>
            {
                newStarted.TrySetResult();
                await release.Task.WaitAsync(token);
            }, cancellationToken: newCancellation.Token, workKind: SchedulerWorkKind.InitialImport, queueOrder: 99);
            await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scheduler.TryRequestProducerHandoff("initial:new",
                new[]{("initial:old", SchedulerPriority.UserAction, 100L)}, newCancellation) ||
                newCancellation.IsCancellationRequested)
                throw new Exception("The interrupted producer tried to displace the very request that preceded it.");
            release.TrySetResult();
            await next.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerCanceledAdmissionDoesNotPreempt()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            using var canceled = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var scan = scheduler.EnqueueAsync("initial:uninterrupted", SchedulerPriority.UserAction, async token =>
            {
                Interlocked.Increment(ref attempts);
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }, workKind: SchedulerWorkKind.InitialImport);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceled.Cancel();
            var ghost = scheduler.EnqueueAsync("manual:canceled", SchedulerPriority.ManualAction,
                _ => throw new Exception("Canceled admission executed."), cancellationToken: canceled.Token);
            try { await ghost.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            release.TrySetResult();
            await scan.WaitAsync(TimeSpan.FromSeconds(5));
            if (!ghost.IsCanceled || attempts != 1)
                throw new Exception("Already canceled work displaced a runnable inventory.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerCoalescesPendingWork()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = scheduler.EnqueueAsync("block", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var executions = 0;
            var first = scheduler.EnqueueAsync("same-key", SchedulerPriority.Background,
                _ => { executions++; return Task.CompletedTask; });
            var duplicate = scheduler.EnqueueAsync("same-key", SchedulerPriority.UserAction,
                _ => { executions++; return Task.CompletedTask; });
            if (!ReferenceEquals(first, duplicate))
                throw new Exception("Duplicate pending work did not share completion.");
            release.TrySetResult();
            await Task.WhenAll(blocker, first, duplicate).WaitAsync(TimeSpan.FromSeconds(5));
            if (executions != 1)
                throw new Exception("Duplicate pending work executed more than once.");
            var record = scheduler.Snapshot().Single(x => x.Key == "same-key");
            if (record.State != SchedulerJobState.Completed ||
                record.Priority != SchedulerPriority.UserAction)
                throw new Exception("Coalesced work did not retain promoted priority.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerShutdownCancelsQueuedWork()
    {
        static async Task Check()
        {
            var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var executed = false;
            var running = scheduler.EnqueueAsync("running", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pending = scheduler.EnqueueAsync("pending", SchedulerPriority.Background,
                _ => { executed = true; return Task.CompletedTask; });
            await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (executed || !running.IsCanceled || !pending.IsCanceled ||
                scheduler.Snapshot().Any(x => x.State is SchedulerJobState.Running or SchedulerJobState.Queued))
                throw new Exception("Scheduler shutdown did not cancel active and pending jobs.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerReplacesCanceledPendingWork()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = scheduler.EnqueueAsync("block", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancellation = new CancellationTokenSource();
            var oldExecuted = false;
            var newExecuted = false;
            var old = scheduler.EnqueueAsync("folder", SchedulerPriority.Background,
                _ => { oldExecuted = true; return Task.CompletedTask; },
                cancellationToken: cancellation.Token);
            cancellation.Cancel();
            var fresh = scheduler.EnqueueAsync("folder", SchedulerPriority.UserAction,
                _ => { newExecuted = true; return Task.CompletedTask; });
            if (ReferenceEquals(old, fresh))
                throw new Exception("Fresh request was merged into canceled request.");
            release.TrySetResult();
            await Task.WhenAll(blocker, fresh).WaitAsync(TimeSpan.FromSeconds(5));
            try { await old.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TaskCanceledException) { }
            if (oldExecuted || !newExecuted || !old.IsCanceled)
                throw new Exception("Canceled work ran or fresh work was lost.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void SchedulerRejectsMidFlightInvalidation()
    {
        static async Task Check()
        {
            await using var scheduler = new PCasaScheduler();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var current = true;
            var job = scheduler.EnqueueAsync("source", SchedulerPriority.Background,
                async token =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                },
                () => current);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            current = false;
            release.TrySetResult();
            try { await job.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TaskCanceledException) { }
            if (!job.IsCanceled ||
                scheduler.Snapshot().Single(x => x.Key == "source").State != SchedulerJobState.Canceled)
                throw new Exception("Invalidated running source was reported as completed.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void Run(string name, Action test, List<string> failures)
    {
        try { test(); Console.WriteLine("PASS: " + name); }
        catch (Exception error)
        {
            failures.Add(name);
            Console.Error.WriteLine($"FAIL: {name}: {error}");
        }
    }

    private static void OldExclusionGenerationDoesNotPrune()
    {
        using var sandbox = new Sandbox();
        var child = Path.Combine(sandbox.Images, "sub");
        Directory.CreateDirectory(child);
        WriteJpeg(Path.Combine(child, "photo.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var folders = new FolderRepository(db);
        var previous = folders.SetExcluded(root.Id, child, true);
        folders.SetExcluded(root.Id, child, false);
        var current = folders.SetExcluded(root.Id, child, true);
        if (previous == current)
            throw new Exception("A repeated exclusion reused its earlier generation.");
        var rejected = false;
        try
        {
            new CatalogRemovalService(db).DetachSubtree(root.Id, child,
                sourceCanonicalPath: root.CanonicalPath, expectedGeneration: previous);
        }
        catch (OperationCanceledException) { rejected = true; }
        if (!rejected) throw new Exception("Stale exclusion cleanup was accepted.");
        Require(db, 1);
        new CatalogRemovalService(db).DetachSubtree(root.Id, child,
            sourceCanonicalPath: root.CanonicalPath, expectedGeneration: current);
        Require(db, 0);
    }

    private static void WatcherDeletionDefersCacheMaintenance()
    {
        using var sandbox = new Sandbox();
        var photo = Path.Combine(sandbox.Images, "photo.jpg");
        WriteJpeg(photo);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var generation = new FolderRepository(db)
            .GetSourceState(root.CanonicalPath)!.Value.Generation;
        var removal = new CatalogRemovalService(db);
        removal.RemovePath(root.Id, photo, sourceCanonicalPath: root.CanonicalPath,
            expectedGeneration: generation, deferCleanup: true);
        Require(db, 0);
        if (!removal.HasPendingMaintenance())
            throw new Exception("Watcher delete did not persist deferred cache cleanup.");
    }

    private static void CompactedPackNamesAreNeverReused()
    {
        // A packed thumbnail reader may hold an open handle to a deleted pack.
        // A new pack must never use that old path for different image bytes.
        var cacheRoot = Path.Combine(Path.GetTempPath(),
            "PCasa-PackIdentity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tiers = new[]
            {
                new PackedThumbnailStore.PreparedThumbnailTier(96,
                    new byte[] { 1, 2, 3 }, 1, 1)
            };
            string original;
            using (var store = new PackedThumbnailStore(cacheRoot))
                original = store.AppendPrepared(tiers).Single().PackFile;
            File.Delete(Path.Combine(cacheRoot, original));
            string replacement;
            using (var store = new PackedThumbnailStore(cacheRoot))
                replacement = store.AppendPrepared(tiers).Single().PackFile;
            if (string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Compacted pack file name was recycled while readers could retain its old handle.");
            if (!File.Exists(Path.Combine(cacheRoot, replacement)))
                throw new Exception("New pack data was not created after reclamation.");
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
                Directory.Delete(cacheRoot, recursive: true);
        }
    }

    private static void ConcurrentAppendDuringCompactionKeepsBothImages()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "first.jpg"));
        WriteJpeg(Path.Combine(sandbox.Images, "second.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);

        var rootDir = Path.Combine(Path.GetDirectoryName(sandbox.Images)!, "ConcurrentPack");
        var packDir = Path.Combine(rootDir, "browse-cache");
        Directory.CreateDirectory(packDir);
        var oldPack = Path.Combine(packDir, "old-pack.pack");
        File.WriteAllBytes(oldPack, new byte[] { 1, 2, 3, 0, 4, 5, 6, 0, 0, 0 });

        long first, second;
        using (var dbConnection = db.OpenConnection())
        using (var cmd = dbConnection.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM images ORDER BY file_name;";
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) throw new Exception("Missing first image.");
                first = reader.GetInt64(0);
                if (!reader.Read()) throw new Exception("Missing second image.");
                second = reader.GetInt64(0);
            }
            cmd.CommandText = """
                UPDATE thumbnail_entries SET pack_file = 'old-pack.pack',
                    byte_offset = 0, byte_length = 3
                WHERE image_id = $id AND tier = 384;
                UPDATE cache_maintenance
                SET cleanup_pending = 1, request_generation = request_generation + 1
                WHERE id = 1;
                """;
            cmd.Parameters.AddWithValue("$id", first);
            cmd.ExecuteNonQuery();
        }

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var maintenance = new CatalogRemovalService(db, rootDir, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Pack append gate timed out.");
        });
        var job = Task.Run(() => maintenance.RunPendingMaintenance());
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
                throw new Exception("Compaction did not observe its first image.");
            // Simulate the second writer appending and committing a valid row
            // to the same original pack while its earlier rows are copied.
            using var dbConnection = db.OpenConnection();
            using var write = dbConnection.CreateCommand();
            write.CommandText = """
                UPDATE thumbnail_entries SET pack_file = 'old-pack.pack',
                    byte_offset = 4, byte_length = 3
                WHERE image_id = $id AND tier = 384;
                """;
            write.Parameters.AddWithValue("$id", second);
            if (write.ExecuteNonQuery() != 1)
                throw new Exception("Concurrent appended image was not indexed.");
        }
        finally { release.Set(); }

        if (!job.GetAwaiter().GetResult())
            throw new Exception("Compaction did not finish.");
        if (!File.Exists(oldPack))
            throw new Exception("Pack containing a concurrent append was deleted.");
        var index = new BrowseCacheRepository(db).GetIndex(384);
        if (index.Count != 2 ||
            !index.Any(entry => entry.ImageId == first &&
                 entry.PackFile.StartsWith("compact-", StringComparison.Ordinal)) ||
            !index.Any(entry => entry.ImageId == second &&
                 entry.PackFile == "old-pack.pack"))
            throw new Exception("Compaction lost or overwrote a concurrently appended entry.");
        if (!maintenance.HasPendingMaintenance())
            throw new Exception("Compaction lost its pending retry marker.");

        // First retry migrates the remaining old entry; the next reclaims
        // the retired pack after the catalog index has been refreshed.
        var retry = new CatalogRemovalService(db, rootDir);
        for (var attempt = 0; attempt < 3 && retry.HasPendingMaintenance(); attempt++)
            retry.RunPendingMaintenance();
        if (retry.HasPendingMaintenance() || File.Exists(oldPack))
            throw new Exception("Compaction failed to converge after a concurrent append.");
        if (new BrowseCacheRepository(db).GetIndex(384).Count != 2)
            throw new Exception("Pack compaction retry changed the valid gallery image count.");
    }

    private static void MaintenanceCompactionDoesNotBlockManualDeletion()
    {
        using var sandbox = new Sandbox();
        var imagePath = Path.Combine(sandbox.Images, "compacting.jpg");
        WriteJpeg(imagePath);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        var cacheBase = Path.Combine(Path.GetDirectoryName(sandbox.Images)!, "PrivatePack");
        var packDir = Path.Combine(cacheBase, "browse-cache");
        Directory.CreateDirectory(packDir);
        var oldPack = Path.Combine(packDir, "test-old.pack");
        File.WriteAllBytes(oldPack, new byte[] { 1, 2, 3, 4, 5, 6 });
        long id;
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT id FROM images LIMIT 1;
                """;
            id = Convert.ToInt64(command.ExecuteScalar());
            command.CommandText = """
                UPDATE thumbnail_entries
                SET pack_file = 'test-old.pack', byte_offset = 0, byte_length = 3
                WHERE image_id = $id AND tier = 384;
                UPDATE cache_maintenance
                SET cleanup_pending = 1, request_generation = request_generation + 1
                WHERE id = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var maintenance = new CatalogRemovalService(db, cacheBase, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Compaction copy gate timed out.");
        });
        var maintenanceTask = Task.Run(() => maintenance.RunPendingMaintenance());
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
                throw new Exception("Pack copy was not reached.");
            var removal = Task.Run(() =>
                new CatalogRemovalService(db).DetachImage(id, imagePath));
            if (!removal.Wait(TimeSpan.FromSeconds(5)) || !removal.Result)
                throw new Exception("Manual image deletion blocked behind pack copying.");
        }
        finally
        {
            release.Set();
        }

        if (!maintenanceTask.GetAwaiter().GetResult())
            throw new Exception("Maintenance stopped without processing its request.");
        if (!maintenance.HasPendingMaintenance())
            throw new Exception("A newer deletion request was wrongly acknowledged by old maintenance.");
        Require(db, 0);
        // A second pass removes now-orphaned packs and acknowledges the
        // request only after the catalog has reached its new desired state.
        var retry = new CatalogRemovalService(db, cacheBase);
        if (!retry.RunPendingMaintenance() || retry.HasPendingMaintenance())
            throw new Exception("Durable maintenance was not completed on retry.");
        if (File.Exists(oldPack))
            throw new Exception("Orphaned original pack was not reclaimed.");
    }

    private static void ManualRemovalOvertakesScanReconciliationPreparation()
    {
        using var sandbox = new Sandbox();
        var photo = Path.Combine(sandbox.Images, "pending.jpg");
        WriteJpeg(photo);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var observed = new GatedObservedPaths(new[] { photo }, entered, release);
        var generation = new FolderRepository(db)
            .GetSourceState(root.CanonicalPath)!.Value.Generation;
        var operation = Task.Run(() => new CatalogRemovalService(db).RemoveMissing(
            root.Id, sandbox.Images, observed,
            sourceCanonicalPath: root.CanonicalPath,
            expectedGeneration: generation));
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
                throw new Exception("Reconciliation did not reach its preparation gate.");
            // Removing a monitored root must not wait for an older scan's
            // potentially huge TEMP-table build under the cache lock.
            var removal = Task.Run(() => new FolderRepository(db).Remove(root.Id));
            if (!removal.Wait(TimeSpan.FromSeconds(5)))
                throw new Exception("Manual folder removal waited for reconciliation preparation.");
        }
        finally
        {
            release.Set();
        }
        try
        {
            operation.GetAwaiter().GetResult();
            throw new Exception("Outdated scan was permitted to commit after root removal.");
        }
        catch (OperationCanceledException) { }
        Require(db, 0);
    }

    private static void ScanReconciliationDefersCacheMaintenance()
    {
        using var sandbox = new Sandbox();
        var photo = Path.Combine(sandbox.Images, "prune.jpg");
        WriteJpeg(photo);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        var maintenance = new CatalogRemovalService(db);
        if (maintenance.HasPendingMaintenance())
            throw new Exception("Initial scan unexpectedly requested cache reclamation.");

        File.Delete(photo);
        var scan = scanner.Scan(root);
        if (scan.Removed != 1 || !scan.CatalogChanged)
            throw new Exception("Reconciliation failed to remove the missing image.");
        Require(db, 0);
        if (!maintenance.HasPendingMaintenance())
            throw new Exception("Scan reconciliation ran synchronous cleanup instead of scheduling idle maintenance.");
        if (new BrowseCacheRepository(db).GetIndex(384).Count != 0)
            throw new Exception("Deferred physical cleanup left a deleted image visible in the gallery.");
    }

    private static void RenameMustReconcile()
    {
        using var sandbox = new Sandbox();
        var first = Path.Combine(sandbox.Images, "before.jpg");
        WriteJpeg(first);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var second = Path.Combine(sandbox.Images, "after.jpg");
        File.Move(first, second);
        scanner.Scan(root);
        Require(db, 1);
        var images = new ImageCatalogRepository(db).GetPhotoFolders();
        if (images.Count != 1 || images[0].ImageCount != 1)
            throw new Exception("A renamed image must replace, not duplicate, its former catalog path.");
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT local_path FROM images";
        if (!string.Equals(cmd.ExecuteScalar() as string, second, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Catalog still points to the old file name.");
    }

    private static void DecodeFailureStillReconcilesKnownMissingPaths()
    {
        using var sandbox = new Sandbox();
        var removedPath = Path.Combine(sandbox.Images, "renamed-original.jpg");
        var retained = Path.Combine(sandbox.Images, "valid.jpg");
        WriteJpeg(removedPath);
        WriteJpeg(retained);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);

        // A broken supported file has an observed path; its decoding failure
        // must not prevent removal of unrelated missing catalog rows.
        var broken = Path.Combine(sandbox.Images, "broken.jpg");
        File.WriteAllBytes(broken, new byte[] { 0, 1, 2, 3, 4 });
        File.Delete(removedPath);
        var result = scanner.Scan(root);
        if (result.Failed != 1 || result.CataloguedDecodeFailures != 1 || result.HasUncataloguedFailures || result.Removed != 1)
            throw new Exception($"Failed-image reconciliation: failed={result.Failed}, removed={result.Removed}");
        Require(db, 2);
        using var conn = db.OpenConnection();
        using var query = conn.CreateCommand();
        query.CommandText = "SELECT local_path FROM images WHERE import_error IS NULL";
        if (!string.Equals(query.ExecuteScalar() as string, retained,
            StringComparison.OrdinalIgnoreCase))
            throw new Exception("Old name survived despite complete directory inventory.");
        if (new BrowseCacheRepository(db).GetIndex(384).Any(entry =>
            string.Equals(entry.FileName, "renamed-original.jpg", StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Old name survived in browse index.");
        query.CommandText = "SELECT thumbnail_path FROM images WHERE import_error IS NOT NULL";
        if (query.ExecuteScalar() is not string placeholder || !File.Exists(placeholder))
            throw new Exception("Failed file has no durable placeholder.");
        var errorEntries = new BrowseCacheRepository(db).GetGalleryIndex(384)
            .Where(entry => entry.HasImportError).ToArray();
        if (errorEntries.Length != 1 || errorEntries[0].FileName != "broken.jpg")
            throw new Exception("Gallery did not project the persistent import error.");
        var unchanged = scanner.ScanDirectory(root, root.LocalPath, true,
            catalogOwnedProgress: true);
        if (unchanged.Failed != 0 || unchanged.Updated != 0)
            throw new Exception("Unchanged import error was retried.");
        var inventory = new CatalogInventoryCheck(db).Check(root, [], [],
            CancellationToken.None);
        if (inventory.Changes.Count != 0)
            throw new Exception("Passive inventory repeatedly requested failed image.");
        WriteJpeg(broken);
        var repairNotices=new List<(string Path,long Folder,bool Repaired)>();
        void OnRepair(string canonical,long folderId,bool repaired)=>repairNotices.Add((canonical,folderId,repaired));
        ScanResult repaired;
        CatalogChanges.ImageIndexedWithRepair+=OnRepair;
        try{repaired=scanner.ScanFile(root,broken,forceExifRefresh:true);}
        finally{CatalogChanges.ImageIndexedWithRepair-=OnRepair;}
        if(repairNotices.Count!=1||!repairNotices[0].Repaired)
            throw new Exception("Committed import repair did not carry its targeted gallery notification.");
        query.CommandText = "SELECT COUNT(*) FROM images WHERE import_error IS NOT NULL";
        if (repaired.Updated != 1 || Convert.ToInt32(query.ExecuteScalar()) != 0)
            throw new Exception("Successful reread did not clear persistent import error.");
        if (new BrowseCacheRepository(db).GetGalleryIndex(384).Any(entry => entry.HasImportError))
            throw new Exception("Repaired image remained in the error projection.");
    }

    private static void ExcludedSubtreeIsRemoved()
    {
        using var sandbox = new Sandbox();
        var child = Path.Combine(sandbox.Images, "sub");
        Directory.CreateDirectory(child);
        WriteJpeg(Path.Combine(child, "photo.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        new FolderRepository(db).SetExcluded(root.Id, child, true);
        bool notified=false, notifiedUnderCacheLock=false;
        void Observe(long folderId)
        {
            notified=true;
            notifiedUnderCacheLock|=Monitor.IsEntered(CatalogRemovalService.CacheLock);
        }
        int removed;
        CatalogChanges.PhotoFolderChanged+=Observe;
        try { removed = new CatalogRemovalService(db).RemovePath(root.Id, child); }
        finally { CatalogChanges.PhotoFolderChanged-=Observe; }
        if (!notified||notifiedUnderCacheLock)
            throw new Exception("Committed subtree removal notified while holding the cache lock.");
        if (removed != 1) throw new Exception($"Expected to remove one image; removed {removed}.");
        Require(db, 0);
        if (new BrowseCacheRepository(db).GetIndex(384).Count != 0)
            throw new Exception("Excluded image remains in gallery index.");
    }

    private static void MissingThumbnailIsRepaired()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "photo.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        var profile = new BrowseThumbnailProfileRepository(db).Get();
        var cache = new BrowseCacheRepository(db);
        var tier = profile.Tiers[0];
        if (cache.GetIndex(tier).Count != 1)
            throw new Exception("Test setup did not create the expected gallery thumbnail.");

        using (var connection = db.OpenConnection())
        using (var delete = connection.CreateCommand())
        {
            // Simulate interrupted/corrupted cache bookkeeping:
            // the image exists, but its thumbnail and repair job do not.
            delete.CommandText = @"
                DELETE FROM thumbnail_entries WHERE tier = $tier;
                DELETE FROM browse_cache_jobs;";
            delete.Parameters.AddWithValue("$tier", tier);
            delete.ExecuteNonQuery();
        }
        if (cache.GetIndex(tier).Count != 0)
            throw new Exception("Test setup did not remove the gallery thumbnail.");
        var gallery = cache.GetGalleryIndex(tier);
        if (!gallery.SequenceEqual(cache.GetGalleryIndex(tier, orderByPath: false)))
            throw new Exception("Unordered gallery projection changed image metadata.");
        if (gallery.Count != 1 ||
            gallery[0].ImageId <= 0 ||
            gallery[0].ByteLength != 0 ||
            string.IsNullOrWhiteSpace(gallery[0].LegacyThumbnailPath))
            throw new Exception(
                "A committed image vanished from the gallery while its packed thumbnail was missing.");
        var targeted=cache.GetPresentationEntries(tier,new[]{gallery[0].ImageId},orderByPath:false);
        if(!targeted.SequenceEqual(gallery))
            throw new Exception("Targeted publication hid a committed image with a missing packed tier.");
        if (File.Exists(gallery[0].LegacyThumbnailPath))
        {
            using var reader = new PackedThumbnailReader();
            if (reader.Load(gallery[0]) is null)
                throw new Exception("Fallback thumbnail could not be decoded.");
        }
        if (cache.CountMissing(profile) == 0)
            throw new Exception("A missing thumbnail without a queued job is invisible to the repair mechanism.");
    }

    private static void DeletedFileIsPruned()
    {
        using var sandbox = new Sandbox();
        var file = Path.Combine(sandbox.Images, "to-delete.jpg");
        WriteJpeg(file);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        File.Delete(file);
        scanner.Scan(root);
        Require(db, 0);
        if (new BrowseCacheRepository(db).GetIndex(384).Count != 0)
            throw new Exception("Deleted original remains visible in the gallery index.");
    }

    private static void SelectionUsesCatalogNotThumbs()
    {
        using var sandbox = new Sandbox();
        var deletedFile = Path.Combine(sandbox.Images, "deleted.jpg");
        var keptFile = Path.Combine(sandbox.Images, "kept.jpg");
        WriteJpeg(deletedFile);
        WriteJpeg(keptFile);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);

        long deletedId = 0;
        long keptId = 0;
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, file_name FROM images";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(1) == "deleted.jpg") deletedId = reader.GetInt64(0);
                else if (reader.GetString(1) == "kept.jpg") keptId = reader.GetInt64(0);
            }
        }
        if (deletedId == 0 || keptId == 0)
            throw new Exception("Cannot resolve both test photo IDs.");

        File.Delete(deletedFile);
        scanner.Scan(root);
        Require(db, 1);

        // A valid image is still in the database when its thumbnail tier is
        // missing. Reconciling selection against the browse index would
        // incorrectly deselect that photo.
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM thumbnail_entries WHERE image_id = $id";
            command.Parameters.AddWithValue("$id", keptId);
            command.ExecuteNonQuery();
        }

        // Exercise more than one SQL parameter batch, including missing IDs.
        var selected = new[] { deletedId, keptId }
            .Concat(Enumerable.Range(90000, 501).Select(id => (long)id))
            .ToArray();
        var stillExists = new ImageCatalogRepository(db).GetExistingImageIds(selected);
        if (!stillExists.SetEquals(new[] { keptId }))
            throw new Exception("Selection has stale deleted IDs or lost an uncached image.");
    }

    private static void DeletionOnlyScanMarksCatalogChanged()
    {
        using var sandbox = new Sandbox();
        var kept = Path.Combine(sandbox.Images, "kept.jpg");
        var removed = Path.Combine(sandbox.Images, "removed.jpg");
        WriteJpeg(kept);
        WriteJpeg(removed);
        var (db, root, scanner) = sandbox.Prepare();
        var initial = scanner.Scan(root);
        if (!initial.CatalogChanged || initial.Updated != 2 || initial.Removed != 0)
            throw new Exception("Initial import was not recognized as a catalog change.");
        Require(db, 2);

        var unchanged = scanner.Scan(root);
        if (unchanged.CatalogChanged || unchanged.Removed != 0 || unchanged.Updated != 0)
            throw new Exception("Unchanged scan unnecessarily refreshed the catalog.");

        File.Delete(removed);
        var deletionOnly = scanner.Scan(root);
        if (deletionOnly.Updated != 0 || deletionOnly.Unchanged != 1 ||
            deletionOnly.Removed != 1 || !deletionOnly.CatalogChanged)
            throw new Exception("Deleting one picture did not signal a changed catalog.");
        Require(db, 1);

        File.Delete(kept);
        var empty = scanner.Scan(root);
        if (empty.ImageFilesSeen != 0 || empty.Removed != 1 ||
            !empty.CatalogChanged)
            throw new Exception("Completely empty folder lost its deletion event.");
        Require(db, 0);
        if (new BrowseCacheRepository(db).GetIndex(384).Count != 0)
            throw new Exception("Deleted images remain in browse thumbnail index.");

        var after = scanner.Scan(root);
        if (after.CatalogChanged || after.Removed != 0)
            throw new Exception("Repeated empty scan reported a phantom deletion.");
    }

    private static void UnavailableRootKeepsCatalog()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "protected.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var disconnected = sandbox.Images + "-unavailable";
        Directory.Move(sandbox.Images, disconnected);
        try
        {
            try { scanner.Scan(root); throw new Exception("Missing root was accepted as an empty scan."); }
            catch (DirectoryNotFoundException) { }
            Require(db, 1);
        }
        finally
        {
            Directory.Move(disconnected, sandbox.Images);
        }
    }

    private static void MissingThumbnailCanRebuild()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "repair.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var cache = new BrowseCacheRepository(db);
        var profiles = new BrowseThumbnailProfileRepository(db);
        var tier = profiles.Get().Tiers[0];
        using (var connection = db.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM thumbnail_entries WHERE tier = $tier; DELETE FROM browse_cache_jobs;";
            cmd.Parameters.AddWithValue("$tier", tier);
            cmd.ExecuteNonQuery();
        }
        if (cache.CountMissing(profiles.Get()) != 1)
            throw new Exception("Corrupted thumbnail index not detected.");
        var built = new BrowseCacheBuilder(cache, profiles).BuildMissing();
        if (built.FailedImages != 0 || cache.GetIndex(tier).Count != 1)
            throw new Exception("A missing thumbnail could not be rebuilt.");
    }

    private static void IdenticalIndexRetainsPage()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "retained.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        var entries = new BrowseCacheRepository(db).GetIndex(tier).ToArray();
        if (entries.Length != 1)
            throw new Exception("Expected exactly one cached thumbnail.");
        using var cache = new BrowseThumbnailPageCache();
        cache.SetIndex(entries);
        cache.WarmRangeAsync(0, 0).GetAwaiter().GetResult();
        if (!cache.TryGet(0, out var first) || first is null)
            throw new Exception("Cached thumbnail could not be loaded.");

        cache.SetIndex(entries.ToArray());
        if (!cache.TryGet(0, out var second) || !ReferenceEquals(first, second))
            throw new Exception("Reapplying identical index evicted decoded image pages.");
        cache.SetIndex(new[]{entries[0] with {HasTags=!entries[0].HasTags}});
        if(!cache.TryGet(0,out var tagged)||!ReferenceEquals(first,tagged))
            throw new Exception("Metadata-only projection discarded an unchanged bitmap.");
        using var deferredCache=new BrowseThumbnailPageCache(locations:new BrowseCacheRepository(db));
        var projected=new BrowseCacheRepository(db).GetGalleryProjection(tier);
        deferredCache.SetIndex(projected);
        deferredCache.WarmRangeAsync(0,0).GetAwaiter().GetResult();
        if(!deferredCache.TryGet(0,out var packed)||packed is null)
            throw new Exception("Deferred projection did not load.");
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET file_name='metadata-only-rename.jpg' WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",projected[0].ImageId);cmd.ExecuteNonQuery();
        }
        var fresh=new BrowseCacheRepository(db).GetGalleryProjection(tier);
        if(fresh[0].DeferredLocationSnapshot!=projected[0].DeferredLocationSnapshot)
            throw new Exception("Unchanged packed thumbnail lost its per-image identity on catalog refresh.");
        deferredCache.SetIndex(fresh);
        if(!deferredCache.TryGet(0,out var retained)||!ReferenceEquals(packed,retained))
            throw new Exception("Compact metadata projection emptied a loaded page.");
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="UPDATE thumbnail_entries SET byte_offset=byte_offset+1 WHERE image_id=$id AND tier=$tier";
            cmd.Parameters.AddWithValue("$id",fresh[0].ImageId);
            cmd.Parameters.AddWithValue("$tier",tier);cmd.ExecuteNonQuery();
        }
        var changed=new BrowseCacheRepository(db).GetGalleryProjection(tier);
        if(changed[0].DeferredLocationSnapshot==fresh[0].DeferredLocationSnapshot)
            throw new Exception("Changed packed span did not invalidate its content receipt.");
        deferredCache.SetIndex(changed);
        if(deferredCache.TryGet(0,out var obsolete)&&ReferenceEquals(packed,obsolete))
            throw new Exception("Changed packed span reused an obsolete bitmap.");

        cache.SetIndex(Array.Empty<BrowseThumbnailIndexEntry>());
        if (cache.Count != 0 || cache.TryGet(0, out _))
            throw new Exception("Changed browse index did not invalidate obsolete pages.");
    }

    private static void DurableStreamingRefresh()
    {
        using var sandbox = new Sandbox();
        var dirs = new[] { Path.Combine(sandbox.Images, "A"), Path.Combine(sandbox.Images, "B"),
            Path.Combine(sandbox.Images, "C") };
        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(dir);
            WriteJpeg(Path.Combine(dir, "photo.jpg"));
        }
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        const string key = "manual:refresh:restart-test";
        string? completed = null;
        using var stop = new CancellationTokenSource();
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.VerifiedDirectoryPath is string directory && dirs.Contains(directory,
                StringComparer.OrdinalIgnoreCase))
            {
                completed = directory;
                stop.Cancel();
            }
        });
        try
        {
            scanner.ScanDirectory(root, root.LocalPath, true, progress, stop.Token,
                durableScanKey: key, catalogOwnedProgress: true);
            throw new Exception("Expected interruption after first complete photo directory.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (completed is null) throw new Exception("Refresh failed to publish a durable checkpoint.");
        var pending = dirs.Where(dir => !dir.Equals(completed, StringComparison.OrdinalIgnoreCase)).ToArray();
        Directory.Delete(pending[0], recursive: true);
        WriteJpeg(Path.Combine(pending[1], "new.jpg"));
        File.SetLastWriteTimeUtc(Path.Combine(completed, "photo.jpg"), DateTime.UtcNow.AddDays(-2));
        var fresh = new FolderScanner(new ImageCatalogRepository(db), new ThumbnailCache(),
            new FolderRepository(db), new BrowseThumbnailProfileRepository(db));
        var result = fresh.ScanDirectory(root, root.LocalPath, true,
            durableScanKey: key, catalogOwnedProgress: true);
        if (result.ImageFilesSeen != 3 || result.Updated != 1 ||
            result.Removed != 1 || result.Failed != 0 || new ImageCatalogRepository(db).CountAll() != 3)
            throw new Exception("Recovered streaming refresh replayed a completed directory or lost a change: " + result);
    }

    private static void ScanSourceSnapshotRegression()
    {
        using var sandbox = new Sandbox();
        var source = Path.Combine(sandbox.Images, "original.jpg");
        WriteJpeg(source);
        var expected = File.ReadAllBytes(source);
        using(var input=new MemoryStream(expected))
        using(var output=new MemoryStream())
        {
            long observedBytes=0;
            var transfer=ContentHashService.Copy(input,output,true,CancellationToken.None,(length,count)=>
            {
                observedBytes+=count;
                if(observedBytes!=length||output.Length!=length)
                    throw new Exception("Shared streaming progress precedes written bytes.");
            });
            if(observedBytes!=expected.Length||transfer.Length!=expected.Length||transfer.Fingerprint is null||
               !transfer.Fingerprint.SequenceEqual(SHA256.HashData(expected))||!output.ToArray().SequenceEqual(expected))
                throw new Exception("Central streaming digest differs from the copied bytes.");
            input.Position=0;output.SetLength(0);output.Position=0;
            if(ContentHashService.Copy(input,output,false,CancellationToken.None).Fingerprint is not null||
               !output.ToArray().SequenceEqual(expected))
                throw new Exception("Non-hashing copy altered the byte stream.");
        }
        string snapshot;
        using (var input = File.OpenRead(source))
        using (var staged = ScanSourceSnapshot.Create(input, source, expected.Length, CancellationToken.None))
        {
            snapshot = staged.Path;
            if (!File.ReadAllBytes(snapshot).SequenceEqual(expected) ||
                !staged.Fingerprint.SequenceEqual(SHA256.HashData(expected)))
                throw new Exception("Snapshot and original fingerprint differ.");
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["SourceFile"] = snapshot,
                ["GPS:GPSLatitude"] = 12.5,
                ["GPS:GPSLongitude"] = -23.5
            });
            var data = ImageExifReader.Parse(json);
            var rebound = ImageExifReader.RebindSnapshotSource(data, snapshot, source);
            if (!ImageExifReader.SourceFileMatches(rebound.Json, source, requireSource: true) ||
                rebound.GpsLatitude != data.GpsLatitude || rebound.GpsLongitude != data.GpsLongitude)
                throw new Exception("Snapshot EXIF changed metadata or retained a temporary identity.");
            try
            {
                ImageExifReader.RebindSnapshotSource(data, source, source);
                throw new Exception("Foreign EXIF source was accepted.");
            }
            catch (InvalidDataException) { }
        }
        if (File.Exists(snapshot) || !File.ReadAllBytes(source).SequenceEqual(expected))
            throw new Exception("Snapshot was retained or original was modified.");
    }

    private static void CombinedDirectoryInventory()
    {
        using var sandbox = new Sandbox();
        var nested = Directory.CreateDirectory(Path.Combine(sandbox.Images, "child")).FullName;
        var first = Path.Combine(sandbox.Images, "first.jpg");
        var second = Path.Combine(nested, "second.jpg");
        WriteJpeg(first);
        WriteJpeg(second);
        // Pictures or files may carry System without being system binaries.
        // The shared inventory must still report both supported images.
        File.SetAttributes(first,File.GetAttributes(first)|FileAttributes.System);
        File.SetAttributes(nested,File.GetAttributes(nested)|FileAttributes.System);
        var completed = new List<string>();
        var files = new List<string>();
        var stamps = new List<FileInfo>();
        foreach (var path in FolderScanner.EnumerateIncludedFiles(sandbox.Images, true,
            Array.Empty<string>(), Array.Empty<string>(), CancellationToken.None,
            onDirectoryComplete: completed.Add, onFileInfo: stamps.Add))
        {
            if (path.Length == 0) continue;
            files.Add(path);
            if (completed.Contains(Path.GetDirectoryName(path)!))
                throw new Exception("Directory checkpoint preceded image processing.");
        }
        if (!files.SequenceEqual(new[] { first, second }, StringComparer.OrdinalIgnoreCase) ||
            !completed.SequenceEqual(new[] { sandbox.Images, nested }, StringComparer.OrdinalIgnoreCase) ||
            stamps.Count != 2 || stamps.Any(stamp => stamp.Length <= 0))
            throw new Exception("Combined inventory lost an entry or its enumeration metadata.");
        var shallow = FolderScanner.EnumerateIncludedFiles(sandbox.Images, false,
            Array.Empty<string>(), Array.Empty<string>(), CancellationToken.None)
            .Where(path => path.Length != 0).ToArray();
        if (!shallow.SequenceEqual(new[] { first }, StringComparer.OrdinalIgnoreCase))
            throw new Exception("Shallow inventory traversed a child directory.");
        var excluded = FolderScanner.EnumerateIncludedFiles(sandbox.Images, true,
            new[] { nested }, Array.Empty<string>(), CancellationToken.None)
            .Where(path => path.Length != 0).ToArray();
        if (!excluded.SequenceEqual(new[] { first }, StringComparer.OrdinalIgnoreCase))
            throw new Exception("Combined inventory entered an excluded subtree.");
        using var cancellation = new CancellationTokenSource();
        completed.Clear();
        try
        {
            foreach (var path in FolderScanner.EnumerateIncludedFiles(sandbox.Images, true,
                Array.Empty<string>(), Array.Empty<string>(), cancellation.Token,
                onDirectoryComplete: completed.Add))
                if (path.Length != 0) cancellation.Cancel();
            throw new Exception("Cancellation was ignored.");
        }
        catch (OperationCanceledException) { }
        if (completed.Count != 0)
            throw new Exception("Interrupted directory was marked complete.");
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var cache = new BrowseCacheRepository(db);
        var catalog = new ImageCatalogRepository(db);
        var summaries = catalog.GetPhotoFolders();
        if (summaries.Count != 2 || summaries.Sum(folder => folder.ImageCount) != 2 ||
            summaries.Any(folder => catalog.GetPhotoFolderSummary(folder.Id) != folder))
            throw new Exception("Grouped folder counts differ from individual folder summaries.");
        var ordered = cache.GetGalleryIndex(384).OrderBy(image => image.ImageId);
        var unordered = cache.GetGalleryIndex(384, orderByPath: false).OrderBy(image => image.ImageId);
        if (ordered.Count() != 2 || !ordered.SequenceEqual(unordered))
            throw new Exception("Sequential gallery read changed the catalog projection.");
        var projection = cache.GetGalleryProjection(384);
        if (projection.Count != 2 || projection.Any(entry => entry.DeferredLocationSnapshot == 0 ||
            entry.PackFile.Length != 0 || entry.ByteLength != 0 || entry.LegacyThumbnailPath is not null))
            throw new Exception("Gallery projection eagerly read thumbnail locations.");
        var resolved = cache.ResolveThumbnailLocations(projection);
        if (!resolved.Values.OrderBy(entry => entry.ImageId).SequenceEqual(ordered))
            throw new Exception("Page location resolution changed the exact gallery projection.");
        if (cache.ResolveThumbnailLocations(new[] { projection[0] with
            { ModifiedUtcTicks = projection[0].ModifiedUtcTicks + 1 } }).Count != 0)
            throw new Exception("A stale source stamp resolved another thumbnail revision.");
        // A verified metadata-only write changes file size without changing
        // the cached pixels. Old compact gallery pages must remain resolvable.
        var metadataEntry=projection[0];
        using(var conn=db.OpenConnection())using(var tx=conn.BeginTransaction())
        {
            using var cmd=conn.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="UPDATE images SET file_size=file_size+17,created_utc_ticks=COALESCE(created_utc_ticks,1) WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",metadataEntry.ImageId);cmd.ExecuteNonQuery();
            if(cache.ResolveThumbnailLocations(new[]{metadataEntry}).Count!=1)
                throw new Exception("Uncommitted metadata write changed the read snapshot.");
            cmd.CommandText="""
                INSERT INTO metadata_write_receipts(image_id,file_size,modified_utc_ticks,created_utc_ticks,confirmed_utc_ticks)
                SELECT id,file_size,modified_utc_ticks,created_utc_ticks,1 FROM images WHERE id=$id
                ON CONFLICT(image_id) DO UPDATE SET file_size=excluded.file_size,
                    modified_utc_ticks=excluded.modified_utc_ticks,created_utc_ticks=excluded.created_utc_ticks;
                """;
            cmd.ExecuteNonQuery();tx.Commit();
        }
        var afterMetadata=cache.ResolveThumbnailLocations(new[]{metadataEntry});
        if(!afterMetadata.TryGetValue(metadataEntry.ImageId,out var confirmedEntry)||
            confirmedEntry.FileSize!=metadataEntry.FileSize+17||
            confirmedEntry.PackFile!=resolved[metadataEntry.ImageId].PackFile||
            confirmedEntry.ByteOffset!=resolved[metadataEntry.ImageId].ByteOffset)
            throw new Exception("Confirmed metadata-only size change lost the existing thumbnail.");
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="DELETE FROM metadata_write_receipts WHERE image_id=$id";
            cmd.Parameters.AddWithValue("$id",metadataEntry.ImageId);cmd.ExecuteNonQuery();
        }
        if(cache.ResolveThumbnailLocations(new[]{metadataEntry}).Count!=0)
            throw new Exception("Unverified file size change resolved an obsolete thumbnail.");
        // Restore the source-size fixture before the existing EXIF checks.
        // The deliberately unverified size above invalidates cached EXIF
        // by design, so it must not leak into the independent date test.
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET file_size=$size WHERE id=$id";
            cmd.Parameters.AddWithValue("$size",metadataEntry.FileSize);
            cmd.Parameters.AddWithValue("$id",metadataEntry.ImageId);
            cmd.ExecuteNonQuery();
        }
        // Compare the persistent projection to the old join after real
        // mutations, including transaction rollback and a new tier profile.
        void CompareProjection(int tier)
        {
            var baseline = cache.GetGalleryIndex(tier, orderByPath: false)
                .OrderBy(entry => entry.ImageId).Select(entry => entry with
                { PackFile = "", ByteOffset = 0, ByteLength = 0, LegacyThumbnailPath = null });
            var compact = cache.GetGalleryProjection(tier).OrderBy(entry => entry.ImageId)
                .Select(entry => entry with { DeferredLocationSnapshot = 0 });
            if (!baseline.SequenceEqual(compact))
                throw new Exception("Persistent gallery projection differs from source tables at tier " + tier);
        }
        var changedId = projection[0].ImageId;
        void Mutate(string sql)
        {
            using var conn = db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", changedId);
            cmd.ExecuteNonQuery();
        }
        // The large startup query must remain a sequential tier/image
        // read, regardless of folder and derivation statistics.
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="ANALYZE";cmd.ExecuteNonQuery();
            var sql=typeof(BrowseCacheRepository).Assembly.GetType("PCasa.App.Data.GalleryProjectionStore")!
                .GetField("ReadSql",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!
                .GetRawConstantValue() as string ?? throw new Exception("Missing compact gallery SQL.");
            cmd.CommandText="EXPLAIN QUERY PLAN "+sql;
            cmd.Parameters.AddWithValue("$tier",384);
            using var plan=cmd.ExecuteReader();
            var details=new List<string>();
            while(plan.Read())details.Add(plan.GetString(3));
            if(details.Any(x=>x.Contains("TEMP B-TREE",StringComparison.OrdinalIgnoreCase)||
                x.Contains("idx_gallery_projection_folder",StringComparison.OrdinalIgnoreCase)||
                x.Contains("photo_folders",StringComparison.OrdinalIgnoreCase)||
                x.Contains("derivation_assets",StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Gallery startup query reverted to folder-driven sorting: "+string.Join("; ",details));
        }
        Mutate("UPDATE photo_folders SET is_raw_original=1 WHERE id=(SELECT photo_folder_id FROM images WHERE id=$id);");
        CompareProjection(384);
        // The folder role remains catalog metadata, not a gallery flag.
        var marked=cache.GetGalleryProjection(384).Single(e=>e.ImageId==changedId);
        var scoped=cache.GetGalleryProjectionForFolders(384,new[]{marked.PhotoFolderId}).Single(e=>e.ImageId==changedId);
        if((marked with { DeferredLocationSnapshot=0 }) != (scoped with { DeferredLocationSnapshot=0 }))
            throw new Exception("Scoped gallery differs from the full compact projection.");
        Mutate("UPDATE photo_folders SET is_raw_original=0 WHERE id=(SELECT photo_folder_id FROM images WHERE id=$id);");
        CompareProjection(384);
        var originalName = projection[0].FileName;
        Mutate("UPDATE images SET file_name='projection-test.jpg' WHERE id=$id;");
        CompareProjection(384);
        CompareProjection(192);
        Mutate("UPDATE image_exif SET date_time_original='2024:05:25 10:20:30',gps_latitude=48.5,gps_longitude=9.2 WHERE image_id=$id;");
        CompareProjection(384);
        // Normal wall-clock timestamps are materialized as integer ticks;
        // offsets, fractional seconds and invalid calendar dates must still
        // match the original parser precisely, without UTC conversion.
        foreach (var value in new[] { "0001:01:01 00:00:00", "9999:12:31 23:59:59",
                     "2024:02:29 23:59:59", "2023:02:29 12:00:00",
                     "2024:05:25 10:20:30.1234567", "2024:05:25 10:20:30+02:00",
                     "2024:05:25 24:00:00", "invalid-date" })
        {
            Mutate("UPDATE image_exif SET date_time_original='" + value + "' WHERE image_id=$id;");
            CompareProjection(384);
        }
        Mutate("UPDATE image_exif SET date_time_original='2024:05:25 10:20:30' WHERE image_id=$id;");
        using (var conn = db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT capture_ticks FROM gallery_projection WHERE image_id=$id AND tier=384;";
            cmd.Parameters.AddWithValue("$id", changedId);
            if (cmd.ExecuteScalar() is not long ticks ||
                ticks != new DateTime(2024,5,25,10,20,30).Ticks)
                throw new Exception("Canonical capture date was not persisted as exact integer ticks.");
        }
        Mutate("UPDATE image_tags SET keywords='ProjectionTest' WHERE image_id=$id;");
        CompareProjection(192);
        using (var conn = db.OpenConnection())
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM images WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", changedId);
            cmd.ExecuteNonQuery();
            tx.Rollback();
        }
        CompareProjection(384);
        // Restore the original fixture before the existing cancellation
        // assertions; exercise a distinct independent profile transaction.
        using (var conn = db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE images SET file_name=$name WHERE id=$id;";
            cmd.Parameters.AddWithValue("$name", originalName);
            cmd.Parameters.AddWithValue("$id", changedId);
            cmd.ExecuteNonQuery();
        }
        new BrowseThumbnailProfileRepository(db).Save(new[] { 256 });
        CompareProjection(256);
        CompareProjection(192); // Unregistered tier uses the exact old query.
        db.Initialize();
        CompareProjection(256);
        // A fully initialized catalog must not rewrite its persistent state.
        using (var conn = db.OpenConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA data_version;";
            var before = Convert.ToInt64(cmd.ExecuteScalar());
            db.Initialize();
            if (Convert.ToInt64(cmd.ExecuteScalar()) != before)
                throw new Exception("A current schema was written again on restart.");
        }
        ordered = cache.GetGalleryIndex(384).OrderBy(image => image.ImageId);
        // A superseded request must never return even a partial index.
        var checks = 0;
        try
        {
            cache.GetGalleryIndex(384, orderByPath: false,
                isCurrent: () => ++checks < 2);
            throw new Exception("Superseded full gallery read was not canceled.");
        }
        catch (OperationCanceledException) { }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            cache.GetGalleryIndex(384, cancellationToken: canceled.Token);
            throw new Exception("Canceled gallery read entered SQLite.");
        }
        catch (OperationCanceledException) { }
        if (!cache.GetGalleryIndex(384).OrderBy(image => image.ImageId).SequenceEqual(ordered))
            throw new Exception("Canceled gallery read changed the durable catalog.");
    }

    private static void LargeUnchangedDirectoryDifference()
    {
        using var sandbox = new Sandbox();
        var (db, root, scanner) = sandbox.Prepare();
        var first = Path.Combine(sandbox.Images, "photo-0000.jpg");
        WriteJpeg(first);
        scanner.Scan(root);
        // Clone the existing catalog row and small file with matching stamps.
        // File.Copy preserves all source bytes, so the verified seed SHA-256
        // is valid for each clone. This fixture models fully indexed files;
        // missing historical fingerprints are covered by the separate repair regression.
        // No hundreds of thumbnail decodes just to construct this fixture.
        using (var connection = db.OpenConnection())
        using (var tx = connection.BeginTransaction())
        {
            for (var i = 1; i < 1000; i++)
            {
                var path = Path.Combine(sandbox.Images, $"photo-{i:D4}.jpg");
                File.Copy(first, path);
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(first));
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO images(folder_id,photo_folder_id,local_path,canonical_path,
                        file_name,extension,file_size,modified_utc_ticks,created_utc_ticks,
                        width,height,thumbnail_path,indexed_utc,content_sha256)
                    SELECT folder_id,photo_folder_id,$path,$canonical,$name,extension,
                        file_size,$modified,$created,width,height,thumbnail_path,indexed_utc,content_sha256
                    FROM images WHERE local_path=$first;
                    """;
                cmd.Parameters.AddWithValue("$path", path);
                cmd.Parameters.AddWithValue("$canonical", CatalogPathPolicy.ResolveCanonicalFullPath(root, path));
                cmd.Parameters.AddWithValue("$name", Path.GetFileName(path));
                cmd.Parameters.AddWithValue("$modified", File.GetLastWriteTimeUtc(path).Ticks);
                cmd.Parameters.AddWithValue("$created", File.GetCreationTimeUtc(path).Ticks);
                cmd.Parameters.AddWithValue("$first", first);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var added = Path.Combine(sandbox.Images, "new.jpg");
        WriteJpeg(added);
        var progressPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.CurrentFile is { } path) progressPaths.Add(path);
        });
        var result = scanner.ScanDirectory(root, root.LocalPath, true, progress,
            catalogOwnedProgress: true);
        if (!progressPaths.SetEquals(new[] { added }))
            throw new Exception("Known names leaked into image processing progress.");
        if (result.ImageFilesSeen != 1001 || result.SourceProcessingCount != 1 ||
            result.Unchanged != 1000 || result.Updated != 1 || result.Failed != 0)
            throw new Exception("Unchanged directory entries reached source processing: " + result);

        progressPaths.Clear();
        var unchanged = scanner.ScanDirectory(root, root.LocalPath, true, progress,
            catalogOwnedProgress: true, durableScanKey: "difference:no-change");
        if (unchanged.SourceProcessingCount != 0 || unchanged.Updated != 0 ||
            unchanged.Unchanged != 1001 || progressPaths.Count != 0)
            throw new Exception("Empty difference invoked image processing or filename progress.");

        // Only the deleted name is removed; unchanged files do not enter the
        // source processor even during reconciliation.
        File.Delete(first);
        var deleted = scanner.ScanDirectory(root, root.LocalPath, true, progress,
            catalogOwnedProgress: true, durableScanKey: "difference:deleted");
        if (deleted.Removed != 1 || deleted.SourceProcessingCount != 0 ||
            progressPaths.Count != 0 || new ImageCatalogRepository(db).CountAll() != 1000)
            throw new Exception("A-B deletion did not reconcile exactly the missing path.");
    }

    private static void UnifiedDirectoryRefresh()
    {
        using var sandbox = new Sandbox();
        var a = Path.Combine(sandbox.Images, "A");
        var b = Path.Combine(sandbox.Images, "B");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        var old = Path.Combine(a, "old.jpg");
        var other = Path.Combine(b, "other.jpg");
        WriteJpeg(old);
        WriteJpeg(other);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var catalog = new ImageCatalogRepository(db);
        var newPath = Path.Combine(a, "new.jpg");
        WriteJpeg(newPath);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finished = false;
        void OnIndexed(string path, long id)
        {
            if (!finished && catalog.GetImageId(path) is not null)
                committed.Add(Path.GetFileName(path));
        }
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.CurrentFile is null && p.VerifiedDirectoryPath is null) finished = true;
        });
        ScanResult child;
        CatalogChanges.ImageIndexed += OnIndexed;
        try
        {
            child = scanner.ScanDirectory(root, a, true, progress,
                catalogOwnedProgress: true, prioritizeImportFrontier: true);
        }
        finally { CatalogChanges.ImageIndexed -= OnIndexed; }
        if (child.ImageFilesSeen != 2 || child.Updated != 2 || child.Failed != 0 ||
            !committed.SetEquals(new[] { "old.jpg", "new.jpg" }) || catalog.CountAll() != 3)
            throw new Exception("Child refresh did not stream both new and changed files: " + child);
        File.Delete(old);
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-2));
        var whole = scanner.ScanDirectory(root, root.LocalPath, true,
            catalogOwnedProgress: true, prioritizeImportFrontier: true);
        if (whole.ImageFilesSeen != 2 || whole.Updated != 1 ||
            whole.Removed != 1 || whole.Failed != 0 || catalog.CountAll() != 2)
            throw new Exception("Root refresh did not use the same reconciliation: " + whole);
    }

    private static void ExternalTagsAreAdditive()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"external-tags.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original","-IPTC:Keywords=original IPTC",
            "-XMP-dc:Subject=original XMP",path);
        var (db,root,scanner)=sandbox.Prepare();
        if(scanner.ScanFile(root,path).Failed!=0)throw new Exception("Initial tag import failed.");
        var id=new ImageCatalogRepository(db).GetImageId(path)!.Value;
        var tags=new ImageTagRepository(db);
        void AssertTags(params string[] expected)
        {
            if(!(tags.GetKeywords(id)??"").Split('\n',StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected))
                throw new Exception("Unexpected external tag projection.");
        }
        AssertTags("original IPTC","original XMP");

        // A genuine external replacement removes both source keywords and
        // adds distinct new fields. Catalog membership may only expand.
        RunExifTool("-overwrite_original","-IPTC:Keywords=new IPTC",
            "-XMP-dc:Subject=new XMP",path);
        if(scanner.ScanFile(root,path,forceContentRefresh:true).Failed!=0)
            throw new Exception("External tag import failed.");
        AssertTags("original IPTC","original XMP","new IPTC","new XMP");

        // An external image editor invoked through PCasa must not introduce
        // new associations when its result is reconciled.
        RunExifTool("-overwrite_original","-IPTC:Keywords=",
            "-XMP-dc:Subject=editor-only",path);
        if(scanner.ScanFile(root,path,forceContentRefresh:true,imageEditPublication:true).Failed!=0)
            throw new Exception("Protected image publication failed.");
        AssertTags("original IPTC","original XMP","new IPTC","new XMP");
        if(scanner.ScanFile(root,path,forceContentRefresh:true).Failed!=0)
            throw new Exception("Same-content cache repair failed.");
        AssertTags("original IPTC","original XMP","new IPTC","new XMP");

        // A pending local removal remains authoritative even if the native
        // photo still contains its keyword. Other external additions survive.
        tags.QueueTagEdit(new[]{id},"new XMP",true);
        RunExifTool("-overwrite_original","-IPTC:Keywords=another external",
            "-XMP-dc:Subject=new XMP",path);
        if(scanner.ScanFile(root,path,forceContentRefresh:true).Failed!=0)
            throw new Exception("External scan with pending tag intent failed.");
        AssertTags("original IPTC","original XMP","new IPTC","another external");
        if(tags.PendingEditsForImage(id).Count!=1)
            throw new Exception("External scan changed the local tag intent.");
        using var writer=new ExifToolKeywordWriter.Session();
        tags.ApplyPendingImageEdits(id,tags.PendingEditsForImage(id),writer,CancellationToken.None);
        if(writer.Read(path).Contains("new XMP",StringComparer.OrdinalIgnoreCase))
            throw new Exception("Explicit PCasa removal was not honored.");
        AssertTags("original IPTC","original XMP","new IPTC","another external");
    }

    private static void ImageEditPreservesAnnotations()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "annotated.jpg");
        WriteJpeg(path);
        var (db, root, scanner) = sandbox.Prepare();
        if (scanner.ScanFile(root, path).Failed != 0)
            throw new Exception("Initial import failed.");
        var catalog = new ImageCatalogRepository(db);
        var id = catalog.GetImageId(path) ?? throw new Exception("Missing original.");
        var faces = new FaceCatalogRepository(db);
        var ticket = faces.TryBegin(id, DateTime.UtcNow.ToString("O"), true)
            ?? throw new Exception("Cannot seed manual face analysis.");
        var embedding = Enumerable.Repeat(1f / 16, 256).ToArray();
        if (!faces.TryComplete(ticket, "test", new byte[32],
            new[] { new FaceCatalogRepository.Observation(.1, .1, .5, .5, .9, embedding) }))
            throw new Exception("Cannot seed face observation.");

        object? Sql(string sql)
        {
            using var connection = db.OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteScalar();
        }
        Sql("""
            INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
            SELECT id,'catalog-only-tag',modified_utc_ticks FROM images WHERE id=$id
            ON CONFLICT(image_id) DO UPDATE SET keywords=excluded.keywords,
              source_modified_utc_ticks=excluded.source_modified_utc_ticks;
            """);
        var face = Sql("SELECT id || ':' || COALESCE(person_id,-1) || ':' || assignment_state || ':' || hex(embedding) FROM face_observations WHERE image_id=$id;");
        var analysis = Sql("SELECT model_key || ':' || hex(pixel_fingerprint) || ':' || completed_utc FROM face_analysis WHERE image_id=$id;");
        if (face is null || analysis is null)
            throw new Exception("Missing seeded annotation.");

        void WriteVariant(int size, byte value)
        {
            var pixels = Enumerable.Repeat(value, size * size * 3).ToArray();
            var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgr24, null, pixels, size * 3);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path)) encoder.Save(stream);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-size));
        }
        var cache = new BrowseCacheRepository(db);
        void AssertPreserved()
        {
            if (catalog.GetImageId(path) != id ||
                !Equals(Sql("SELECT keywords FROM image_tags WHERE image_id=$id;"), "catalog-only-tag") ||
                !cache.GetGalleryIndex(384).Single(x=>x.ImageId==id).HasTags ||
                !cache.GetGalleryProjection(384).Single(x=>x.ImageId==id).HasTags ||
                !Equals(face, Sql("SELECT id || ':' || COALESCE(person_id,-1) || ':' || assignment_state || ':' || hex(embedding) FROM face_observations WHERE image_id=$id;")) ||
                !Equals(analysis, Sql("SELECT model_key || ':' || hex(pixel_fingerprint) || ':' || completed_utc FROM face_analysis WHERE image_id=$id;")) ||
                Convert.ToInt64(Sql("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_reanalysis';")) != 0 ||
                !Equals(Sql("SELECT hex(content_sha256) FROM images WHERE id=$id;"), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
                throw new Exception("Image edit lost tags, analysis identity, revision or updated content hash.");
        }
        WriteVariant(48, 110);
        var edit = scanner.ScanFile(root, path, forceExifRefresh: true,
            forceContentRefresh: true, imageEditPublication: true);
        if (edit.Failed != 0 || edit.Updated != 1)
            throw new Exception("Image edit reconciliation failed.");
        AssertPreserved();

        // A generic scan of a genuinely changed revision (not just the same
        // hash) must preserve the same tags and face identities.
        WriteVariant(56, 160);
        if (scanner.ScanFile(root, path, forceExifRefresh: true, forceContentRefresh: true).Failed != 0)
            throw new Exception("Repeated scan failed.");
        AssertPreserved();
        Sql("UPDATE image_tags SET source_modified_utc_ticks=0 WHERE image_id=$id;");
        AssertPreserved();
        new ImageTagRepository(db).IndexMissing(CancellationToken.None);
        AssertPreserved();

        // Simulate the old persisted projection and upgrade without touching
        // original files or packed thumbnail receipts.
        var view = (string)Sql("SELECT sql FROM sqlite_master WHERE type='view' AND name='gallery_projection_source';")!;
        var legacyView = view.Replace("LEFT JOIN image_tags t ON t.image_id=i.id",
            "LEFT JOIN image_tags t ON t.image_id=i.id AND t.source_modified_utc_ticks=i.modified_utc_ticks",
            StringComparison.Ordinal);
        if (legacyView==view) throw new Exception("Could not construct legacy projection.");
        Sql("DROP VIEW gallery_projection_source; "+legacyView+
            "; UPDATE gallery_projection SET has_tags=0 WHERE image_id=$id; "+
            "DELETE FROM catalog_migrations WHERE migration_key='gallery-tag-identity-v1';");
        var packed = Sql("SELECT packed_revision FROM gallery_projection WHERE image_id=$id AND tier=384;");
        db.Initialize();
        AssertPreserved();
        if (!Equals(packed,Sql("SELECT packed_revision FROM gallery_projection WHERE image_id=$id AND tier=384;")))
            throw new Exception("Tag migration changed the packed thumbnail receipt.");

        // Native metadata may be missing while a valid catalog tag remains.
        // Subsequent independent tag actions must not lose that assignment.
        var tags = new ImageTagRepository(db);
        if (tags.QueueTagEdit(new[]{id}, "additional-tag", false)!=1)
            throw new Exception("Could not stage an independent tag.");
        using (var writer = new ExifToolKeywordWriter.Session())
        {
            tags.ApplyPendingImageEdits(id,tags.PendingEditsForImage(id),writer,CancellationToken.None);
            if (!writer.Read(path).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(new[]{"catalog-only-tag","additional-tag"}))
                throw new Exception("Tag synchronization lost a pre-existing catalog tag.");
        }
        Sql("UPDATE image_tags SET keywords=keywords || char(10) || 'unwritten-tag' WHERE image_id=$id;");
        tags.QueueTagEdit(new[]{id}, "discard-this", false);
        tags.QueueTagEdit(new[]{id}, "unwritten-tag", true);
        if (!tags.DiscardPendingImageEdits(id,CancellationToken.None) ||
            tags.PendingEditsForImage(id).Count != 0 ||
            !(tags.GetKeywords(id) ?? "").Split('\n').ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(new[]{"catalog-only-tag","additional-tag","unwritten-tag"}))
            throw new Exception("Discard failed to restore the catalog baseline of an unwritten tag.");

        // Simulate an interrupted native write: only unknown baselines use
        // physical evidence. The unrelated catalog-only tag still survives.
        tags.QueueTagEdit(new[]{id}, "confirmed-native", false);
        tags.QueueTagEdit(new[]{id}, "not-written", false);
        tags.QueueTagEdit(new[]{id}, "additional-tag", true);
        Sql("UPDATE pending_tag_edits SET base_present=NULL WHERE image_id=$id;");
        using (var writer = new ExifToolKeywordWriter.Session())
            writer.Write(path,new[]{"catalog-only-tag","confirmed-native","external-tag"});
        var bytesBeforeDiscard = File.ReadAllBytes(path);
        if (!tags.DiscardPendingImageEdits(id,CancellationToken.None) ||
            tags.PendingEditsForImage(id).Count != 0 ||
            !(tags.GetKeywords(id) ?? "").Split('\n').ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(new[]{"catalog-only-tag","unwritten-tag","confirmed-native","external-tag"}) ||
            !bytesBeforeDiscard.SequenceEqual(File.ReadAllBytes(path)))
            throw new Exception("Uncertain tag discard did not reconcile the native receipt read-only.");

        // Explicit removal is still respected, even by a later backfill.
        Sql("UPDATE image_tags SET keywords='' WHERE image_id=$id;");
        new ImageTagRepository(db).IndexMissing(CancellationToken.None);
        if (cache.GetGalleryIndex(384).Single(x=>x.ImageId==id).HasTags ||
            cache.GetGalleryProjection(384).Single(x=>x.ImageId==id).HasTags)
            throw new Exception("An empty established tag record was not respected.");
    }

    private static void ImmediateInventoryAndFingerprint()
    {
        using var sandbox = new Sandbox();
        // Uncompressed TIFF guarantees equal file sizes and has a native libvips decoder.
        var path = Path.Combine(sandbox.Images, "same-stamp.tif");
        void WriteTiff(byte value)
        {
            var pixels = Enumerable.Repeat(value, 32 * 32 * 3).ToArray();
            var bitmap = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgr24, null, pixels, 32 * 3);
            var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.None };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
        WriteTiff(40);
        var (db, root, scanner) = sandbox.Prepare();
        var called = false;
        var finished = false;
        var result = new CatalogInventoryCheck(db).Check(root, [], [], CancellationToken.None,
            (count, p) => finished = true,
            importNewImmediately: change =>
            {
                if (finished || change.Path != path)
                    throw new Exception("Discovery was postponed until inventory completion.");
                var imported = scanner.ScanFile(root, change.Path);
                if (imported.Updated != 1 || imported.Failed != 0)
                    throw new Exception($"Immediate discovery failed: {imported}.");
                called = true;
            });
        if (!called || !finished || result.Changes.Count != 0)
            throw new Exception("Streaming discovery did not consume the new file exactly once.");
        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        var cache = new BrowseCacheRepository(db);
        var old = cache.GetIndex(tier).Single();
        var before = new PhotoViewerImageRepository(db).Get(old.ImageId)!;
        var expectedHash = SHA256.HashData(File.ReadAllBytes(path));
        if (before.ContentFingerprint is null ||
            !before.ContentFingerprint.SequenceEqual(expectedHash))
            throw new Exception($"Initial import fingerprint: expected {Convert.ToHexString(expectedHash)}, " +
                $"actual {(before.ContentFingerprint is null ? "NULL" : Convert.ToHexString(before.ContentFingerprint))}, " +
                $"catalog path {before.LocalPath}.");
        var firstDecode = PhotoViewerImageLoader.LoadVerified(before, 32, CancellationToken.None);
        var prepared = new ViewerCachedOriginal(firstDecode.Bitmap, 32, firstDecode.Hash);
        var reused = PhotoViewerImageLoader.LoadVerified(before, 32, CancellationToken.None, prepared);
        if (!ReferenceEquals(prepared.Bitmap, reused.Bitmap))
            throw new Exception("Verified cached original was redundantly decoded.");
        var stamp = File.GetLastWriteTimeUtc(path);
        var length = new FileInfo(path).Length;
        WriteTiff(200);
        File.SetLastWriteTimeUtc(path, stamp);
        if (new FileInfo(path).Length != length)
            throw new Exception("Invalid same-stamp fixture.");
        var verified = PhotoViewerImageLoader.LoadVerified(before, 32, CancellationToken.None, prepared);
        if (ReferenceEquals(prepared.Bitmap, verified.Bitmap))
            throw new Exception("A stale cached original survived a same-length, same-stamp replacement.");
        if (before.ContentFingerprint.SequenceEqual(verified.Hash))
            throw new Exception("Viewer accepted unchanged stamp as unchanged pixels.");
        var rebuilt = scanner.ScanFile(root, path, forceContentRefresh: true);
        if (rebuilt.Updated != 1 || rebuilt.Failed != 0)
            throw new Exception($"Changed bytes did not force a full thumbnail rebuild: {rebuilt}.");
        var after = new PhotoViewerImageRepository(db).Get(old.ImageId)!;
        var replacement = cache.GetIndexEntry(tier, old.ImageId)!;
        if (after.ContentFingerprint is null || !after.ContentFingerprint.SequenceEqual(verified.Hash) ||
            (replacement.PackFile == old.PackFile && replacement.ByteOffset == old.ByteOffset))
            throw new Exception("Fingerprint or packed thumbnail was not replaced.");
    }

    private static void TargetedThumbnailRebuildRetainsNeighbor()
    {
        using var sandbox = new Sandbox();
        var firstPath = Path.Combine(sandbox.Images, "refresh-one.jpg");
        var secondPath = Path.Combine(sandbox.Images, "refresh-two.jpg");
        WriteJpeg(firstPath);
        WriteJpeg(secondPath);
        var (db, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Could not prepare manual thumbnail refresh fixture.");
        var repository = new BrowseCacheRepository(db);
        var profiles = new BrowseThumbnailProfileRepository(db);
        var tier = profiles.Get().Tiers[0];
        var entries = repository.GetIndex(tier).ToArray();
        if (entries.Length != 2) throw new Exception("Missing refresh fixtures.");
        using var cache = new BrowseThumbnailPageCache();
        cache.SetIndex(entries);
        cache.WarmRangeAsync(0, 1).GetAwaiter().GetResult();
        if (!cache.TryGet(0, out var earlier) || earlier is null ||
            !cache.TryGet(1, out var neighbor) || neighbor is null)
            throw new Exception("Initial thumbnails not decoded.");

        var builder = new BrowseCacheBuilder(repository, profiles);
        builder.RebuildSingleImage(entries[0].ImageId);
        var newer = repository.GetIndexEntry(tier, entries[0].ImageId)
            ?? throw new Exception("Requested thumbnail was not rebuilt.");
        if (newer.PackFile == entries[0].PackFile &&
            newer.ByteOffset == entries[0].ByteOffset)
            throw new Exception("Refresh reused existing packed thumbnail bytes.");
        using var reader = new PackedThumbnailReader();
        var decoded = reader.Load(newer)
            ?? throw new Exception("Regenerated thumbnail cannot be decoded.");
        cache.ReplaceThumbnailEntries(
            new Dictionary<long, BrowseThumbnailIndexEntry>
                { [entries[0].ImageId] = newer },
            new Dictionary<long, BitmapSource>
                { [entries[0].ImageId] = decoded });
        if (!cache.TryGet(0, out var replaced) ||
            !ReferenceEquals(decoded, replaced) ||
            !cache.TryGet(1, out var preserved) ||
            !ReferenceEquals(neighbor, preserved))
            throw new Exception("Targeted refresh evicted another decoded thumbnail.");

        // A source that went offline must not destroy its last good cache.
        File.Move(firstPath, firstPath + ".offline");
        try
        {
            try
            {
                builder.RebuildSingleImage(entries[0].ImageId);
                throw new Exception("An offline original unexpectedly refreshed.");
            }
            catch (FileNotFoundException) { }
            var stillValid = repository.GetIndexEntry(tier, entries[0].ImageId);
            if (stillValid is null ||
                stillValid.ByteOffset != newer.ByteOffset ||
                stillValid.PackFile != newer.PackFile)
                throw new Exception("Failed refresh deleted the last good thumbnail.");
        }
        finally
        {
            File.Move(firstPath + ".offline", firstPath);
        }
    }

    private static void GallerySortUsesCatalogMetadata()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "catalog-sort.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original",
            "-EXIF:DateTimeOriginal=2020:01:09 10:11:12", path);
        var created = new DateTime(2021, 4, 3, 5, 6, 7, DateTimeKind.Utc);
        File.SetCreationTimeUtc(path, created);
        var file = new FileInfo(path);
        var (db, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Sort metadata fixture failed initial scan.");

        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        var entries = new BrowseCacheRepository(db).GetIndex(tier);
        if (entries.Count != 1) throw new Exception("Fixture image missing from pack index.");
        var entry = entries[0];
        if (entry.TakenUtcTicks !=
                new DateTime(2020, 1, 9, 10, 11, 12).Ticks ||
            entry.CreatedUtcTicks != file.CreationTimeUtc.Ticks ||
            entry.ModifiedUtcTicks != file.LastWriteTimeUtc.Ticks ||
            entry.FileSize != file.Length ||
            entry.OriginalWidth < 1 || entry.OriginalHeight < 1)
            throw new Exception(
                "Sort key not read from authoritative EXIF/file catalog metadata.");

        // An unchanged scan cannot reprocess a whole photo just to expose
        // an existing sort key. The image and thumbnail pack identities
        // remain unchanged across a no-op scan.
        var imageId = entry.ImageId;
        var pack = (entry.PackFile, entry.ByteOffset, entry.ByteLength);
        var second = scanner.Scan(root);
        var after = new BrowseCacheRepository(db).GetIndex(tier).Single();
        if (second.Failed != 0 || after.ImageId != imageId ||
            (after.PackFile, after.ByteOffset, after.ByteLength) != pack)
            throw new Exception("Sorting metadata created duplicate images or thumbnails.");
    }

    private static void ExternalWorkspaceEditKeepsOriginalAndScope()
    {
        // The editor's working copy may receive an internal crop BEFORE
        // the user approves the external Save/SaveCopy. The regular image
        // writer must reuse its renderer but NEVER create an Undo entry for
        // this transient workspace or modify the catalog original.
        var root = Path.Combine(Path.GetTempPath(),
            "PCasa-ExternalResultCrop-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "external-workspace");
        Directory.CreateDirectory(workspace);
        var original = Path.Combine(root, "original.jpg");
        var edited = Path.Combine(workspace, "topaz-result.jpg");
        try
        {
            const int width = 200, height = 120;
            var bytes = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                bytes[i] = (byte)x;
                bytes[i + 1] = (byte)y;
                bytes[i + 2] = 120;
                bytes[i + 3] = 255;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96,
                PixelFormats.Bgra32, null, bytes, width * 4);
            EditableImageFormats.Encode(bitmap, original);
            File.Copy(original, edited);
            var originalHash = SHA256.HashData(File.ReadAllBytes(original));
            var edit = typeof(JpegCropWriter).GetMethod(
                "EditExternalWorkspaceResult",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static)
                ?? throw new Exception(
                    "External workspace crop is not routed through the shared image writer.");
            var steps = new[]
            {
                new PhotoEditStep("crop", .1, .1, .8, .8)
            };
            // A caller must never bypass the isolated working folder and
            // accidentally apply this temporary edit to the real source.
            try
            {
                edit.Invoke(null, [original, workspace, steps,
                    CancellationToken.None]);
                throw new Exception("External crop accepted an original outside the workspace.");
            }
            catch (System.Reflection.TargetInvocationException e)
                when (e.InnerException is InvalidDataException) { }

            string internalResult;
            try
            {
                internalResult = (string)edit.Invoke(null, [edited, workspace, steps,
                    CancellationToken.None])!;
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                throw new Exception("Workspace crop failed.", e.InnerException ?? e);
            }
            // Alpha.48 deliberately leaves the Topaz-owned file unmodified:
            // another process may still have it open without FILE_SHARE_DELETE.
            // The one private edited output is passed to the external commit.
            if (!Path.GetDirectoryName(internalResult)!.Equals(
                    Path.Combine(workspace, ".pcasa-internal"),
                    StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(internalResult).Equals("result.jpg",
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception(
                    "External crop was not staged in the private PCasa workspace.");
            var actual = EditableImageFormats.Dimensions(internalResult);
            if (actual.Width != 160 || actual.Height != 96)
                throw new Exception(
                    $"Topaz workspace crop used preview rather than full-res pixels: " +
                    $"{actual.Width}x{actual.Height}.");
            var untouchedExport = EditableImageFormats.Dimensions(edited);
            if (untouchedExport.Width != width || untouchedExport.Height != height)
                throw new Exception("Internal crop modified the external editor's export.");
            if (!SHA256.HashData(File.ReadAllBytes(original))
                    .SequenceEqual(originalHash))
                throw new Exception("Cropping an external result touched the gallery original.");
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            if (files.Length != 3 || !files.Contains(original) ||
                !files.Contains(edited) || !files.Contains(internalResult))
                throw new Exception(
                    "External crop created additional work files or sidecars.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void PerFolderSortAllFields()
    {
        // Tree order intentionally differs from both numeric folder ID and
        // each image key: no sort mode may interleave photo-folder sections.
        var entries = new[]
        {
            new BrowseThumbnailIndexEntry(1, 30, 96, "test.pack", 0, 100, 96, 96,
                "Zed.jpg", FileSize: 100, ModifiedUtcTicks: 200,
                CreatedUtcTicks: 500, TakenUtcTicks: 900,
                OriginalWidth: 4000, OriginalHeight: 2000),
            new BrowseThumbnailIndexEntry(2, 30, 96, "test.pack", 100, 100, 96, 96,
                "Alpha.jpg", FileSize: 300, ModifiedUtcTicks: 300,
                CreatedUtcTicks: 100, TakenUtcTicks: null,
                OriginalWidth: 1000, OriginalHeight: 1000),
            new BrowseThumbnailIndexEntry(3, 30, 96, "test.pack", 200, 100, 96, 96,
                "Middle.jpg", FileSize: 200, ModifiedUtcTicks: 100,
                CreatedUtcTicks: 300, TakenUtcTicks: 800,
                OriginalWidth: 2000, OriginalHeight: 1500),
            new BrowseThumbnailIndexEntry(4, 20, 96, "test.pack", 300, 100, 96, 96,
                "Beta.jpg", FileSize: 200, ModifiedUtcTicks: 300,
                CreatedUtcTicks: 100, TakenUtcTicks: 600,
                OriginalWidth: 500, OriginalHeight: 500),
            new BrowseThumbnailIndexEntry(5, 20, 96, "test.pack", 400, 100, 96, 96,
                "Able.jpg", FileSize: 100, ModifiedUtcTicks: 100,
                CreatedUtcTicks: 300, TakenUtcTicks: null,
                OriginalWidth: 800, OriginalHeight: 800)
        };
        var positions = new Dictionary<long, int> { [20] = 0, [30] = 1 };
        static long[] Ids(IReadOnlyList<BrowseThumbnailIndexEntry> images)
            => images.Select(item => item.ImageId).ToArray();
        void Expect(GallerySortField field, bool descending, params long[] expected)
        {
            var actual = Ids(GalleryFolderOrdering.Order(entries, positions,
                new GallerySortOptions(field, descending)));
            if (!actual.SequenceEqual(expected))
                throw new Exception(
                    $"Sort {field} desc={descending}: expected " +
                    string.Join(",", expected) + " found " +
                    string.Join(",", actual));
        }
        // Folder 20 ALWAYS precedes folder 30, even when descending.
        Expect(GallerySortField.Name, false, 5, 4, 2, 3, 1);
        Expect(GallerySortField.Name, true, 4, 5, 1, 3, 2);
        Expect(GallerySortField.Size, false, 5, 4, 1, 3, 2);
        Expect(GallerySortField.Modified, false, 5, 4, 3, 1, 2);
        Expect(GallerySortField.Created, false, 4, 5, 2, 3, 1);
        // Missing EXIF capture time is always last, without filesystem fallback.
        Expect(GallerySortField.Captured, false, 4, 5, 3, 1, 2);
        Expect(GallerySortField.Captured, true, 4, 5, 1, 3, 2);
        Expect(GallerySortField.Dimensions, false, 4, 5, 2, 3, 1);
        Expect(GallerySortField.Size, true, 4, 5, 2, 3, 1);
        // Repeated sorting with the same rule must keep index identity.
        var preordered = GalleryFolderOrdering.Order(entries, positions,
            GallerySortOptions.Default);
        if (!ReferenceEquals(preordered, GalleryFolderOrdering.Order(
                preordered, positions, GallerySortOptions.Default)))
            throw new Exception("Identical gallery sort invalidated stable cached index.");
        // Two newly discovered folders with no tree projection yet must
        // still form separate photo sections.
        var unknownPositions = new Dictionary<long, int>();
        var unknown = GalleryFolderOrdering.Order(entries, unknownPositions,
            GallerySortOptions.Default);
        if (unknown.Select(x => x.PhotoFolderId).Distinct().Count() != 2 ||
            unknown.Select(x => x.PhotoFolderId).ToArray()
                .SequenceEqual(new long[] { 20, 20, 30, 30, 30 }) == false)
            throw new Exception("Unknown folder positions mixed image sections.");
    }

    private static void ChangedIndexRetainsUnmodifiedImages()
    {
        using var sandbox = new Sandbox();
        foreach (var name in new[] { "a.jpg", "b.jpg", "c.jpg" })
            WriteJpeg(Path.Combine(sandbox.Images, name));
        var (db, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Cannot prepare indexed image trio.");
        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        var entries = new BrowseCacheRepository(db).GetIndex(tier).ToArray();
        if (entries.Length != 3)
            throw new Exception("Expected exactly three independent cache identities.");

        using var cache = new BrowseThumbnailPageCache();
        cache.SetIndex(entries);
        cache.WarmRangeAsync(0, 2).GetAwaiter().GetResult();
        if (!cache.TryGet(0, out var a) || a is null ||
            !cache.TryGet(1, out var b) || b is null ||
            !cache.TryGet(2, out var c) || c is null)
            throw new Exception("Initial thumbnail page did not load all images.");

        // Relocating one indexed photo changes folder identity and moves it
        // to another position, shifting unrelated photos' ordinal/page.
        // Neither the source index position nor an unchanged folder ID
        // can authorize displaying the WRONG cached bitmap.
        var relocated = entries[0] with
        {
            FileName = "relocated.jpg",
            PhotoFolderId = entries[0].PhotoFolderId + 1000
        };
        cache.SetIndex(new[] { entries[2], relocated, entries[1] });
        if (!cache.TryGet(0, out var retainedC) || !ReferenceEquals(c, retainedC) ||
            !cache.TryGet(2, out var retainedB) || !ReferenceEquals(b, retainedB))
            throw new Exception(
                "Changing one folder emptied unrelated gallery pictures before page reload.");
        if (!cache.TryGet(1, out var relocatedPixels) ||
            !ReferenceEquals(a, relocatedPixels))
            throw new Exception(
                "Moving an unchanged image unnecessarily discarded its decoded pixels.");

        // A changed pack span cannot reuse old pixels merely because the
        // image ID remains the same: cache bytes, not path, own identity.
        cache.SetIndex(new[]
        {
            entries[2],
            relocated with { ByteOffset = relocated.ByteOffset + 999 },
            entries[1]
        });
        if (cache.TryGet(1, out var wrongPixels) &&
            ReferenceEquals(a, wrongPixels))
            throw new Exception("Changed cache bytes reused stale decoded pixels.");

        cache.SetIndex(Array.Empty<BrowseThumbnailIndexEntry>());
        if (cache.TryGet(0, out _))
            throw new Exception("Empty gallery reused thumbnails from the prior index.");
    }

    private static void SingleImageCatalogProjectionMatchesFullIndex()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "single-projection.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Failed to prepare projection image.");
        var catalog = new ImageCatalogRepository(db);
        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        var browse = new BrowseCacheRepository(db);
        var full = browse.GetIndex(tier).Single();
        var targeted = browse.GetIndexEntry(tier, full.ImageId);
        if (targeted != full ||
            browse.GetIndexEntry(tier, long.MaxValue) is not null)
            throw new Exception("Single-image gallery projection differed from full index.");

        var expectedFolder = catalog.GetPhotoFolders().Single();
        var sourceFolderId = catalog.GetImagePhotoFolderId(full.ImageId);
        if (sourceFolderId != expectedFolder.Id ||
            catalog.GetPhotoFolderSummary(expectedFolder.Id) != expectedFolder)
            throw new Exception("Targeted folder summary differed from full folder catalog.");
        if(expectedFolder.IsRawFolder)throw new Exception("Ordinary JPEG directory was marked RAW.");
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET extension='.ARW' WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",full.ImageId);cmd.ExecuteNonQuery();
            if(catalog.GetPhotoFolderSummary(expectedFolder.Id)?.IsRawFolder!=true||
                !catalog.GetPhotoFolders().Single().IsRawFolder)throw new Exception("RAW directory was not projected.");
            cmd.CommandText="UPDATE images SET extension='.jpg' WHERE id=$id";cmd.ExecuteNonQuery();
            cmd.CommandText="UPDATE photo_folders SET is_raw_original=1 WHERE id=(SELECT photo_folder_id FROM images WHERE id=$id)";cmd.ExecuteNonQuery();
            if(catalog.GetPhotoFolderSummary(expectedFolder.Id)?.IsRawFolder!=true||
                !catalog.GetPhotoFolders().Single().IsRawFolder)throw new Exception("Defined RAW directory was not projected.");
        }
    }

    private static void ExclusionServiceRoundTrip()
    {
        using var sandbox = new Sandbox();
        var child = Path.Combine(sandbox.Images, "child");
        Directory.CreateDirectory(child);
        WriteJpeg(Path.Combine(child, "reinclude.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var observed = new List<bool>();
        var service = new FolderExclusionService(new FolderRepository(db), db,
            ExclusionTestScheduler.Value);
        service.ChangeAsync(root.Id, child, true,
            (_, _, excluded) =>
            {
                observed.Add(excluded);
                if (new ImageCatalogRepository(db).CountAll() != 0 ||
                    new FolderRepository(db).GetExcludedPaths(root.Id).Count == 0)
                    throw new Exception("Published exclusion exposed only half of the commit.");
            }).GetAwaiter().GetResult();
        Require(db, 0);
        if (!new CatalogRemovalService(db).HasPendingMaintenance())
            throw new Exception("User-excluded subtree did not defer cache cleanup.");
        if (!File.Exists(Path.Combine(child, "reinclude.jpg")))
            throw new Exception("Excluding a subtree deleted an original image.");
        if (!new FolderRepository(db).GetExcludedPaths(root.Id)
                .Any(path => string.Equals(path, child, StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Exclusion was not persisted.");
        service.ChangeAsync(root.Id, child, false,
            (_, _, excluded) => observed.Add(excluded)).GetAwaiter().GetResult();
        scanner.Scan(root);
        Require(db, 1);
        if (!observed.SequenceEqual(new[] { true, false }))
            throw new Exception("Notifications must follow the actual persisted change.");
    }

    // The manager's entire OK decision uses one SQLite commit with the
    // exact same exclusion transition used by the context-menu service.

    // A SQL failure AFTER new exclusion rules have been written must roll
    // back those rules, catalog rows, source generation and cleanup marker.
    private static void ExclusionCommitRollback()
    {
        using var sandbox = new Sandbox();
        var excluded = Path.Combine(sandbox.Images, "Rollback");
        Directory.CreateDirectory(excluded);
        var photo = Path.Combine(excluded, "original.jpg");
        WriteJpeg(photo);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var repository = new FolderRepository(db);
        var generation = repository.GetSourceState(root.CanonicalPath)!.Value.Generation;
        using (var connection = db.OpenConnection())
        using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = """
                CREATE TRIGGER pcasa_test_exclusion_failure
                BEFORE DELETE ON images
                BEGIN SELECT RAISE(ABORT, 'simulate catalog delete failure'); END;
                """;
            trigger.ExecuteNonQuery();
        }
        try
        {
            var failed = false;
            try
            {
                new FolderExclusionService(repository, db,
                    ExclusionTestScheduler.Value)
                    .ChangeAsync(root.Id, excluded, true).GetAwaiter().GetResult();
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { failed = true; }
            if (!failed)
                throw new Exception("Injected catalog failure did not abort exclusion.");
        }
        finally
        {
            using var connection = db.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER IF EXISTS pcasa_test_exclusion_failure;";
            command.ExecuteNonQuery();
        }
        if (repository.GetExcludedPaths(root.Id).Count != 0 ||
            repository.GetSourceState(root.CanonicalPath)!.Value.Generation != generation)
            throw new Exception("Failed exclusion left a committed rule or generation.");
        Require(db, 1);
        if (!File.Exists(photo))
            throw new Exception("Failed catalog operation damaged an original.");
    }

    // This reproduces the pre-atomic crash gap without modifying originals:
    // exclusion metadata was persisted, but pruning never started.
    private static void LegacyExclusionRecovery()
    {
        using var sandbox = new Sandbox();
        var excluded = Path.Combine(sandbox.Images, "Legacy");
        Directory.CreateDirectory(excluded);
        var photo = Path.Combine(excluded, "original.jpg");
        WriteJpeg(photo);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var folders = new FolderRepository(db);
        folders.SetExcluded(root.Id, excluded, true);
        Require(db, 1); // Simulates crash before legacy cleanup.
        db.Initialize(); // Simulates opening the persistent catalog after restart.
        var reconcile = new FolderManagerSelectionService(db);
        if (reconcile.ReconcilePersistedExclusions() != 1)
            throw new Exception("Restart did not reconcile the legacy exclusion.");
        Require(db, 0);
        if (folders.GetExcludedPaths(root.Id).Count != 1 ||
            !File.Exists(photo))
            throw new Exception("Legacy recovery changed desired rules or original.");
        if (!new CatalogRemovalService(db).HasPendingMaintenance())
            throw new Exception("Legacy cleanup was not deferred for idle compaction.");
        if (reconcile.ReconcilePersistedExclusions() != 0)
            throw new Exception("Repeated exclusion recovery was not idempotent.");
        folders.SetExcluded(root.Id, excluded, false);
        scanner.Scan(root);
        Require(db, 1);
    }

    private static void ManagerRootNarrowingPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        var first = Path.Combine(sandbox.Images, "IndexedA");
        var second = Path.Combine(sandbox.Images, "IndexedB");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var firstFile = Path.Combine(first, "old-a.jpg");
        var secondFile = Path.Combine(second, "old-b.jpg");
        WriteJpeg(firstFile);
        WriteJpeg(secondFile);
        var firstBytes = File.ReadAllBytes(firstFile);
        var secondBytes = File.ReadAllBytes(secondFile);
        var (db, parent, scanner) = sandbox.Prepare();
        scanner.Scan(parent);
        Require(db, 2);
        var photoIds = new ImageCatalogRepository(db).GetPhotoFolders()
            .ToDictionary(item => item.LocalPath,
                item => item.Id, StringComparer.OrdinalIgnoreCase);
        if (!photoIds.ContainsKey(first) || !photoIds.ContainsKey(second))
            throw new Exception("Narrowing fixture did not catalog both image folders.");

        var packed = new BrowseCacheRepository(db);
        new BrowseCacheBuilder(packed, new BrowseThumbnailProfileRepository(db))
            .BuildMissing(cancellationToken: CancellationToken.None);
        var imageIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var thumbnailCounts = new Dictionary<long, long>();
        using (var connection = db.OpenConnection())
        using (var read = connection.CreateCommand())
        {
            read.CommandText = """
                SELECT id,local_path,
                       (SELECT COUNT(*) FROM thumbnail_entries t
                        WHERE t.image_id=i.id)
                FROM images i ORDER BY local_path;
                """;
            using var rows = read.ExecuteReader();
            while (rows.Read())
            {
                imageIds[rows.GetString(1)] = rows.GetInt64(0);
                thumbnailCounts[rows.GetInt64(0)] = rows.GetInt64(2);
            }
        }
        if (imageIds.Count != 2 || thumbnailCounts.Values.Any(count => count == 0))
            throw new Exception("Narrowing fixture did not create packed previews.");

        using (var connection = db.OpenConnection())
        using (var tags = connection.CreateCommand())
        {
            tags.CommandText = """
                INSERT INTO image_tags(image_id,keywords,source_modified_utc_ticks)
                SELECT id,'PCasaNarrowing',modified_utc_ticks FROM images
                WHERE local_path=$path
                ON CONFLICT(image_id) DO UPDATE SET keywords='PCasaNarrowing';
                """;
            tags.Parameters.AddWithValue("$path", firstFile);
            tags.ExecuteNonQuery();
        }
        // One existing image directory created via PCasa must retain its
        // ownership record when the covering root is replaced.
        var created = Path.Combine(first, "CreatedEmpty");
        new FolderRepository(db).RegisterCreatedDirectory(parent.Id, created);
        var requested = new FolderManagerSelection(
            [
                new FolderManagerRootChoice(first, Array.Empty<string>(), false),
                new FolderManagerRootChoice(second, Array.Empty<string>(), false)
            ], BackgroundScanEnabled: false);
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                new FolderManagerSelectionService(db).Apply(requested, canceled.Token);
                throw new Exception("Canceled root narrowing mutated the DB.");
            }
            catch (OperationCanceledException) { }
        }
        if (new FolderRepository(db).GetAll().Count != 1)
            throw new Exception("Canceled root narrowing removed the broad root.");

        if (!new FolderManagerSelectionService(db).Apply(requested))
            throw new Exception("Root narrowing made no persistent changes.");
        var replacementRoots = new FolderRepository(db).GetAll();
        if (replacementRoots.Count != 2 ||
            replacementRoots.Any(r => r.Id == parent.Id))
            throw new Exception("Broad monitoring root was not replaced.");

        var expectedOwner = replacementRoots.ToDictionary(
            item => item.LocalPath, item => item.Id,
            StringComparer.OrdinalIgnoreCase);
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.id,i.local_path,i.folder_id,i.photo_folder_id,
                       (SELECT COUNT(*) FROM thumbnail_entries t
                        WHERE t.image_id=i.id) AS thumbs
                FROM images i ORDER BY i.local_path;
                """;
            using var reader = command.ExecuteReader();
            var count = 0;
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var imagePath = reader.GetString(1);
                var directory = Path.GetDirectoryName(imagePath)!;
                if (!imageIds.TryGetValue(imagePath, out var oldId) ||
                    id != oldId ||
                    reader.GetInt64(2) != expectedOwner[directory] ||
                    reader.GetInt64(3) != photoIds[directory] ||
                    reader.GetInt64(4) != thumbnailCounts[id])
                    throw new Exception(
                        "Root narrowing changed an image ID, photo-folder ID, " +
                        "owner or packed thumbnail tiers.");
                count++;
            }
            if (count != 2)
                throw new Exception("Root narrowing lost indexed pictures.");
        }
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT keywords FROM image_tags WHERE image_id=$id;";
            command.Parameters.AddWithValue("$id", imageIds[firstFile]);
            if ((string?)command.ExecuteScalar() != "PCasaNarrowing")
                throw new Exception("Root narrowing lost embedded tag index.");
        }
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT COUNT(*) FROM created_photo_directories
                WHERE monitored_folder_id=$owner AND local_path=$path;
                """;
            command.Parameters.AddWithValue("$owner", expectedOwner[first]);
            command.Parameters.AddWithValue("$path", created);
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new Exception("Root narrowing lost PCasa-created directories.");
        }
        if (!File.ReadAllBytes(firstFile).SequenceEqual(firstBytes) ||
            !File.ReadAllBytes(secondFile).SequenceEqual(secondBytes))
            throw new Exception("Changing monitored roots modified original files.");
    }

    private static void FolderManagerSelectionCommitsAtomically()
    {
        using var sandbox = new Sandbox();
        var a = Path.Combine(sandbox.Images, "A");
        var b = Path.Combine(sandbox.Images, "B");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        WriteJpeg(Path.Combine(a, "a.jpg"));
        WriteJpeg(Path.Combine(b, "b.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        var repository = new FolderRepository(db);
        var childRoot = Path.Combine(Path.GetDirectoryName(sandbox.Images)!, "Separate");
        Directory.CreateDirectory(childRoot);
        WriteJpeg(Path.Combine(childRoot, "new.jpg"));

        var selection = new FolderManagerSelection(
            new[]
            {
                new FolderManagerRootChoice(root.LocalPath, new[] { a }, false),
                new FolderManagerRootChoice(childRoot, Array.Empty<string>(), false)
            }, BackgroundScanEnabled: false);

        // The dialog is an in-memory view model. Constructing/changing it
        // must not mutate SQLite; a canceled commit must be a full rollback.
        if (repository.GetAll().Count != 1 || repository.GetExcludedPaths(root.Id).Count != 0)
            throw new Exception("An unconfirmed folder decision changed the database.");

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                new FolderManagerSelectionService(db).Apply(selection, canceled.Token);
                throw new Exception("Canceled folder manager transaction was committed.");
            }
            catch (OperationCanceledException) { }
        }
        Require(db, 2);
        if (repository.GetAll().Count != 1 || repository.GetExcludedPaths(root.Id).Count != 0)
            throw new Exception("Cancel left a partially changed root/exclusion.");

        if (!new FolderManagerSelectionService(db).Apply(selection))
            throw new Exception("Manager OK reported no changes.");
        if (repository.GetAll().Count != 2 ||
            repository.GetExcludedPaths(root.Id).Count != 1 ||
            new ImageCatalogRepository(db).CountAll() != 1)
            throw new Exception("Manager OK did not atomically add the root and prune exclusion.");
        var added = repository.GetAll().Single(f => string.Equals(
            f.LocalPath, childRoot, StringComparison.OrdinalIgnoreCase));
        if (!repository.GetPendingInitialScans().Any(f => f.Id == added.Id))
            throw new Exception("New root was not queued for the scheduler after OK.");
        scanner.Scan(added);
        Require(db, 2);
        if (repository.GetPendingInitialScans().Any(f => f.Id == added.Id))
            throw new Exception("The accepted initial import was not acknowledged.");

        var unchanged = new FolderManagerSelection(
            new[]
            {
                new FolderManagerRootChoice(root.LocalPath, new[] { a }, false),
                new FolderManagerRootChoice(childRoot, Array.Empty<string>(), false)
            }, BackgroundScanEnabled: false);
        if (new FolderManagerSelectionService(db).Apply(unchanged))
            throw new Exception("Reopening and accepting unchanged manager selection mutated the catalog.");
        Require(db, 2);

        var reincluded = new FolderManagerSelection(
            new[]
            {
                new FolderManagerRootChoice(root.LocalPath, Array.Empty<string>(), false),
                new FolderManagerRootChoice(childRoot, Array.Empty<string>(), false)
            }, BackgroundScanEnabled: false);
        if (!new FolderManagerSelectionService(db).Apply(reincluded))
            throw new Exception("Subtree re-inclusion was not persisted.");
        if (!repository.GetPendingInitialScans().Any(f => f.Id == root.Id))
            throw new Exception("Re-included subtree did not request a prioritized root scan.");
        scanner.Scan(root);
        Require(db, 3);
    }

    private static void NewlyAddedFolderInitialImportSurvivesRestart()
    {
        using var sandbox = new Sandbox();
        var (db, root, scanner) = sandbox.Prepare();
        var folders = new FolderRepository(db);

        // A monitored root is durable and discoverable in the folder tree
        // BEFORE even the first image has been scanned or cached.
        if (new FolderRepository(db).GetAll().All(f => f.Id != root.Id) ||
            new ImageCatalogRepository(db).CountAll() != 0 ||
            folders.GetPendingInitialScans().All(f => f.Id != root.Id))
            throw new Exception("Adding an empty root was not instantly persisted with its scan request.");

        // Simulate a shutdown/cancellation before import: only DB state
        // survives, not any in-memory task, timer or enabled watcher.
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                scanner.Scan(root, cancellationToken: canceled.Token);
                throw new Exception("Canceled initial scan was silently accepted.");
            }
            catch (OperationCanceledException) { }
        }
        if (new FolderRepository(db).GetPendingInitialScans().All(f => f.Id != root.Id))
            throw new Exception("Canceled first import lost its durable request.");

        var photo = Path.Combine(sandbox.Images, "first.jpg");
        WriteJpeg(photo);
        var generationBefore = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        scanner.Scan(root);
        Require(db, 1);
        if (new FolderRepository(db).GetPendingInitialScans().Any(f => f.Id == root.Id))
            throw new Exception("Successful full import did not acknowledge its durable request.");

        // Remove and immediately re-add the same path. The old source token
        // cannot acknowledge or overwrite the newer root's pending import.
        folders.Remove(root.Id);
        folders.Add(sandbox.Images);
        var replacement = new FolderRepository(db).GetAll().Single();
        if (replacement.Id == root.Id ||
            new FolderRepository(db).GetPendingInitialScans().All(f => f.Id != replacement.Id))
            throw new Exception("Re-added folder was not independently queued for first import.");
        if (folders.CompleteInitialScan(replacement.Id, generationBefore))
            throw new Exception("Obsolete initial scan acknowledged a newer re-add.");
        if (folders.GetPendingInitialScans().All(f => f.Id != replacement.Id))
            throw new Exception("Old scan erased the new import request.");
        scanner.Scan(replacement);
        Require(db, 1);
        if (new FolderRepository(db).GetPendingInitialScans().Count != 0)
            throw new Exception("Re-added folder import did not converge.");
    }

    private static void SourceGenerationSurvivesReAdd()
    {
        using var sandbox = new Sandbox();
        var (db, root, _) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        (long generation, long present) State()
        {
            using var connection = db.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT generation, desired_present
                FROM scheduler_sources WHERE canonical_path = $path;
                """;
            command.Parameters.AddWithValue("$path", root.CanonicalPath);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new Exception("Durable source identity missing.");
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        var initial = State();
        if (initial != (1L, 1L)) throw new Exception("Unexpected initial source generation.");
        folders.Add(sandbox.Images);
        if (State() != initial) throw new Exception("Duplicate add changed source generation.");
        folders.Remove(root.Id);
        if (State() != (2L, 0L)) throw new Exception("Removal did not fence old work.");
        folders.Add(sandbox.Images);
        if (State() != (3L, 1L)) throw new Exception("Re-add did not advance source generation.");
        db.Initialize();
        if (State() != (3L, 1L)) throw new Exception("Migration reset existing source generation.");
    }

    private static void ReincludeAfterExclusionRestoresCatalogOnScan()
    {
        using var sandbox = new Sandbox();
        var child = Path.Combine(sandbox.Images, "child");
        Directory.CreateDirectory(child);
        var original = Path.Combine(child, "keep.jpg");
        WriteJpeg(original);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        var service = new FolderExclusionService(new FolderRepository(db), db,
            ExclusionTestScheduler.Value);
        var reincluded = false;
        service.ChangeAsync(root.Id, child, true,
            (_, _, excluded) =>
            {
                if (!excluded) return;
                service.ChangeAsync(root.Id, child, false)
                    .GetAwaiter().GetResult();
                reincluded = true;
            }).GetAwaiter().GetResult();

        if (!reincluded)
            throw new Exception("The controlled re-inclusion point was not reached.");
        if (new FolderRepository(db).GetExcludedPaths(root.Id).Count != 0)
            throw new Exception("The newer inclusion decision was not persisted.");
        // The first exclusion and its catalog pruning are one commit.
        // Re-inclusion persists a new scan obligation; the original file
        // returns through the existing scanner, never a stale cleanup.
        Require(db, 0);
        scanner.Scan(root);
        Require(db, 1);
        if (!File.Exists(original))
            throw new Exception("The original file was unexpectedly removed.");
    }

    private static void StructuralScanScopes()
    {
        var scope = Path.Combine(Path.GetTempPath(), "PCasaStructuralScopes");
        var a = Path.Combine(scope, "Desktop");
        var b = Path.Combine(scope, "Pictures");
        var separate = Path.Combine(scope + "-unrelated", "Pictures");
        var excluded = Path.Combine(b, "Private");
        var included = Path.Combine(excluded, "Public");
        var nested = Path.Combine(b, "NestedRoot");
        MonitoredFolder Root(long id,string path) =>
            new() { Id=id, LocalPath=path, CanonicalPath=path };
        var config = new (MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
            IReadOnlyList<string> IncludedPaths)[]
        {
            (Root(1,a),Array.Empty<string>(),Array.Empty<string>()),
            (Root(2,b),new[]{excluded},new[]{included}),
            (Root(3,separate),Array.Empty<string>(),Array.Empty<string>()),
            (Root(4,nested),Array.Empty<string>(),Array.Empty<string>())
        };
        var targets = FolderExclusionRules.ManualScanTargets(scope,config);
        if(!targets.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]{a,b,nested}))
            throw new Exception("Structural node did not resolve exactly its registered roots.");
        if(!FolderExclusionRules.ManualScanTargets(excluded,config).SequenceEqual(new[]{included}) ||
            FolderExclusionRules.ManualScanTargets(Path.Combine(scope,"Unmonitored"),config).Length!=0 ||
            !FolderExclusionRules.ManualScanTargets(Path.Combine(a,"Child"),config)
                .SequenceEqual(new[]{Path.Combine(a,"Child")}))
            throw new Exception("Structural scope crossed monitoring or exclusion boundaries.");
        var tracker = new FolderScanStatusTracker();
        tracker.Set(a,"Ready",true);
        if(tracker.GetScope(targets) is not null)
            throw new Exception("One known child turned all unknown scopes green.");
        tracker.Set(b,"Pending",true);
        if(tracker.GetScope(targets)?.Code!="Pending")
            throw new Exception("Pending scope was hidden by a ready sibling.");
        tracker.Set(b,"Ready",true);
        if(tracker.GetScope(targets) is not null)
            throw new Exception("An outer root receipt must not verify an independent inner root.");
        tracker.Set(nested,"Failed",true);
        if(tracker.GetScope(targets)?.Code!="Failed")
            throw new Exception("Failed scope was hidden.");
        tracker.Set(nested,"Ready",true);
        if(tracker.GetScope(targets)?.Code!="Ready")
            throw new Exception("All verified scopes must aggregate to Ready.");
    }

    private static void NestedMonitoredRootOwnsExclusion()
    {
        using var sandbox = new Sandbox();
        var (db, outer, _) = sandbox.Prepare();
        var innerPath = Path.Combine(sandbox.Images, "Inner");
        var leaf = Path.Combine(innerPath, "Private");
        Directory.CreateDirectory(leaf);
        var folders = new FolderRepository(db);
        folders.Add(innerPath);
        var inner = folders.GetAll().Single(root =>
            string.Equals(root.LocalPath, innerPath, StringComparison.OrdinalIgnoreCase));
        if (FolderExclusionRules.FindOwner(leaf, folders.GetAll())?.Id != inner.Id)
            throw new Exception("Nested folder was incorrectly assigned to outer root.");
        folders.SetExcluded(inner.Id, leaf, true);
        var owner = FolderExclusionRules.FindOwner(leaf, folders.GetAll())
            ?? throw new Exception("Nested root disappeared.");
        if (!FolderExclusionRules.IsExcluded(
                leaf, folders.GetExcludedPaths(owner.Id)))
            throw new Exception(
                "A permissive outer root overrode the nested root's exclusion.");
        if (FolderExclusionRules.FindOwner(sandbox.Images, folders.GetAll())?.Id != outer.Id)
            throw new Exception("Non-nested paths stopped belonging to outer root.");
    }

    private static void ExclusionAdvancesGeneration()
    {
        using var sandbox = new Sandbox();
        var (db, root, _) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var child = Path.Combine(sandbox.Images, "Excluded");
        var g1 = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        folders.SetExcluded(root.Id, child, true);
        var g2 = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        if (g2 != g1 + 1) throw new Exception("Exclusion did not invalidate scans.");
        folders.SetExcluded(root.Id, child, true);
        if (folders.GetSourceState(root.CanonicalPath)!.Value.Generation != g2)
            throw new Exception("Duplicate request advanced source generation.");
        folders.SetExcluded(root.Id, child, false);
        if (folders.GetSourceState(root.CanonicalPath)!.Value.Generation != g2 + 1)
            throw new Exception("Re-inclusion did not invalidate scans.");
    }

    private static void StaleScanBatchRollsBack()
    {
        using var sandbox = new Sandbox();
        var (db, root, _) = sandbox.Prepare();
        var folders = new FolderRepository(db);
        var gen = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        using var session = new ImageCatalogRepository(db).CreateScanSession(
            root.CanonicalPath, root.Id, gen);
        folders.SetExcluded(root.Id, Path.Combine(sandbox.Images, "Excluded"), true);
        var rejected = false;
        try
        {
            session.GetOrCreatePhotoFolder(root.Id, sandbox.Images, root.CanonicalPath, "Old");
            session.FlushPending();
        }
        catch (OperationCanceledException) { rejected = true; }
        if (!rejected) throw new Exception("Old scan was allowed to commit.");
        using var dbRead = db.OpenConnection();
        using var command = dbRead.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM photo_folders;";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0)
            throw new Exception("Stale scan left a committed photo folder.");
    }

    private static void StaleScanCleanupPreservesImages()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "Keep.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var folders = new FolderRepository(db);
        var oldGen = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        folders.SetExcluded(root.Id, Path.Combine(sandbox.Images, "Excluded"), true);
        var rejected = false;
        try
        {
            new CatalogRemovalService(db).RemoveMissing(
                root.Id, sandbox.Images, new HashSet<string>(),
                sourceCanonicalPath: root.CanonicalPath, expectedGeneration: oldGen);
        }
        catch (OperationCanceledException) { rejected = true; }
        if (!rejected) throw new Exception("Old scan was allowed to prune.");
        Require(db, 1);
    }

    private static void StaleCacheCompletionPreservesRepairJob()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "new-version.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var repo = new BrowseCacheRepository(db);
        var profile = new BrowseThumbnailProfileRepository(db).Get();
        long imageId, oldTicks;
        using (var connection = db.OpenConnection())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, modified_utc_ticks FROM images LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new Exception("Test image missing.");
            imageId = reader.GetInt64(0);
            oldTicks = reader.GetInt64(1);
        }
        using (var connection = db.OpenConnection())
        using (var changed = connection.CreateCommand())
        {
            changed.CommandText = "UPDATE images SET modified_utc_ticks = $ticks WHERE id = $id;";
            changed.Parameters.AddWithValue("$ticks", oldTicks + 1);
            changed.Parameters.AddWithValue("$id", imageId);
            changed.ExecuteNonQuery();
        }
        using (var session = repo.CreateWriteSession())
        {
            session.MarkComplete(imageId, oldTicks, profile);
            session.Commit();
        }
        using var verify = db.OpenConnection();
        using var read = verify.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM browse_cache_jobs WHERE image_id = $id;";
        read.Parameters.AddWithValue("$id", imageId);
        if (Convert.ToInt64(read.ExecuteScalar()) != 1)
            throw new Exception("Old cache job cleared the new image's repair request.");
    }

    private static void StaleCacheWriteDoesNotReplaceCurrent()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "versioned.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var profile = new BrowseThumbnailProfileRepository(db).Get();
        var tier = profile.Tiers[0];
        long imageId, oldTicks;
        string oldPack;
        using (var connection = db.OpenConnection())
        {
            using var image = connection.CreateCommand();
            image.CommandText = "SELECT id, modified_utc_ticks FROM images LIMIT 1;";
            using var reader = image.ExecuteReader();
            if (!reader.Read()) throw new Exception("Test image missing.");
            imageId = reader.GetInt64(0);
            oldTicks = reader.GetInt64(1);
        }
        using (var connection = db.OpenConnection())
        {
            using var indexed = connection.CreateCommand();
            indexed.CommandText = "SELECT pack_file FROM thumbnail_entries WHERE image_id = $id AND tier = $tier;";
            indexed.Parameters.AddWithValue("$id", imageId);
            indexed.Parameters.AddWithValue("$tier", tier);
            oldPack = indexed.ExecuteScalar() as string
                ?? throw new Exception("Test thumbnail entry missing.");
            using var changed = connection.CreateCommand();
            changed.CommandText = "UPDATE images SET modified_utc_ticks = $ticks WHERE id = $id;";
            changed.Parameters.AddWithValue("$ticks", oldTicks + 1);
            changed.Parameters.AddWithValue("$id", imageId);
            changed.ExecuteNonQuery();
        }
        using (var session = new BrowseCacheRepository(db).CreateWriteSession())
        {
            session.Save(imageId, oldTicks, new PackedThumbnailLocation(
                tier, "stale-pack.pack", 0, 100, 100, 100));
            session.Commit();
        }
        using (var connection = db.OpenConnection())
        using (var indexed = connection.CreateCommand())
        {
            indexed.CommandText = "SELECT pack_file FROM thumbnail_entries WHERE image_id = $id AND tier = $tier;";
            indexed.Parameters.AddWithValue("$id", imageId);
            indexed.Parameters.AddWithValue("$tier", tier);
            if (!string.Equals(indexed.ExecuteScalar() as string, oldPack,
                    StringComparison.Ordinal))
                throw new Exception("Old image source overwrote a newer cache entry.");
        }
    }

    private static void OldBackgroundScanDoesNotPruneManualResults()
    {
        static async Task Check()
        {
            using var sandbox = new Sandbox();
            var first = Path.Combine(sandbox.Images, "first.jpg");
            var second = Path.Combine(sandbox.Images, "second.jpg");
            WriteJpeg(first);
            var (db, root, backgroundScanner) = sandbox.Prepare();
            backgroundScanner.Scan(root);
            Require(db, 1);

            var pausedAtReconciliation = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var finalProgress = new InlineProgress<ScanProgress>(scan =>
            {
                if (scan.CurrentFile is not null) return;
                pausedAtReconciliation.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            });
            var old = Task.Run(() => backgroundScanner.Scan(root, finalProgress));
            try
            {
                await pausedAtReconciliation.Task.WaitAsync(TimeSpan.FromSeconds(15));
                WriteJpeg(second);
                var folders = new FolderRepository(db);
                var previousGeneration = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
                var previousEpoch = folders.GetScanEpoch(root.CanonicalPath);
                var newerEpoch = folders.BeginManualScan(root.CanonicalPath);
                if (newerEpoch != previousEpoch + 1 ||
                    folders.GetSourceState(root.CanonicalPath)!.Value.Generation != previousGeneration)
                    throw new Exception("Manual scan did not advance its independent inventory epoch.");
                var manualScanner = new FolderScanner(
                    new ImageCatalogRepository(db), new ThumbnailCache(),
                    folders, new BrowseThumbnailProfileRepository(db));
                manualScanner.Scan(root);
                Require(db, 2);
            }
            finally
            {
                release.TrySetResult();
            }

            var oldResult = await old.WaitAsync(TimeSpan.FromSeconds(15));
            if (oldResult.Removed != 0)
                throw new Exception("Older background inventory was allowed to prune.");
            Require(db, 2);
        }
        Check().GetAwaiter().GetResult();
    }

    private static void StaleWatcherDeleteIsRejected()
    {
        using var sandbox = new Sandbox();
        var file = Path.Combine(sandbox.Images, "keep.jpg");
        WriteJpeg(file);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        var folders = new FolderRepository(db);
        var generation = folders.GetSourceState(root.CanonicalPath)!.Value.Generation;
        folders.SetExcluded(root.Id, Path.Combine(sandbox.Images, "Other"), true);
        var rejected = false;
        try
        {
            new CatalogRemovalService(db).RemovePath(root.Id, file,
                sourceCanonicalPath: root.CanonicalPath, expectedGeneration: generation);
        }
        catch (OperationCanceledException) { rejected = true; }
        if (!rejected) throw new Exception("Stale watcher work deleted catalog data.");
        Require(db, 1);
    }

    private sealed class InlineProgress<T>(Action<T> onProgress) : IProgress<T>
    {
        public void Report(T value) => onProgress(value);
    }

    private static void StaleScanFinalProgressRejectsPruning()
    {
        using var sandbox = new Sandbox();
        var deleted = Path.Combine(sandbox.Images, "deleted.jpg");
        var retained = Path.Combine(sandbox.Images, "retained.jpg");
        WriteJpeg(deleted);
        WriteJpeg(retained);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        File.Delete(deleted);
        var folders = new FolderRepository(db);
        var changes = 0;
        var callback = new InlineProgress<ScanProgress>(p =>
        {
            if (p.CurrentFile is not null) return;
            folders.SetExcluded(root.Id, Path.Combine(sandbox.Images, "Other"), true);
            changes++;
        });
        var canceled = false;
        try { scanner.Scan(root, callback); }
        catch (OperationCanceledException) { canceled = true; }
        if (!canceled || changes != 1)
            throw new Exception("Final scan boundary failed to reject obsolete work.");
        Require(db, 2);
        scanner.Scan(root);
        Require(db, 1);
    }

    private static void CanceledScanPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        var file = Path.Combine(sandbox.Images, "protected.jpg");
        WriteJpeg(file);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        File.Delete(file);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            scanner.Scan(root, cancellationToken: cancellation.Token);
            throw new Exception("A canceled scan unexpectedly succeeded.");
        }
        catch (OperationCanceledException) { }
        Require(db, 1);
    }

    private static void FinalProgressCancellationPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        var missing = Path.Combine(sandbox.Images, "missing.jpg");
        var present = Path.Combine(sandbox.Images, "present.jpg");
        WriteJpeg(missing);
        WriteJpeg(present);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        File.Delete(missing);

        using var cancellation = new CancellationTokenSource();
        var callbackRan = false;
        var progress = new SynchronousProgress<ScanProgress>(status =>
        {
            if (status.CurrentFile is not null) return;
            callbackRan = true;
            cancellation.Cancel();
        });

        try
        {
            scanner.Scan(root, progress, cancellation.Token);
            throw new Exception("Scan ignored cancellation during final progress.");
        }
        catch (OperationCanceledException) { }

        if (!callbackRan)
            throw new Exception("Final progress callback did not execute.");
        Require(db, 2); // No false delete after an interrupted scan.

        scanner.Scan(root);
        Require(db, 1); // Successful subsequent scan does reconcile.
    }

    private static void SourceLossAfterEnumerationPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        var removedImage = Path.Combine(sandbox.Images, "missing.jpg");
        WriteJpeg(removedImage);
        WriteJpeg(Path.Combine(sandbox.Images, "kept.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        File.Delete(removedImage);

        var disconnected = sandbox.Images + "-offline";
        var disconnectedAtEnd = false;
        var progress = new SynchronousProgress<ScanProgress>(status =>
        {
            if (status.CurrentFile is not null || disconnectedAtEnd) return;
            Directory.Move(sandbox.Images, disconnected);
            disconnectedAtEnd = true;
        });
        try
        {
            try
            {
                scanner.Scan(root, progress);
                throw new Exception("Scanner treated vanished root as a successful scan.");
            }
            catch (DirectoryNotFoundException) { }
            if (!disconnectedAtEnd)
                throw new Exception("Root disappearance was not simulated.");
            Require(db, 2);
        }
        finally
        {
            if (disconnectedAtEnd)
                Directory.Move(disconnected, sandbox.Images);
        }

        // Once the source reconnects, a complete healthy rescan may prune.
        scanner.Scan(root);
        Require(db, 1);
    }

    private static void RepeatedMonitorReconnectPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "survives.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        using var monitor = new BackgroundFolderMonitor();
        var events = new List<BackgroundFolderChange>();
        monitor.Changed += (_, item) => events.Add(item);
        var watched = new[] { root };
        var disconnected = sandbox.Images + "-disconnected";
        if (!monitor.Refresh(watched, enabled: true)[root.Id])
            throw new Exception("Initially reachable test root was reported offline.");

        // The second reconnect used to be a reproducible crash scenario.
        // Rebuild the watcher on every recovery, without ever treating its
        // temporary absence as a request to delete catalog entries.
        for (var cycle = 1; cycle <= 3; cycle++)
        {
            Directory.Move(sandbox.Images, disconnected);
            try
            {
                if (monitor.Refresh(watched, enabled: true)[root.Id])
                    throw new Exception($"Offline folder reported online in cycle {cycle}.");
                Require(db, 1);
            }
            finally
            {
                Directory.Move(disconnected, sandbox.Images);
            }

            if (!monitor.Refresh(watched, enabled: true)[root.Id])
                throw new Exception($"Reconnect not detected in cycle {cycle}.");
            if (events.Count != 0)
                throw new Exception("Offline/reconnect emitted an unnecessary scan request.");
            scanner.Scan(root); // Explicit user-requested inventory only.
            Require(db, 1);
        }
    }

    private static void FaultedWatcherIsRebuilt()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "preserved.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);

        var created = new List<FaultInjectingWatcher>();
        using var monitor = new BackgroundFolderMonitor(path =>
        {
            var watcher = new FaultInjectingWatcher(path);
            created.Add(watcher);
            return watcher;
        });
        var changes = new List<BackgroundFolderChange>();
        monitor.Changed += (_, change) => changes.Add(change);
        var roots = new[] { root };

        if (!monitor.Refresh(roots, enabled: true)[root.Id] || created.Count != 1)
            throw new Exception("First watcher was not created.");
        monitor.Refresh(roots, enabled: true);
        if (created.Count != 1)
            throw new Exception("Healthy watcher was needlessly recreated.");

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            created[^1].SignalError();
            created[^1].SignalError(); // lost connection is not a scan request
            if (changes.Count != 0)
                throw new Exception(
                    "Faulted watcher must NOT request a complete inventory.");
            if (!monitor.Refresh(roots, enabled: true)[root.Id] ||
                created.Count != cycle + 1)
                throw new Exception($"Faulted watcher was not replaced in cycle {cycle}.");
            monitor.Refresh(roots, enabled: true);
            if (created.Count != cycle + 1)
                throw new Exception("Healthy recovered watcher was unexpectedly replaced.");
            Require(db, 1);
        }
    }

    private static void GpsWriteFailuresSurviveRestart()
    {
        using var sandbox = new Sandbox();
        var (db, _, _) = sandbox.Prepare();
        const string key = "gps:edit:synthetic-file-failure";
        var store = new OriginalWriteFailureRepository(db);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var count = store.RecordFailure(OriginalWriteFailureRepository.Gps,
                key, 319L, new IOException("Simulated GPS original-file failure"));
            if (count != attempt)
                throw new Exception("GPS per-file attempts were not durable.");
            if (attempt < 3 && store.Unresolved().Count != 0)
                throw new Exception("GPS write error parked before three attempts.");
        }
        db.Initialize();
        var restored = new OriginalWriteFailureRepository(db);
        var issues = restored.Unresolved();
        if (issues.Count != 1 || issues[0].Attempts != 3 ||
            !issues[0].Error.Contains("Simulated GPS original-file failure"))
            throw new Exception("Restart lost GPS write errors.");
        if (restored.RecordFailure(OriginalWriteFailureRepository.Tags,
            "tags:synthetic", 319L, new IOException("Simulated tag original failure"),
            permanent: true) != 3 || restored.Unresolved().Count != 2)
            throw new Exception("Shared ledger merged different original-write kinds.");
        restored.Clear(OriginalWriteFailureRepository.Gps, 319L);
        if (restored.Unresolved().Count != 1 ||
            restored.Unresolved()[0].Kind != OriginalWriteFailureRepository.Tags)
            throw new Exception("Resolving GPS must not erase a Tag error.");
        restored.Clear(OriginalWriteFailureRepository.Tags, 319L);
        if (restored.Unresolved().Count != 0)
            throw new Exception("Resolved original-write error did not disappear.");

        const string original = "gps:edit:older";
        const string current = "gps:edit:newer";
        var journal = new DurablePackageJournal(db);
        const string oldRecipe = "{\"ImageIds\":[319],\"Latitude\":10,\"Longitude\":20,\"Mode\":1}";
        const string newRecipe = "{\"ImageIds\":[319],\"Latitude\":11,\"Longitude\":21,\"Mode\":1}";
        journal.Put(original,"gps-edit-v1",oldRecipe,
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        if (restored.HasNewerGpsIntent(original,319L))
            throw new Exception("GPS newer-intent check found an imaginary package.");
        journal.Put(current,"gps-edit-v1",newRecipe,
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        if (!restored.HasNewerGpsIntent(original,319L))
            throw new Exception("GPS must never retry an older coordinate request.");
        journal.Defer(original, 0,
            "Simulated GPS original read failed outside writer exception filter",
            TimeSpan.FromMinutes(1));
        var projected = restored.DeferredGpsSteps();
        if (projected.Count != 1 || projected[0].ImageId != 319 ||
            projected[0].PackageKey != original ||
            !projected[0].Error.Contains("outside writer exception filter"))
            throw new Exception(
                "A deferred GPS write has no visible file in Schreibfehler review.");

        // GPS v2 has a durable validation step at cursor 0. A failure
        // there must NOT be reported against an arbitrary photograph.
        // Once validation commits, cursor 1 is the FIRST original file.
        const string v2Preparation = "gps:edit:v2-preparation";
        const string v2Writer = "gps:edit:v2-write";
        const string twoImages =
            "{\"ImageIds\":[319,320],\"Latitude\":11,\"Longitude\":21,\"Mode\":1}";
        journal.Put(v2Preparation, "gps-edit-v2", twoImages,
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Defer(v2Preparation, 0, "GPS validation rejected format",
            TimeSpan.FromMinutes(1));
        if (restored.DeferredGpsSteps().Any(item =>
                item.PackageKey == v2Preparation))
            throw new Exception("GPS v2 preparation error attributed to a photo.");
        journal.Put(v2Writer, "gps-edit-v2", twoImages,
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Defer(v2Writer, 1, "GPS first file write interrupted",
            TimeSpan.FromMinutes(1));
        var projectedV2 = restored.DeferredGpsSteps();
        if (projectedV2.Count(item =>
                item.PackageKey == v2Writer && item.ImageId == 319) != 1 ||
            projectedV2.Any(item => item.PackageKey == v2Writer &&
                item.ImageId == 320))
            throw new Exception(
                "Deferred GPS v2 offset points to the wrong original photo.");

        restored.RecordFailure(OriginalWriteFailureRepository.Gps,
            current,319L,new IOException("Newer GPS write failed"),permanent:true);
        restored.ClearIfOwned(OriginalWriteFailureRepository.Gps,319L,original);
        if (restored.Unresolved().Count != 1 ||
            restored.Unresolved()[0].PackageKey != current)
            throw new Exception("Old GPS completion erased newer GPS write error.");

    }

    private static void TagWriteFailureSupersededAndDiscarded()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "original.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        long imageId;
        using (var conn = db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM images LIMIT 1";
            imageId = Convert.ToInt64(cmd.ExecuteScalar());
        }
        var tags = new ImageTagRepository(db);
        var errors = new OriginalWriteFailureRepository(db);
        tags.QueueTagEdit([imageId], "first", false);
        errors.RecordFailure(OriginalWriteFailureRepository.Tags,
            "tags:original", imageId, new IOException("Simulated blocked file"),
            permanent: true);
        if (!errors.IsParked(OriginalWriteFailureRepository.Tags,imageId))
            throw new Exception("Failed tag file should be parked.");
        tags.QueueTagEdit([imageId], "newer", false);
        if (errors.Unresolved().Count != 0 ||
            errors.IsParked(OriginalWriteFailureRepository.Tags,imageId))
            throw new Exception("Newer tag intent did not supersede old write error.");
        errors.RecordFailure(OriginalWriteFailureRepository.Tags,
            "tags:newer", imageId, new IOException("Still locked"), permanent:true);
        if (!tags.DiscardPendingImageEdits(imageId,CancellationToken.None))
            throw new Exception("Tag discard could not read original.");
        errors.Clear(OriginalWriteFailureRepository.Tags,imageId);
        if (tags.PendingEditsForImage(imageId).Count != 0 ||
            errors.Unresolved().Count != 0 ||
            !string.IsNullOrEmpty(tags.GetKeywords(imageId)))
            throw new Exception("Discard left an optimistic tag not present in original.");
    }

    private static void AutomaticPackageBatchDiscardRegression()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var folders=new FolderRepository(db);
        var order=new SchedulerTaskOrderStore(db);
        var firstDir=Path.Combine(sandbox.Images,"A_%");
        var secondDir=Path.Combine(sandbox.Images,"B");
        var nestedDir=Path.Combine(firstDir,"nested");
        var siblingDir=Path.Combine(sandbox.Images,"AXY");
        foreach(var dir in new[]{firstDir,secondDir,nestedDir,siblingDir})Directory.CreateDirectory(dir);
        var photo=Path.Combine(firstDir,"existing.jpg");
        WriteJpeg(photo);scanner.ScanFile(root,photo);
        var before=new ImageCatalogRepository(db).CountAll();
        BackgroundFolderChange Change(string directory)=>new(root.Id,Path.Combine(directory,"existing.jpg"),
            BackgroundFolderChangeKind.ScanFile,false);
        var first=folders.AcceptAutomaticChange("batch-a",Change(firstDir));
        var second=folders.AcceptAutomaticChange("batch-b",Change(secondDir));
        var nested=folders.AcceptAutomaticChange("batch-nested",Change(nestedDir));
        var sibling=folders.AcceptAutomaticChange("batch-sibling",Change(siblingDir));
        var firstKey=FolderRepository.FilePackageKey(root.Id,firstDir);
        var secondKey=FolderRepository.FilePackageKey(root.Id,secondDir);
        var nestedKey=FolderRepository.FilePackageKey(root.Id,nestedDir);
        if(!FolderRepository.IsFilePackageKey(firstKey)||FolderRepository.IsFilePackageKey("tags:manual"))
            throw new Exception("Batch selection did not distinguish file packages from manual intents.");
        order.SetPaused(firstKey,true);order.PromoteNow(secondKey);
        order.SetPaused(nestedKey,true);
        order.SetPaused("tags:manual",true);
        var selected=new[]{(root.Id,firstDir),(root.Id,secondDir)};
        using(var sql=db.OpenConnection())using(var command=sql.CreateCommand())
        {
            command.CommandText="""
                CREATE TRIGGER reject_batch_test BEFORE DELETE ON automatic_change_jobs
                WHEN old.task_key='batch-b' BEGIN SELECT RAISE(ABORT,'simulated batch rollback'); END;
                """;
            command.ExecuteNonQuery();
        }
        try
        {
            folders.DiscardFilePackages(selected);
            throw new Exception("A failing batch unexpectedly committed.");
        }
        catch(Microsoft.Data.Sqlite.SqliteException) {}
        if(folders.GetPendingAutomaticChange(first.Key)?.Revision!=first.Revision||
           folders.GetPendingAutomaticChange(second.Key)?.Revision!=second.Revision||
           !order.ReadPaused().Contains(firstKey)||!order.ReadAll().ContainsKey(secondKey))
            throw new Exception("Batch failure partially deleted selected intents.");
        using(var sql=db.OpenConnection())using(var command=sql.CreateCommand())
        {
            command.CommandText="DROP TRIGGER reject_batch_test";command.ExecuteNonQuery();
        }
        Task<int> deletion;
        using(db.EnterCatalogWrite())
        {
            deletion=Task.Run(()=>folders.DiscardFilePackages(selected));
            if(!SpinWait.SpinUntil(()=>db.HasWaitingManualCatalogWrite,TimeSpan.FromSeconds(5))||
                deletion.IsCompleted)
                throw new Exception("Automatic batch deletion bypassed the common catalog write gate.");
        }
        if(deletion.GetAwaiter().GetResult()!=2||
           folders.GetPendingAutomaticChange(first.Key) is not null||
           folders.GetPendingAutomaticChange(second.Key) is not null||
           folders.GetPendingAutomaticChange(nested.Key)?.Revision!=nested.Revision||
           folders.GetPendingAutomaticChange(sibling.Key)?.Revision!=sibling.Revision||
           order.ReadAll().ContainsKey(firstKey)||order.ReadAll().ContainsKey(secondKey)||
           !order.ReadPaused().Contains(nestedKey)||!order.ReadPaused().Contains("tags:manual")||
           !File.Exists(photo)||new ImageCatalogRepository(db).CountAll()!=before)
            throw new Exception("Batch discard touched another directory, original, catalog or manual placement.");
    }

    private static void AutomaticRetryReadinessRegression()
    {
        var clock=DateTimeOffset.UtcNow;
        var retry=new AutomaticRetryReadiness(TimeSpan.FromSeconds(10),()=>clock);
        const string missing="automatic:1:ScanDirectory:missing";
        const string other="automatic:1:ScanDirectory:other";
        retry.Defer(missing);
        for(int i=0;i<100;i++)
            if(!retry.IsDeferred(missing)||retry.IsDeferred(other))
                throw new Exception("Deferred work became runnable or blocked a different identity.");
        clock=clock.AddSeconds(9);
        if(!retry.IsDeferred(missing))throw new Exception("Retry deadline expired prematurely.");
        clock=clock.AddSeconds(1);
        if(retry.IsDeferred(missing))throw new Exception("Deferred work never became eligible again.");
        retry.Defer(missing);retry.Clear(missing);
        if(retry.IsDeferred(missing))throw new Exception("Explicit promotion could not retry a deferred identity.");
        retry.Defer(missing);retry.Reset();
        if(retry.IsDeferred(missing))throw new Exception("Reset retained stale session-only eligibility.");
    }

    private static void SourcePresenceWithinRootRegression()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var dir=Path.Combine(root.LocalPath,"Temporary Folder");
        Directory.CreateDirectory(dir);
        var photo=Path.Combine(dir,"photo.jpg");
        WriteJpeg(photo);
        if(SourceFilePresence.ProbeWithinRoot(photo,root.LocalPath)!=FilePresence.Present||
           SourceFilePresence.ProbeWithinRoot(dir,root.LocalPath)!=FilePresence.Present)
            throw new Exception("Existing file or directory was not recognized.");
        File.Delete(photo);Directory.Delete(dir);
        if(SourceFilePresence.ProbeWithinRoot(dir,root.LocalPath)!=FilePresence.ConfirmedMissing||
           SourceFilePresence.ProbeWithinRoot(photo,root.LocalPath)!=FilePresence.ConfirmedMissing||
           SourceFilePresence.ProbeWithinRoot(Path.Combine(dir,"nested","photo.jpg"),root.LocalPath)!=FilePresence.ConfirmedMissing)
            throw new Exception("Vanished child directory did not explain its absent descendants.");
        if(SourceFilePresence.ProbeWithinRoot(photo,dir)!=FilePresence.Unknown||
           SourceFilePresence.ProbeWithinRoot(dir,dir)!=FilePresence.Unknown||
           SourceFilePresence.ProbeWithinRoot(photo,Path.Combine(root.LocalPath,"unrelated"))!=FilePresence.Unknown||
           SourceFilePresence.Probe(photo)!=FilePresence.Unknown)
            throw new Exception("Absence was inferred outside an accessible monitored root.");
    }

    private static void PhysicalFolderDeleteRecreationRegression()
    {
        using var sandbox=new Sandbox();
        var child=Path.Combine(sandbox.Images,"1999-04");
        var sibling=Path.Combine(sandbox.Images,"1999-04-extra");
        Directory.CreateDirectory(child);
        Directory.CreateDirectory(sibling);
        WriteJpeg(Path.Combine(child,"original.jpg"));
        WriteJpeg(Path.Combine(sibling,"other.jpg"));
        var (db,root,scanner)=sandbox.Prepare();
        var folders=new FolderRepository(db);
        scanner.Scan(root);
        Require(db,2);
        folders.RegisterCreatedDirectory(root.Id,child);
        folders.RegisterCreatedDirectory(root.Id,sibling);
        var removal=new CatalogRemovalService(db);
        // Existing directories must never be treated as physically deleted.
        try
        {
            removal.DetachPhysicallyDeletedDirectory(root.Id,child);
            throw new Exception("A present directory was detached.");
        }
        catch(IOException){}
        Require(db,2);
        Directory.Delete(child,true);
        removal.DetachPhysicallyDeletedDirectory(root.Id,child);
        removal.DetachPhysicallyDeletedDirectory(root.Id,child);
        Require(db,1);
        if(folders.GetExcludedPaths(root.Id).Count!=0||
           folders.GetCreatedDirectories().Contains(child,StringComparer.OrdinalIgnoreCase)||
           !folders.GetCreatedDirectories().Contains(sibling,StringComparer.OrdinalIgnoreCase))
            throw new Exception("Physical deletion left an exclusion or changed the sibling.");
        Directory.CreateDirectory(child);
        WriteJpeg(Path.Combine(child,"new.jpg"));
        scanner.Scan(root);
        Require(db,2);
    }

    private static void LegacyPhysicalDeleteRepairRegression()
    {
        using var sandbox=new Sandbox();
        var old=Path.Combine(sandbox.Images,"old");
        var intentional=Path.Combine(sandbox.Images,"intentional");
        var later=Path.Combine(sandbox.Images,"later");
        var (db,root,_)=sandbox.Prepare();
        var folders=new FolderRepository(db);
        var selection=new FolderManagerSelectionService(db);
        var journal=new DurablePackageJournal(db);
        var removal=new CatalogRemovalService(db);
        void CompletedDeletion(string key,string path)
        {
            journal.Put(key,"folder-filesystem-delete-v1",
                System.Text.Json.JsonSerializer.Serialize(new{FolderId=root.Id,Path=path,RemoveRoot=false,CreationTicks=123L}),
                SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            journal.SetState(key,"completed",1);
        }
        // Exclusion decisions are rewritten as a set, so create the ordinary
        // exclusions BEFORE writing the old deletion proof.
        selection.ChangeExclusion(root.Id,intentional,true);
        selection.ChangeExclusion(root.Id,old,true);
        folders.RegisterCreatedDirectory(root.Id,old);
        CompletedDeletion("legacy-delete",old);
        if(removal.RepairLegacyDeletedDirectory(root.Id,intentional))
            throw new Exception("Exclusion without a completed deletion was removed.");
        if(!removal.RepairLegacyDeletedDirectory(root.Id,old)||
            folders.GetExcludedPaths(root.Id).Contains(old,StringComparer.OrdinalIgnoreCase)||
            !folders.GetExcludedPaths(root.Id).Contains(intentional,StringComparer.OrdinalIgnoreCase)||
            folders.GetCreatedDirectories().Contains(old,StringComparer.OrdinalIgnoreCase))
            throw new Exception("Legacy repair did not retire exactly the old subtree.");
        CompletedDeletion("legacy-later",later);
        selection.ChangeExclusion(root.Id,later,true);
        // Make the ordering deterministic independently of clock granularity.
        using(var sql=db.OpenConnection())
        using(var cmd=sql.CreateCommand())
        {
            cmd.CommandText="UPDATE excluded_folders SET created_utc='9999-12-31T23:59:59.0000000Z' WHERE monitored_folder_id=$id AND local_path=$path;";
            cmd.Parameters.AddWithValue("$id",root.Id);
            cmd.Parameters.AddWithValue("$path",later);
            cmd.ExecuteNonQuery();
        }
        if(removal.RepairLegacyDeletedDirectory(root.Id,later)||
            !folders.GetExcludedPaths(root.Id).Contains(later,StringComparer.OrdinalIgnoreCase))
            throw new Exception("A more recent explicit exclusion was lost.");
    }

    private static void FolderMoveVerificationProgress()
    {
        using var sandbox=new Sandbox();
        var source=Path.Combine(sandbox.Images,"move-check-source");
        var target=Path.Combine(sandbox.Images,"move-check-target");
        Directory.CreateDirectory(Path.Combine(source,"nested"));
        Directory.CreateDirectory(Path.Combine(target,"nested"));
        string[] names=["a.bin",Path.Combine("nested","b.bin"),"c.bin"];
        foreach(var name in names)
        {
            File.WriteAllText(Path.Combine(source,name),name);
            File.Copy(Path.Combine(source,name),Path.Combine(target,name));
        }
        File.WriteAllText(Path.Combine(source,"Thumbs.db"),"cache");
        var verified=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasCache=FolderTreeCopyService.VerifyTreesIgnoringThumbnailCache(source,target,CancellationToken.None,file=>
        {
            using var exclusive=new FileStream(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            if(!verified.Add(Path.GetRelativePath(source,file)))throw new Exception("Duplicate verification progress.");
        });
        if(!hasCache||!verified.SetEquals(names))throw new Exception("Move verification progress lost a file.");
        using var cancellation=new CancellationTokenSource();
        var removed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Removed(string file)
        {
            if(File.Exists(file)||!removed.Add(Path.GetRelativePath(source,file)))
                throw new Exception("Removal progress preceded the verified deletion.");
        }
        try
        {
            FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,cancellation.Token,file=>
            {
                Removed(file);cancellation.Cancel();
            });
            throw new Exception("Cleanup ignored cancellation.");
        }
        catch(OperationCanceledException){}
        if(removed.Count!=1)throw new Exception("Cleanup did not stop at a file boundary.");
        var pending=FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,CancellationToken.None,Removed);
        if(pending.Length!=0||Directory.Exists(source)||!removed.SetEquals(names)||
            names.Any(name=>File.ReadAllText(Path.Combine(target,name))!=name))
            throw new Exception("Resumed source cleanup lost or duplicated a file.");
    }

    private static void VerifiedSingleMoveRegression()
    {
        if(!OperatingSystem.IsWindows())return;
        using var sandbox=new Sandbox();
        var source=Path.Combine(sandbox.Images,"verified-move-source");
        var target=Path.Combine(sandbox.Images,"verified-move-target");
        Directory.CreateDirectory(source);Directory.CreateDirectory(target);
        var a=Path.Combine(source,"a.bin");
        var b=Path.Combine(target,"a.bin");
        byte[] bytes={3,1,4,1,5};
        File.WriteAllBytes(a,bytes);
        bool published=false;
        if(!FolderTreeCopyService.TryMoveVerifiedFile(a,b,b+".stage",false,"test",CancellationToken.None,
            ()=>{if(!File.Exists(a)||!File.Exists(b))throw new Exception("Publication did not precede deletion.");published=true;}))
            throw new Exception("Ordinary NTFS file did not use the single-pass verified move.");
        if(!published||File.Exists(a)||!File.ReadAllBytes(b).SequenceEqual(bytes))
            throw new Exception("Verified file move incomplete.");
        var c=Path.Combine(source,"c.bin");var d=Path.Combine(target,"c.bin");
        File.WriteAllBytes(c,bytes);
        try
        {
            FolderTreeCopyService.TryMoveVerifiedFile(c,d,d+".stage",false,"test",CancellationToken.None,
                ()=>throw new InvalidOperationException("Simulated interruption before source deletion."));
            throw new Exception("Expected interrupted publication.");
        }
        catch(InvalidOperationException){}
        if(!File.Exists(c)||!File.Exists(d))throw new Exception("Interruption lost a source or target.");
        try
        {
            FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,CancellationToken.None,filesAlreadyMoved:true);
            throw new Exception("Cleanup accepted an unfinished ordinary source.");
        }
        catch(IOException){}
        if(!File.Exists(c))throw new Exception("Cleanup deleted an unfinished source.");
        FolderTreeCopyService.RemoveVerifiedFileSource(c,d,CancellationToken.None);
        FolderTreeCopyService.RemoveVerifiedSourceIgnoringThumbnailCache(source,target,CancellationToken.None,filesAlreadyMoved:true);
        if(Directory.Exists(source)||!File.Exists(d))throw new Exception("Final directory cleanup failed.");
    }

    private static void ProgressiveFolderCopyRegression()
    {
        using var sandbox=new Sandbox();
        var source=Path.Combine(sandbox.Images,"progressive-source");
        var target=Path.Combine(sandbox.Images,"progressive-target");
        Directory.CreateDirectory(source);
        var a=Path.Combine(source,"a.bin");
        var b=Path.Combine(source,"b.bin");
        File.WriteAllBytes(a,new byte[]{1,2,3});
        File.WriteAllBytes(b,new byte[]{4,5,6});
        var key="folder:copy:"+Guid.NewGuid().ToString("N");
        FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,false,CancellationToken.None);
        if(!Directory.Exists(target)||File.Exists(Path.Combine(target,"a.bin"))||
            Directory.Exists(FolderTreeCopyService.QuarantinePath(target,key)))
            throw new Exception("Target was not directly published before copying.");
        var manifest=FolderTreeCopyService.PlanProgressiveCopy(source,key,CancellationToken.None);
        if(manifest.Length!=2||manifest.Any(x=>x.Directory))
            throw new Exception("Unexpected progressive copy manifest.");
        var destination=Path.Combine(target,"a.bin");
        var stage=destination+".pcasa-test.tmp";
        FolderTreeCopyService.PublishVerifiedFile(a,destination,stage,key,CancellationToken.None);
        if(!File.ReadAllBytes(destination).SequenceEqual(File.ReadAllBytes(a))||
            File.Exists(stage)||File.Exists(Path.Combine(target,"b.bin")))
            throw new Exception("First file was not independently published.");
        FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,true,CancellationToken.None);
        try
        {
            FolderTreeCopyService.PublishVerifiedFile(b,destination,stage,key,CancellationToken.None);
            throw new Exception("Existing destination was overwritten.");
        }
        catch(IOException){}
        if(!File.ReadAllBytes(destination).SequenceEqual(File.ReadAllBytes(a))||File.Exists(stage))
            throw new Exception("Collision changed a published file or left a private stage.");
        if(OperatingSystem.IsWindows())
        {
            File.WriteAllText(b+":pcasa-test","alternate stream");
            FolderTreeCopyService.PublishVerifiedFile(b,Path.Combine(target,"b.bin"),
                Path.Combine(target,"b.tmp"),key,CancellationToken.None);
            if(File.ReadAllText(Path.Combine(target,"b.bin")+":pcasa-test")!="alternate stream")
                throw new Exception("Native alternate stream was lost.");
        }
        FolderTreeCopyService.FinishProgressiveTarget(target,key);
        FolderTreeCopyService.FinishProgressiveTarget(target,key);
        if(Directory.EnumerateFiles(target).Any(x=>x.EndsWith(".receipt",StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Completed progressive folder retained its receipt.");
    }

    private static void RemovedCopyTargetRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            var source=Path.Combine(sandbox.Images,"copy-source");
            var target=Path.Combine(sandbox.Images,"copy-target");
            Directory.CreateDirectory(source);
            var original=Path.Combine(source,"original.bin");
            File.WriteAllBytes(original,new byte[]{1,2,3});
            var key="folder:copy:"+Guid.NewGuid().ToString("N");
            FolderTreeCopyService.PrepareProgressiveTarget(source,target,key,false,CancellationToken.None);
            if(FolderTreeCopyService.ProgressiveTargetRemoved(target,key))
                throw new Exception("Owned target must not be discarded.");
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            var journal=DurablePackageJournal.OpenExisting(db);
            journal.Put(key,"folder-copy-v2",System.Text.Json.JsonSerializer.Serialize(new
            {Source=source,Target=target,Started=true,Prepared=true,OwnerId=0}),SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            journal.Pause(key);
            Directory.Delete(target,true);
            if(!FolderTreeCopyService.ProgressiveTargetRemoved(target,key))
                throw new Exception("Reachable parent did not establish target absence.");
            bool missing=false;
            try{FolderTreeCopyService.VerifyProgressiveTarget(target,key,false);}
            catch(IOException ex){missing=ex.Message.Contains("removed",StringComparison.OrdinalIgnoreCase);}
            if(!missing)throw new Exception("Deleted target was misreported as a linked directory.");
            var stage=FolderTreeCopyService.QuarantinePath(target,key);
            Directory.CreateDirectory(stage);
            if(FolderTreeCopyService.ProgressiveTargetRemoved(target,key))
                throw new Exception("A surviving private stage was ignored.");
            Directory.Delete(stage);
            if(FolderTreeCopyService.ProgressiveTargetRemoved(Path.Combine(target,"child"),key))
                throw new Exception("Missing/unreachable parent was accepted as proof.");
            await scheduler.RetireRemovedFolderCopiesAsync(target);
            if(journal.Pending().Any(row=>row.Key==key)||!File.ReadAllBytes(original).SequenceEqual(new byte[]{1,2,3}))
                throw new Exception("Removed copy was not retired, or source was touched.");
            // Explicit deletion of an owned, partly copied target retains
            // the already written source/destination bytes and retires only
            // this durable identity.
            var cancelKey="folder:copy:"+Guid.NewGuid().ToString("N");
            FolderTreeCopyService.PrepareProgressiveTarget(source,target,cancelKey,false,CancellationToken.None);
            var published=Path.Combine(target,"original.bin");
            File.Copy(original,published);
            journal.Put(cancelKey,"folder-copy-v2",System.Text.Json.JsonSerializer.Serialize(new
            {Source=source,Target=target,Started=true,Prepared=true,OwnerId=0}),SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            journal.Pause(cancelKey);
            if(!await scheduler.DeleteDurableTaskAsync(cancelKey)||journal.Pending().Any(row=>row.Key==cancelKey)||
                !File.ReadAllBytes(published).SequenceEqual(new byte[]{1,2,3})||
                !File.ReadAllBytes(original).SequenceEqual(new byte[]{1,2,3}))
                throw new Exception("Cancellation failed to preserve copied files and retire the job.");

        }
        Check().GetAwaiter().GetResult();
    }

    private static void ImageFileDependencyRegression()
    {
        using var sandbox=new Sandbox();
        var (db,_,_)=sandbox.Prepare();
        var journal=new DurablePackageJournal(db);
        var original=Path.Combine(sandbox.Images,"photo.jpg");
        var copy=Path.Combine(sandbox.Images,"photo-Kopie.jpg");
        var other=Path.Combine(sandbox.Images,"unrelated.jpg");
        string Json(object value)=>System.Text.Json.JsonSerializer.Serialize(value);
        void Put(string key,string type,object value)
            =>journal.Put(key,type,Json(value),SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        Put("save","image-edit-v2",new {Path=original,CopyPath=copy});
        Put("delete","gallery-delete-v1",new[]{new {Id=1L,Path=original}});
        Put("rename","image-rename-v1",new {ImageId=2L,Path=copy,Destination=original});
        Put("other","image-rename-v1",new {ImageId=3L,Path=other,Destination=other+".jpg"});
        if(journal.EarlierImageFileOperation("delete",original)!="save"||
            journal.EarlierImageFileOperation("rename",copy,original)!="save"||
            journal.EarlierImageFileOperation("other",other,other+".jpg") is not null)
            throw new Exception("Path dependency did not respect chronological acceptance.");
        journal.SetState("save","completed",2);
        if(journal.EarlierImageFileOperation("rename",copy,original)!="delete")
            throw new Exception("Rename overtook deletion of its target.");
        journal.SetState("delete","completed",1);
        if(journal.EarlierImageFileOperation("rename",copy,original) is not null)
            throw new Exception("Completed predecessors still reserve the target.");
    }

    private static void FileLockRetryRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            int attempts=0;
            const string type="test-file-lock-v1",key="test:file-lock";
            scheduler.RegisterDurablePackageType(type,(id,_)=>
            {
                var package=new SchedulerTaskPackage(id);
                package.AddStep(token=>
                {
                    if(Interlocked.Increment(ref attempts)==1)
                        throw new IOException("sharing violation",unchecked((int)0x80070020));
                    return Task.CompletedTask;
                });
                return package;
            });
            scheduler.RecoverDurablePackages();
            try
            {
                await scheduler.EnqueueDurableRecipeAsync(key,type,"{}",SchedulerPriority.ManualAction)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("Sharing violation unexpectedly completed.");
            }
            catch(DurablePackageRetryException ex) when(SourceAvailabilityGate.IsTemporaryFileLock(ex)){}
            var journal=new DurablePackageJournal(db);
            var pending=journal.Pending().Single(x=>x.Key==key);
            if(pending.State!="deferred"||pending.CompletedSteps!=0)
                throw new Exception("Sharing violation did not preserve the pending cursor.");
            var deadline=DateTime.UtcNow.AddSeconds(20);
            while(DateTime.UtcNow<deadline&&!journal.RecentCompleted().Any(x=>x.Key==key))
                await Task.Delay(100);
            if(attempts!=2||!journal.RecentCompleted().Any(x=>x.Key==key))
                throw new Exception("Sharing violation was not automatically retried.");
            if(SourceAvailabilityGate.IsTemporaryFileLock(new IOException("denied",unchecked((int)0x80070005))))
                throw new Exception("Access denied was incorrectly classified as a temporary lock.");
        }
        Check().GetAwaiter().GetResult();
    }

    private static void FolderCopyProgressRegression()
    {
        using var sandbox=new Sandbox();
        var source=Path.Combine(sandbox.Images,"copy-source");
        var nested=Path.Combine(source,"nested");
        var target=Path.Combine(sandbox.Images,"copy-target");
        Directory.CreateDirectory(nested);
        var first=Path.Combine(source,"one.bin");
        var second=Path.Combine(nested,"two.bin");
        File.WriteAllBytes(first,new byte[]{1,2,3});
        File.WriteAllBytes(second,new byte[]{4,5,6,7});
        var key="folder:copy:"+Guid.NewGuid().ToString("N");
        int published=0;
        var progress=new List<(int Count,string Path)>();
        FolderTreeCopyService.Materialize(source,target,key,false,()=>published++,CancellationToken.None,
            (count,path)=>progress.Add((count,path)));
        if(published!=1||!progress.Select(item=>item.Count).SequenceEqual(new[]{1,2})||
            !progress.Select(item=>item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]{first,second})||
            !File.ReadAllBytes(Path.Combine(target,"one.bin")).SequenceEqual(File.ReadAllBytes(first))||
            !File.ReadAllBytes(Path.Combine(target,"nested","two.bin")).SequenceEqual(File.ReadAllBytes(second)))
            throw new Exception("Copy progress or verified target contents were incorrect.");
        progress.Clear();
        FolderTreeCopyService.Materialize(source,target,key,true,()=>published++,CancellationToken.None,
            (count,path)=>progress.Add((count,path)));
        if(published!=1||progress.Count!=0)
            throw new Exception("A published folder copy was repeated on replay.");
        var canceledTarget=Path.Combine(sandbox.Images,"copy-canceled");
        using var cancel=new CancellationTokenSource();
        try
        {
            FolderTreeCopyService.Materialize(source,canceledTarget,"folder:copy:"+Guid.NewGuid().ToString("N"),
                false,()=>published++,cancel.Token,(count,path)=>cancel.Cancel());
            throw new Exception("Canceled folder copy was published.");
        }
        catch(OperationCanceledException){}
        if(published!=1||Directory.Exists(canceledTarget)||
           Directory.EnumerateDirectories(sandbox.Images).Any(FolderTreeCopyService.IsStagingPath)||
           !File.Exists(first)||!File.Exists(second))
            throw new Exception("Canceled copy removed originals, leaked staging or published partial contents.");
    }

    private static void FavoriteDestinationAndStagingUpgrade()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var a=Path.Combine(sandbox.Images,"A","Trips");
        var b=Path.Combine(sandbox.Images,"B","Trips");
        var legacy=Path.Combine(sandbox.Images,"Legacy");
        foreach(var folder in new[]{a,b,legacy})Directory.CreateDirectory(folder);
        var photo=Path.Combine(a,"a.jpg");var other=Path.Combine(b,"b.jpg");
        var old=Path.Combine(legacy,"old.jpg");
        foreach(var file in new[]{photo,other,old})WriteJpeg(file);
        scanner.Scan(root);
        long Id(string path)=>new ImageCatalogRepository(db).GetImageId(path)??throw new Exception("Missing fixture image.");
        long FolderId(long imageId)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT photo_folder_id FROM images WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",imageId);return Convert.ToInt64(cmd.ExecuteScalar());
        }
        var photoId=Id(photo);var otherId=Id(other);var oldId=Id(old);
        var repo=new FavoriteRepository(db);
        repo.Set(new[]{photoId,otherId,oldId},true);
        var oldFolder=FolderId(oldId);
        repo.CreateFolder(oldFolder,"Virtual","-Best","Parallel");
        const string durableKey="220-upgrade-preserve";
        new DurablePackageJournal(db).Put(durableKey,"tag-edit-v2","{}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        foreach(var marker in new[]{"catalog-schema-ready-v33:","catalog-schema-ready-v34:"})
        {
            // Simulate the old scanner having catalogued a reserved JPEG candidate.
            var former=Path.Combine(legacy,Guid.NewGuid().ToString("N")+".jpg");
            WriteJpeg(former);scanner.ScanFile(root,former);
            long stageId=Id(former);
            var stage=Path.Combine(legacy,".pcasa-jpeg-"+Guid.NewGuid().ToString("N")+".jpg");
            File.Move(former,stage);
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="UPDATE images SET local_path=$path,canonical_path=$canonical,file_name=$name WHERE id=$id";
                cmd.Parameters.AddWithValue("$path",stage);
                cmd.Parameters.AddWithValue("$canonical",CatalogPathPolicy.ResolveCanonicalFullPath(root,stage));
                cmd.Parameters.AddWithValue("$name",Path.GetFileName(stage));cmd.Parameters.AddWithValue("$id",stageId);
                cmd.ExecuteNonQuery();cmd.Parameters.Clear();
                cmd.CommandText="ALTER TABLE favorite_folders DROP COLUMN custom_root";cmd.ExecuteNonQuery();
                cmd.CommandText="PRAGMA schema_version";var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($marker)";
                cmd.Parameters.AddWithValue("$marker",marker+cookie);cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(db.DatabasePath);db.Initialize();db.Initialize();
            repo=new FavoriteRepository(db);
            if(Id(photo)!=photoId||Id(other)!=otherId||Id(old)!=oldId||
               !repo.ReadIds().Contains(photoId)||repo.ReadFolders()[oldFolder].Placement!="Parallel"||
               new ImageCatalogRepository(db).GetImageId(stage) is not null||!File.Exists(stage)||
               !new DurablePackageJournal(db).Pending().Any(row=>row.Key==durableKey))
                throw new Exception("Favorite upgrade lost catalog identity/requests or retained a staging row.");
            if(CatalogMediaFormats.IsSupported(stage)||scanner.ScanFile(root,stage).ImageFilesSeen!=0)
                throw new Exception("Reserved candidate could be catalogued again.");
            // A live lease protects even an old-dated candidate. After
            // releasing it, a subsequent inventory may remove only the stage.
            var aged=DateTime.UtcNow.AddDays(-2);
            File.SetCreationTimeUtc(stage,aged);File.SetLastWriteTimeUtc(stage,aged);
            var lockPath=Path.ChangeExtension(stage,".lease");
            using(var active=new FileStream(lockPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                scanner.Scan(root);
                if(!File.Exists(stage))throw new Exception("Inventory deleted a live candidate.");
            }
            scanner.Scan(root);
            if(File.Exists(stage)||!File.Exists(old))throw new Exception("Orphan cleanup missed the candidate or removed an original.");
        }
        var custom=Path.Combine(Path.GetDirectoryName(sandbox.Images)!,"exports");
        Directory.CreateDirectory(custom);
        var physical=repo.CreateFolder(FolderId(photoId),"Physical","-Best","Custom",custom);
        var target=repo.SynchronizePhysical(physical.SourceId,CancellationToken.None);
        if(physical.CustomRoot!=custom||target!=Path.Combine(custom,"Trips-Best")||
           !File.ReadAllBytes(Path.Combine(target,"a.jpg")).SequenceEqual(File.ReadAllBytes(photo)))
            throw new Exception("Custom physical export did not use the free destination.");
        try
        {
            repo.CreateFolder(FolderId(otherId),"Virtual","-Best","Custom",custom);
            throw new Exception("Two same-name favorite sources claimed the same target.");
        }
        catch(Microsoft.Data.Sqlite.SqliteException ex) when(ex.SqliteErrorCode==19){}
        var virtualRoot=Path.Combine(custom,"virtual");
        var virtualFolder=repo.CreateFolder(FolderId(otherId),"Virtual","-Best","Custom",virtualRoot);
        db.Initialize();
        var persisted=new FavoriteRepository(db).ReadFolders()[virtualFolder.SourceId];
        if(persisted.Placement!="Custom"||persisted.CustomRoot!=virtualRoot||Directory.Exists(virtualRoot))
            throw new Exception("Virtual custom destination was not persisted or created physical folders.");
        var staged=new FavoriteRepository(db).MaterializeVirtual(virtualFolder.SourceId,Path.Combine(custom,"drag"),CancellationToken.None);
        if(!File.Exists(Path.Combine(staged,"b.jpg"))||!File.Exists(other))
            throw new Exception("Virtual custom drag lost its independent copy or original.");
        var mpf=Path.Combine(legacy,".pcasa-mpf-"+Guid.NewGuid().ToString("N")+".jpg");
        WriteJpeg(mpf);scanner.ScanFile(root,mpf);
        if(CatalogMediaFormats.IsSupported(mpf)||new ImageCatalogRepository(db).GetImageId(mpf) is not null||
           !CatalogMediaFormats.IsSupported(Path.Combine(legacy,".pcasa-mpf-personal.jpg")))
            throw new Exception("MPF staging exclusion is missing or overbroad.");
    }

    private static void AutomaticAdmissionRegression()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var known=Path.Combine(sandbox.Images,"known.jpg");
        var unknown=Path.Combine(sandbox.Images,"unknown.jpg");
        WriteJpeg(known);scanner.ScanFile(root,known);
        var removal=new BackgroundFolderChange(root.Id,known,BackgroundFolderChangeKind.RemovePath,false)
            {Origins=AutomaticChangeOrigin.WatcherRemoved};
        var editStage=Path.Combine(sandbox.Images,".pcasa-edit-"+Guid.NewGuid().ToString("N")+".JPG");
        WriteJpeg(editStage);
        if(CatalogMediaFormats.IsSupported(editStage)||
           AutomaticChangeAdmission.ObsoleteReason(db,removal with {Path=editStage,ForceExifRefresh=true})!="InternalStaging"||
           scanner.ScanFile(root,editStage).ImageFilesSeen!=0||
           !CatalogMediaFormats.IsSupported(Path.Combine(sandbox.Images,".pcasa-edit-real-photo.jpg")))
            throw new Exception("Edit-stage exclusion missed a reserved name or hid an ordinary photo.");
        File.Delete(editStage);
        if(AutomaticChangeAdmission.ObsoleteReason(db,removal with {Path=unknown})!="NoCatalogRemoval"||
           AutomaticChangeAdmission.ObsoleteReason(db,removal with {ForceExifRefresh=true}) is not null||
           AutomaticChangeAdmission.ObsoleteReason(db,removal with {Origins=AutomaticChangeOrigin.InventoryRemoved}) is not null)
            throw new Exception("Admission discarded necessary/explicit work or accepted a non-catalog removal.");
        var fixedLocal=new DriveInfo(Path.GetPathRoot(known)!).DriveType==DriveType.Fixed;
        if(fixedLocal&&AutomaticChangeAdmission.ObsoleteReason(db,removal)!="PathPresent")
            throw new Exception("Already restored local path still created a removal task.");
        File.Delete(known);
        if(AutomaticChangeAdmission.ObsoleteReason(db,removal) is not null)
            throw new Exception("A real catalog removal was suppressed.");
        var creation=new BackgroundFolderChange(root.Id,unknown,BackgroundFolderChangeKind.ScanFile,false)
            {Origins=AutomaticChangeOrigin.WatcherCreated};
        if(fixedLocal&&AutomaticChangeAdmission.ObsoleteReason(db,creation)!="TransientCreationGone")
            throw new Exception("A vanished uncatalogued test file still created a task.");
        if(AutomaticChangeAdmission.ObsoleteReason(db,creation with {Path=known}) is not null||
           AutomaticChangeAdmission.ObsoleteReason(db,creation with {ForceExifRefresh=true}) is not null||
           AutomaticChangeAdmission.ObsoleteReason(db,creation with {Origins=AutomaticChangeOrigin.HashVerification}) is not null)
            throw new Exception("Admission suppressed a needed repair or catalog reconciliation.");
        WriteJpeg(unknown);
        if(AutomaticChangeAdmission.ObsoleteReason(db,creation) is not null)
            throw new Exception("A real new file was ignored.");
        var vanished=Path.Combine(sandbox.Images,"vanished-directory");
        var directoryNotice=new BackgroundFolderChange(root.Id,vanished,BackgroundFolderChangeKind.ScanDirectory,true)
            {Origins=AutomaticChangeOrigin.WatcherCreated};
        if(fixedLocal&&AutomaticChangeAdmission.ObsoleteReason(db,directoryNotice)!="TransientDirectoryGone")
            throw new Exception("Vanished uncatalogued directory creation was admitted.");
        if(AutomaticChangeAdmission.ObsoleteReason(db,directoryNotice with {Origins=AutomaticChangeOrigin.Unknown}) is not null)
            throw new Exception("Unclassified directory intent was silently discarded.");
        Directory.CreateDirectory(vanished);
        if(AutomaticChangeAdmission.ObsoleteReason(db,directoryNotice) is not null)
            throw new Exception("A real new directory was suppressed.");
    }

    private static void WatcherFileEventsStayTargeted()
    {
        using var sandbox = new Sandbox();
        var (db, root, scanner) = sandbox.Prepare();
        var known=Path.Combine(sandbox.Images,"known.jpg");
        var unknown=Path.Combine(sandbox.Images,"unknown.jpg");
        var stage=Path.Combine(sandbox.Images,".pcasa-metadata-"+Guid.NewGuid().ToString("N")+".jpg");
        WriteJpeg(known);
        scanner.ScanFile(root,known);
        if(!BackgroundFolderMonitor.IsRelevantRemoval(db,root.Id,known)||
           BackgroundFolderMonitor.IsRelevantRemoval(db,root.Id,unknown)||
           BackgroundFolderMonitor.IsRelevantRemoval(db,root.Id,stage)||
           SourceFilePresence.Probe(known)!=FilePresence.Present)
            throw new Exception("Removal relevance or presence policy differs from the catalog.");
        File.Delete(known);
        if(!BackgroundFolderMonitor.IsRelevantRemoval(db,root.Id,known)||
           SourceFilePresence.Probe(known)!=FilePresence.ConfirmedMissing||
           SourceFilePresence.Probe(Path.Combine(sandbox.Images,"missing-parent","photo.jpg"))!=FilePresence.Unknown)
            throw new Exception("Unknown source state or a real catalog removal was misclassified.");
        FaultInjectingWatcher? fake = null;
        using var monitor = new BackgroundFolderMonitor(path =>
        {
            fake = new FaultInjectingWatcher(path);
            return fake;
        });
        var notifications = new List<BackgroundFolderChange>();
        monitor.Changed += (_, notification) => notifications.Add(notification);
        if (!monitor.Refresh(new[] { root }, enabled: true)[root.Id] || fake is null)
            throw new Exception("Test watcher could not be started.");

        // ExifTool's atomic replacement produces file-level delete/rename
        // notifications. None may trigger a full 5,000-image parent inventory.
        fake.SignalDeleted("changed.jpg");
        if (notifications.Count != 1 ||
            notifications[0].Kind != BackgroundFolderChangeKind.RemovePath)
            throw new Exception("File deletion unexpectedly queued a directory scan.");
        notifications.Clear();
        fake.SignalRenamed("before.jpg", "after.jpg");
        if (notifications.Count != 2 ||
            notifications[0].Kind != BackgroundFolderChangeKind.RemovePath ||
            notifications[1].Kind != BackgroundFolderChangeKind.ScanFile ||
            notifications[1].Path != Path.Combine(sandbox.Images, "after.jpg"))
            throw new Exception("File rename queued a full parent scan instead of the target file.");
    }

    private sealed class FaultInjectingWatcher(string path) : FileSystemWatcher(path)
    {
        public void SignalError() =>
            OnError(new ErrorEventArgs(new IOException("Simulated watcher failure")));
        public void SignalDeleted(string name) =>
            OnDeleted(new FileSystemEventArgs(WatcherChangeTypes.Deleted, Path, name));
        public void SignalRenamed(string oldName, string newName) =>
            OnRenamed(new RenamedEventArgs(WatcherChangeTypes.Renamed, Path, newName, oldName));
    }

    private static void CanceledReconciliationPreservesCatalog()
    {
        using var sandbox = new Sandbox();
        var deleted = Path.Combine(sandbox.Images, "to-prune.jpg");
        WriteJpeg(deleted);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 1);
        File.Delete(deleted);

        using var cancellation = new CancellationTokenSource();
        var callbackRan = false;
        var progress = new SynchronousProgress<string>(status =>
        {
            if (!status.StartsWith("Bildkatalog bereinigen",
                    StringComparison.Ordinal)) return;
            callbackRan = true;
            cancellation.Cancel();
        });

        var cleanup = new CatalogRemovalService(db);
        try
        {
            cleanup.RemoveMissing(root.Id, sandbox.Images,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                progress: progress, cancellationToken: cancellation.Token);
            throw new Exception("Canceled catalog cleanup committed a deletion.");
        }
        catch (OperationCanceledException) { }

        if (!callbackRan)
            throw new Exception("Reconciliation progress callback did not run.");
        Require(db, 1);
        scanner.Scan(root);
        Require(db, 0);
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private static void PartialScanPreservesSibling()
    {
        using var sandbox = new Sandbox();
        var a = Path.Combine(sandbox.Images, "A");
        var b = Path.Combine(sandbox.Images, "B");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        var fileA = Path.Combine(a, "a.jpg");
        var fileB = Path.Combine(b, "b.jpg");
        WriteJpeg(fileA);
        WriteJpeg(fileB);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        File.Delete(fileA);
        File.Delete(fileB);
        scanner.ScanDirectory(root, a, recursive: true);
        Require(db, 1);
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT local_path FROM images";
        if (!string.Equals(cmd.ExecuteScalar() as string, fileB, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Partial scan removed an image outside its requested subtree.");
    }

    private static void NonrecursiveScanPreservesDescendants()
    {
        using var sandbox = new Sandbox();
        var parent = Path.Combine(sandbox.Images, "Parent");
        var child = Path.Combine(parent, "Nested");
        Directory.CreateDirectory(child);
        var topImage = Path.Combine(parent, "removed.jpg");
        var nestedImage = Path.Combine(child, "must-remain.jpg");
        WriteJpeg(topImage);
        WriteJpeg(nestedImage);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);

        File.Delete(topImage);
        scanner.ScanDirectory(root, parent, recursive: false);
        Require(db, 1);
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT local_path FROM images LIMIT 1";
        if (!string.Equals(command.ExecuteScalar() as string, nestedImage,
            StringComparison.OrdinalIgnoreCase))
            throw new Exception("Shallow reconciliation removed an image in an unscanned nested folder.");

        scanner.ScanDirectory(root, parent, recursive: true);
        Require(db, 1);
    }

    private static void RenamedDirectoryReconciles()
    {
        using var sandbox = new Sandbox();
        var previous = Path.Combine(sandbox.Images, "Old");
        Directory.CreateDirectory(previous);
        WriteJpeg(Path.Combine(previous, "one.jpg"));
        WriteJpeg(Path.Combine(previous, "two.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        var renamed = Path.Combine(sandbox.Images, "New");
        Directory.Move(previous, renamed);
        scanner.Scan(root);
        Require(db, 2);
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM images WHERE local_path LIKE $prefix";
        command.Parameters.AddWithValue("$prefix", renamed + "%");
        if (Convert.ToInt32(command.ExecuteScalar()) != 2)
            throw new Exception("Directory rename did not update both image locations.");
    }

    private static void NestedFolderRulesPreserveIncludedImages()
    {
        using var sandbox = new Sandbox();
        var parent = Path.Combine(sandbox.Images, "Parent");
        var included = Path.Combine(parent, "Included");
        var excludedAgain = Path.Combine(included, "Private");
        var hidden = Path.Combine(parent, "Hidden");
        Directory.CreateDirectory(excludedAgain);
        Directory.CreateDirectory(hidden);
        WriteJpeg(Path.Combine(sandbox.Images, "outside.jpg"));
        WriteJpeg(Path.Combine(parent, "parent.jpg"));
        WriteJpeg(Path.Combine(included, "keep.jpg"));
        WriteJpeg(Path.Combine(excludedAgain, "private.jpg"));
        WriteJpeg(Path.Combine(hidden, "hidden.jpg"));

        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 5);

        var choice = new FolderManagerSelection(new[]
        {
            new FolderManagerRootChoice(root.LocalPath,
                new[] { parent, excludedAgain }, false, new[] { included })
        }, BackgroundScanEnabled: false);
        var service = new FolderManagerSelectionService(db);
        if (!service.Apply(choice))
            throw new Exception("Nested inclusion selection did not commit.");
        Require(db, 2); // outside and explicitly included only

        var repo = new FolderRepository(db);
        if (repo.GetIncludedPaths(root.Id).Count != 1 ||
            !FolderExclusionRules.IsExcluded(parent, repo.GetExcludedPaths(root.Id),
                repo.GetIncludedPaths(root.Id)) ||
            FolderExclusionRules.IsExcluded(included, repo.GetExcludedPaths(root.Id),
                repo.GetIncludedPaths(root.Id)) ||
            !FolderExclusionRules.IsExcluded(excludedAgain,
                repo.GetExcludedPaths(root.Id), repo.GetIncludedPaths(root.Id)))
            throw new Exception("Nearest directory inclusion/exclusion rule lost.");
        if (!FolderExclusionRules.MayContainIncludedDescendant(parent,
                repo.GetIncludedPaths(root.Id)))
            throw new Exception("Scanner skipped an included descendant of excluded parent.");

        scanner.Scan(root);
        Require(db, 2);
        WriteJpeg(Path.Combine(included, "later.jpg"));
        WriteJpeg(Path.Combine(hidden, "later-hidden.jpg"));
        scanner.Scan(root);
        Require(db, 3);

        if (!service.Apply(new FolderManagerSelection(new[]
            {
                new FolderManagerRootChoice(root.LocalPath,
                    Array.Empty<string>(), false, Array.Empty<string>())
            }, BackgroundScanEnabled: false)))
            throw new Exception("Removing nested exclusions had no effect.");
        scanner.Scan(root);
        Require(db, 7);
    }

    private static void ExcludedSubtreeNeverReappears()
    {
        using var sandbox = new Sandbox();
        var excluded = Path.Combine(sandbox.Images, "Excluded");
        Directory.CreateDirectory(excluded);
        WriteJpeg(Path.Combine(excluded, "one.jpg"));
        WriteJpeg(Path.Combine(sandbox.Images, "visible.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 2);
        var service = new FolderExclusionService(new FolderRepository(db), db,
            ExclusionTestScheduler.Value);
        service.ChangeAsync(root.Id, excluded, true).GetAwaiter().GetResult();
        Require(db, 1);
        scanner.Scan(root);
        Require(db, 1);
        WriteJpeg(Path.Combine(excluded, "new.jpg"));
        scanner.Scan(root);
        Require(db, 1);
        service.ChangeAsync(root.Id, excluded, false).GetAwaiter().GetResult();
        scanner.Scan(root);
        Require(db, 3);
    }

    private static void ModifiedSourceRefreshesCache()
    {
        using var sandbox = new Sandbox();
        var file = Path.Combine(sandbox.Images, "modified.jpg");
        WriteJpeg(file);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var cache = new BrowseCacheRepository(db);
        var tier = new BrowseThumbnailProfileRepository(db).Get().Tiers[0];
        if (cache.GetIndex(tier).Count != 1)
            throw new Exception("Initial gallery cache is missing.");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(3));
        scanner.Scan(root);
        Require(db, 1);
        if (cache.GetIndex(tier).Count != 1 || cache.CountMissing(new BrowseThumbnailProfileRepository(db).Get()) != 0)
            throw new Exception("Modified source has an outdated or missing thumbnail.");
    }

    private static void RepeatedReconciliationIsIdempotent()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "one.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        for (var i = 0; i < 3; i++)
        {
            scanner.Scan(root);
            Require(db, 1);
        }
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM photo_folders";
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
            throw new Exception("Repeated scan duplicated photo folder records.");
    }

    private static void StaleTagRevisionDoesNotLeavePendingMarker()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "stale-tags.jpg");
        WriteJpeg(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        using var connection = db.OpenConnection();
        using var lookup = connection.CreateCommand();
        lookup.CommandText = "SELECT id FROM images LIMIT 1;";
        var imageId = Convert.ToInt64(lookup.ExecuteScalar());
        var tags = new ImageTagRepository(db);
        if (tags.QueueTagEdit(new[] { imageId }, "Revision Alpha", false) != 1)
            throw new Exception("Cannot stage original tag change.");
        var stale = tags.PendingEditsForImage(imageId);
        if (stale.Count != 1)
            throw new Exception("Initial image intent missing.");
        // Latest user intent wins; three versions of one tag must remain
        // just one SQLite row and the distinct second tag its own row.
        if (tags.QueueTagEdit(new[] { imageId }, "Revision Alpha", true) != 1 ||
            tags.QueueTagEdit(new[] { imageId }, "Revision Alpha", false) != 1 ||
            tags.QueueTagEdit(new[] { imageId }, "Revision Beta", false) != 1)
            throw new Exception("Cannot stage overlapping tag changes.");
        if (tags.PendingEditsForImage(imageId).Count != 2)
            throw new Exception("Overlapping edits fragmented the image backlog.");
        using (var writer = new ExifToolKeywordWriter.Session())
            tags.ApplyPendingImageEdits(imageId, stale, writer,
                CancellationToken.None);
        if (tags.PendingEditsForImage(imageId).Count != 0 ||
            tags.PendingTagPaths().Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new Exception(
                "Stale original package left the folder red after current edits were confirmed.");
        using var verifier = new ExifToolKeywordWriter.Session();
        var snapshot = verifier.ReadSnapshot(path);
        foreach (var field in new[] { snapshot.Xmp, snapshot.Iptc })
            if (!field.Contains("Revision Alpha", StringComparer.OrdinalIgnoreCase) ||
                !field.Contains("Revision Beta", StringComparer.OrdinalIgnoreCase))
                throw new Exception("Current Tag revisions were not persisted together.");
    }

    private static void AdaptiveMetadataWriteTimeoutIsolatedAndBounded()
    {
        const long MiB = 1024L * 1024;
        var policy = new AdaptiveMetadataWriteTimeout();
        const string nas = "SMB:G:\\";
        const string secondNas = "SMB:S:\\";
        const string local = "LOCAL:C:\\";
        var initial = policy.GetTimeout(nas, 7 * MiB);
        if (initial != TimeSpan.FromSeconds(330) ||
            policy.GetTimeout(secondNas, 7 * MiB) != initial ||
            policy.GetTimeout(local, 7 * MiB) != initial)
            throw new Exception("Fresh source must have the safe size-only budget.");

        // 7 MiB at 100 seconds => native SMB ~14.3 s/MiB.
        policy.RecordSuccess(nas, 7 * MiB, TimeSpan.FromSeconds(100));
        var slow = policy.GetTimeout(nas, 7 * MiB);
        if (slow <= initial || slow > TimeSpan.FromMinutes(30))
            throw new Exception("A slow successful SMB transfer must increase its own budget.");
        if (policy.GetTimeout(secondNas, 7 * MiB) != initial ||
            policy.GetTimeout(local, 7 * MiB) != initial)
            throw new Exception("SMB and local source estimates contaminated each other.");

        // Eight new fast completions displace the old slow observation.
        for (var i = 0; i < 8; i++)
            policy.RecordSuccess(nas, 7 * MiB, TimeSpan.FromSeconds(3));
        var fast = policy.GetTimeout(nas, 7 * MiB);
        if (fast >= initial || fast >= slow ||
            policy.GetTimeout(secondNas, 7 * MiB) != initial)
            throw new Exception("Recovered fast VPN throughput did not shorten its own budget.");

        policy.RecordSuccess(nas, 7 * MiB, TimeSpan.FromSeconds(175));
        if (policy.GetTimeout(nas, 7 * MiB) <= slow)
            throw new Exception("New slow link observation must promptly increase the timeout.");
        if (policy.GetTimeout(nas, long.MaxValue) != TimeSpan.FromMinutes(30) ||
            policy.GetTimeout(nas, 0) < TimeSpan.FromMinutes(1))
            throw new Exception("Adaptive timeout is unbounded or too short for a small source.");
        try
        {
            policy.RecordSuccess(nas, -1, TimeSpan.FromSeconds(1));
            throw new Exception("Negative file size accepted for speed training.");
        }
        catch (ArgumentOutOfRangeException) { }

        // A direct, local source must not be mistaken for a remote share;
        // neither method makes a network throughput request.
        var temp = Path.Combine(Path.GetTempPath(), "pcasa-timeout-source.jpg");
        var localKey = AdaptiveMetadataWriteTimeout.SourceKey(temp);
        if (!localKey.StartsWith("LOCAL:", StringComparison.Ordinal))
            throw new Exception("Local source was classified as an SMB share.");
        var uncKey = AdaptiveMetadataWriteTimeout.SourceKey(
            @"\\test-server\photos\photo.jpg");
        if (!uncKey.StartsWith("SMB:", StringComparison.Ordinal))
            throw new Exception("UNC source was not classified as SMB.");
    }

    private static void OriginalWriteFailurePolicyRegression()
    {
        using var sandbox=new Sandbox();
        var (db,_,_)=sandbox.Prepare();
        var path=Path.Combine(sandbox.Images,"invalid-container.jpg");
        var bytes=new byte[]{1,2,3,4,5,6,7,8};
        File.WriteAllBytes(path,bytes);
        var token=CancellationToken.None;
        int probes=0,nativeCalls=0;
        var gate=new SourceAvailabilityGate(_=>{probes++;return true;});
        using var session=new ExifToolKeywordWriter.Session();
        Exception? integrity=null;
        try
        {
            MetadataFileWriter.Write(path,Array.Empty<string>(),session,
                (_,_,_)=>nativeCalls++,token,true,true);
            throw new Exception("Invalid container reached publication.");
        }
        catch(MetadataIntegrityException ex)
        {
            integrity=ex;
            if(!ex.Message.StartsWith("Original container validation:",StringComparison.Ordinal)||
               ex.InnerException is not InvalidDataException)
                throw new Exception("Integrity failure lost the actual validation phase or cause.");
        }
        if(nativeCalls!=0||!File.ReadAllBytes(path).SequenceEqual(bytes)||
            Directory.EnumerateFiles(sandbox.Images).Count()!=1)
            throw new Exception("Rejected container touched original or leaked stage files.");
        if(OriginalWriteFailurePolicy.Classify(integrity!,path,gate,token).Disposition!=OriginalWriteDisposition.Park||
            OriginalWriteFailurePolicy.Classify(new ExifToolStructuralException("bad IFD"),path,gate,token).Disposition!=OriginalWriteDisposition.Park||
            OriginalWriteFailurePolicy.Classify(new NotSupportedException(),path,gate,token).Disposition!=OriginalWriteDisposition.Park||probes!=0)
            throw new Exception("Deterministic failures were retried or triggered source probes.");
        if(OriginalWriteFailurePolicy.Classify(new IOException("sharing violation"),path,gate,token).Disposition!=OriginalWriteDisposition.Retry||
            OriginalWriteFailurePolicy.Classify(new OperationCanceledException(),path,gate,token).Disposition!=OriginalWriteDisposition.Retry||
            OriginalWriteFailurePolicy.Classify(new IOException("SMB disconnected",unchecked((int)0x80070040)),path,gate,token).Disposition!=OriginalWriteDisposition.DeferSource)
            throw new Exception("Transient error or native timeout was misclassified.");
        var absent=Path.Combine(sandbox.Images,"absent.jpg");
        var missing=OriginalWriteFailurePolicy.Classify(new FileNotFoundException(),absent,gate,token);
        if(missing.Disposition!=OriginalWriteDisposition.Park||missing.Error is not MissingOriginalWriteException||
            OriginalWriteFailurePolicy.Classify(new FileNotFoundException(),path,gate,token).Disposition!=OriginalWriteDisposition.Retry||
            OriginalWriteFailurePolicy.Classify(new IOException(),path,new SourceAvailabilityGate(_=>false),token).Disposition!=OriginalWriteDisposition.DeferSource)
            throw new Exception("Missing original, missing helper and offline source were not distinguished.");
        var ledger=new OriginalWriteFailureRepository(db);
        if(ledger.RecordFailure(OriginalWriteFailureRepository.Tags,"tags:integrity-test",99999,integrity!)!=OriginalWriteFailureRepository.MaximumAttempts||
            !ledger.IsParked(OriginalWriteFailureRepository.Tags,99999)||
            ledger.Unresolved().Single(e=>e.ImageId==99999).AttemptDisplay!="—")
            throw new Exception("Integrity failure was not parked and displayed as permanent on first attempt.");
        var ordinary=Path.Combine(sandbox.Images,"ordinary.jpg");
        WriteJpeg(ordinary);
        if(MetadataFileWriter.RequiresStaging(ordinary,false,token)||
           !MetadataFileWriter.RequiresStaging(ordinary,true,token)||
           !MetadataFileWriter.RequiresStaging(path,false,token)||
           !MetadataFileWriter.RequiresStaging(@"\\server\photos\test.jpg",false,token)||
           MetadataFileWriter.RequiresStaging(@"\\server\photos\test.tiff",true,token))
            throw new Exception("Transport consolidation changed existing format/source routing.");
    }

    private static void SharedExifPublicationRegression()
    {
        using var sandbox=new Sandbox();
        var (db,root,scanner)=sandbox.Prepare();
        var path=Path.Combine(sandbox.Images,"shared-exif.jpg");
        WriteJpeg(path);
        scanner.ScanFile(root,path);
        using var conn=db.OpenConnection();using var tx=conn.BeginTransaction();
        long id,ticks,size;string canonical;
        using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;
            select.CommandText="SELECT id,canonical_path,modified_utc_ticks,file_size FROM images WHERE local_path=$path";
            select.Parameters.AddWithValue("$path",path);
            using var row=select.ExecuteReader();
            if(!row.Read())throw new Exception("EXIF test image not imported.");
            id=row.GetInt64(0);canonical=row.GetString(1);ticks=row.GetInt64(2);size=row.GetInt64(3);
        }
        var original=ReadMake();
        var proof=new ImageExifData("{}","PCasa-Test","Test","2020:01:02 03:04:05",53.5,10.25,null);
        MetadataCatalogRevision.PublishImportedExif(conn,tx,canonical,ticks,size+1,proof);
        if(!Equals(ReadMake(),original))throw new Exception("Stale import replaced current EXIF.");
        MetadataCatalogRevision.PublishImportedExif(conn,tx,canonical,ticks,size,proof);
        if(!Equals(ReadMake(),"PCasa-Test"))throw new Exception("Matching imported revision did not publish EXIF.");
        MetadataCatalogRevision.PublishExif(conn,tx,id,new FileInfo(path),proof with {CameraMake="PCasa-Edit"},"2021:01:02 03:04:05");
        if(!Equals(ReadMake(),"PCasa-Edit"))throw new Exception("Edited revision did not use shared EXIF publication.");
        tx.Rollback();
        object? ReadMake()
        {
            using var cmd=conn.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="SELECT camera_make FROM image_exif WHERE image_id=$id";
            cmd.Parameters.AddWithValue("$id",id);
            return cmd.ExecuteScalar();
        }
    }

    private static void ExistingOrientationPatchRegression()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"orientation.jpg");
        WriteJpeg(path);
        var jpeg=File.ReadAllBytes(path);
        foreach(bool little in new[]{false,true})
        {
            // An unsorted IFD0 with the same invalid preview-reference shape
            // as the reported phone image. No personal photo in the tests.
            var tiff=new byte[8+2+3*12+4];
            tiff[0]=tiff[1]=(byte)(little?'I':'M');
            void U16(int offset,ushort n)
            {
                if(little)System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(offset),n);
                else System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(offset),n);
            }
            void U32(int offset,uint n)
            {
                if(little)System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(offset),n);
                else System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(offset),n);
            }
            U16(2,42);U32(4,8);U16(8,3);
            U16(10,0x0201);U16(12,4);U32(14,1);U32(18,1066);
            U16(22,0x0202);U16(24,4);U32(26,1);U32(30,59501);
            U16(34,0x0112);U16(36,3);U32(38,1);U16(42,1);
            var app=new byte[]{255,225,0,(byte)(tiff.Length+8),69,120,105,102,0,0}
                .Concat(tiff).ToArray();
            var original=jpeg.Take(2).Concat(app).Concat(jpeg.Skip(2)).ToArray();
            File.WriteAllBytes(path,original);
            if(!MetadataFileWriter.TryPatchExistingOrientation(path,1,6,CancellationToken.None))
                throw new Exception("Valid inline orientation was rejected.");
            var expected=(byte[])original.Clone();
            expected[2+10+42+(little?0:1)]=6;
            if(!File.ReadAllBytes(path).SequenceEqual(expected))
                throw new Exception("Orientation patch modified unrelated EXIF or image bytes.");
            if(MetadataFileWriter.TryPatchExistingOrientation(path,1,8,CancellationToken.None)||
                !File.ReadAllBytes(path).SequenceEqual(expected))
                throw new Exception("Stale expected orientation permitted a mutation.");
            // A second EXIF APP1 makes the owner ambiguous; refuse unchanged.
            var ambiguous=jpeg.Take(2).Concat(app).Concat(app).Concat(jpeg.Skip(2)).ToArray();
            File.WriteAllBytes(path,ambiguous);
            if(MetadataFileWriter.TryPatchExistingOrientation(path,1,6,CancellationToken.None)||
                !File.ReadAllBytes(path).SequenceEqual(ambiguous))
                throw new Exception("Ambiguous EXIF ownership was mutated.");
            // Exercise the common staged transport including native readback
            // and existing integrity checks; the native writer must not run.
            File.WriteAllBytes(path,original);
            using var writer=new ExifToolKeywordWriter.Session();
            MetadataFileWriter.WriteStagedJpeg(path,new[]{"-IFD0:Orientation#=6"},writer,
                (_,_)=>throw new Exception("Unexpected native rewrite of existing orientation."),
                CancellationToken.None,false,out _);
            if(!File.ReadAllBytes(path).SequenceEqual(expected))
                throw new Exception("Staged rotation changed unrelated original bytes.");
        }
    }

    private static void OrderedAsyncAdmissionRegression()
    {
        static async Task Check()
        {
            using var sandbox=new Sandbox();
            var (db,_,_)=sandbox.Prepare();
            await using var scheduler=new PCasaScheduler();
            scheduler.EnableDurablePackages(db);
            const string type="test-ordered-admission-v1";
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.RegisterDurablePackageType(type,(id,_)=>{
                var package=new SchedulerTaskPackage(id);
                package.AddStep(token=>release.Task.WaitAsync(token));
                return package;
            });
            Task<Task> first,second,third;
            using(db.EnterCatalogWrite())
            {
                first=scheduler.AdmitDurableRecipeAsync("order:first",type,"{}",SchedulerPriority.ManualAction);
                second=scheduler.AdmitDurableRecipeAsync("order:second",type,"{}",SchedulerPriority.ManualAction);
                third=scheduler.AdmitDurableRecipeAsync("order:third",type,"{}",SchedulerPriority.ManualAction);
            }
            try
            {
                var tasks=await Task.WhenAll(first,second,third).WaitAsync(TimeSpan.FromSeconds(10));
                var rows=new DurablePackageJournal(db).Pending().Where(r=>r.Key.StartsWith("order:"))
                    .OrderBy(r=>r.Sequence).Select(r=>r.Key).ToArray();
                if(!rows.SequenceEqual(new[]{"order:first","order:second","order:third"}))
                    throw new Exception("Asynchronous admission inverted the journal sequence.");
                if(tasks.Any(t=>t.IsCompleted))
                    throw new Exception("Admission was incorrectly coupled to file execution.");
                release.TrySetResult();
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally{release.TrySetResult();}
        }
        Check().GetAwaiter().GetResult();
    }

    private static void MpfIndexRepairRegression()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"repair-mpf.jpg");
        WriteJpeg(path);
        var jpeg=File.ReadAllBytes(path);
        foreach(bool little in new[]{true,false})
        {
            // A genuine JPEG in each entry, with opaque padding/trailer and
            // a nested SOI in an APP segment of the second JPEG.
            byte[] nested={255,225,0,8,255,216,255,217,12,34};
            var second=jpeg[..2].Concat(nested).Concat(jpeg[2..]).ToArray();
            var payload=new byte[94];
            "MPF\0"u8.CopyTo(payload);
            payload[4]=payload[5]=(byte)(little?'I':'M');
            void U16(byte[] b,int at,ushort value)
            {
                if(little) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at,2),value);
                else System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at,2),value);
            }
            void U32(byte[] b,int at,uint value)
            {
                if(little) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at,4),value);
                else System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at,4),value);
            }
            U16(payload,6,42);U32(payload,8,8);U16(payload,12,3);
            U16(payload,14,0xb000);U16(payload,16,7);U32(payload,18,4);
            "0100"u8.CopyTo(payload.AsSpan(22));
            U16(payload,26,0xb001);U16(payload,28,4);U32(payload,30,1);U32(payload,34,2);
            U16(payload,38,0xb002);U16(payload,40,7);U32(payload,42,32);U32(payload,46,50);
            U32(payload,54,0x80030000);U16(payload,66,2);
            U32(payload,70,0x40010002);U32(payload,74,(uint)second.Length);
            // Non-index bytes in the APP2 must also be preserved.
            payload[^1]=77;
            int primaryEnd=jpeg.Length+payload.Length+4;
            byte[] gap={255,255,255,14,15,16,17}, trailer={255,255,45,46};
            int secondaryStart=primaryEnd+gap.Length;
            U32(payload,58,(uint)primaryEnd);
            U32(payload,78,(uint)(secondaryStart-10)); // TIFF starts at byte 10
            var segment=new byte[]{255,226,0,(byte)(payload.Length+2)}.Concat(payload);
            var expected=jpeg[..2].Concat(segment).Concat(jpeg[2..])
                .Concat(gap).Concat(second).Concat(trailer).ToArray();
            File.WriteAllBytes(path,expected);
            if(!JpegMpfIndexRepair.HasMpf(path,CancellationToken.None) ||
                JpegMpfIndexRepair.ValidateOrRepair(path,CancellationToken.None,true) ||
                !File.ReadAllBytes(path).SequenceEqual(expected))
                throw new Exception("Valid MPF was changed.");
            var damaged=(byte[])expected.Clone();
            U32(damaged,6+58,(uint)(primaryEnd+22756));
            U32(damaged,6+78,(uint)(secondaryStart-10-3));
            File.WriteAllBytes(path,damaged);
            var damagedIdentity=JpegMpfIndexRepair.SupportedIndexIdentity(path,CancellationToken.None);
            if(damagedIdentity is null)throw new Exception("Proven MPF profile not recognized.");
            Reject(damaged,false);
            if(!JpegMpfIndexRepair.ValidateOrRepair(path,CancellationToken.None,true) ||
                !File.ReadAllBytes(path).SequenceEqual(expected) ||
                JpegMpfIndexRepair.ValidateOrRepair(path,CancellationToken.None,false))
                throw new Exception("MPF repair did not restore exactly the two fields.");
            if(!damagedIdentity.SequenceEqual(JpegMpfIndexRepair.SupportedIndexIdentity(path,CancellationToken.None)!))
                throw new Exception("Relocated MPF fields altered the protected index identity.");
            // Simulate a native edit leaving those same two fields stale.
            // The common staged writer must repair only the exact profile,
            // then perform all its normal integrity and metadata checks.
            using(var writer=new ExifToolKeywordWriter.Session())
                MetadataFileWriter.WriteStagedJpeg(path,Array.Empty<string>(),writer,
                    (local,_)=>File.WriteAllBytes(local,damaged),CancellationToken.None,
                    false,out _);
            if(!File.ReadAllBytes(path).SequenceEqual(expected))
                throw new Exception("Post-edit MPF repair failed the staged publication regression.");
            var wrongSize=(byte[])damaged.Clone();
            U32(wrongSize,6+74,(uint)(second.Length+1));
            Reject(wrongSize,true);
            Reject(damaged.Concat(second).ToArray(),true);
            Reject(damaged[..(secondaryStart+second.Length-2)],true);
        }

        void Reject(byte[] bytes,bool allowRepair)
        {
            File.WriteAllBytes(path,bytes);
            try
            {
                JpegMpfIndexRepair.ValidateOrRepair(path,CancellationToken.None,allowRepair);
                throw new Exception("Unsafe MPF was accepted.");
            }
            catch(InvalidDataException) { }
            if(!File.ReadAllBytes(path).SequenceEqual(bytes))
                throw new Exception("Rejected MPF was modified.");
        }
    }

    private static void MpfStagedWriterPreservesBothImages()
    {
        using var sandbox = new Sandbox();
        var jpeg = Path.Combine(sandbox.Images, "dual-mpf.jpg");
        var second = Path.Combine(sandbox.Images, "gainmap.jpg");
        WriteJpeg(jpeg);
        WriteJpeg(second);
        RunExifTool("-overwrite_original", "-EXIF:Make=Samsung",
            "-EXIF:Model=SM-S938B",
            "-EXIF:DateTimeOriginal=2025:12:27 13:01:29", jpeg);
        var primary = File.ReadAllBytes(jpeg);
        var secondary = File.ReadAllBytes(second);
        File.Delete(second);

        var iso = Segment(0xe2,
            System.Text.Encoding.ASCII.GetBytes(
                "urn:iso:std:iso:ts:21496:-1\0\0\0\0\0"));
        var vendorApp = Segment(0xe4,
            System.Text.Encoding.ASCII.GetBytes(
                "Samsung non-editable camera/HDR extension"));

        // MPF version 0100: 2 images, 2x16-byte MPEntry, absolute second
        // image beginning computed relative to the MPF TIFF header.
        var payload = new byte[86];
        "MPF\0"u8.CopyTo(payload);
        payload[4] = (byte)'I';
        payload[5] = (byte)'I';
        void U16(int at, ushort val) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
                payload.AsSpan(at, 2), val);
        void U32(int at, uint val) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
                payload.AsSpan(at, 4), val);
        U16(6, 42);
        U32(8, 8);
        U16(12, 3);
        U16(14, 0xb000); U16(16, 7); U32(18, 4);
        "0100"u8.CopyTo(payload.AsSpan(22));
        U16(26, 0xb001); U16(28, 4); U32(30, 1); U32(34, 2);
        U16(38, 0xb002); U16(40, 7); U32(42, 32); U32(46, 50);
        U32(50, 0); // IFD next offset
        U32(54, 0x00030000); // Primary JPEG attributes
        var insert = 2;
        while (insert + 4 < primary.Length && primary[insert] == 0xff &&
            primary[insert + 1] is >= 0xe0 and <= 0xef)
        {
            var size = (primary[insert + 2] << 8) | primary[insert + 3];
            insert += size + 2;
        }
        var mpfBytes = Segment(0xe2, payload);
        var sizeFirst = primary.Length + iso.Length +
            vendorApp.Length + mpfBytes.Length;
        U32(58, (uint)sizeFirst);
        U32(62, 0);
        U32(74, (uint)secondary.Length);
        // MPF's TIFF header starts after the preceding ISO APP2 block.
        var mpfTiffAt = insert + iso.Length + vendorApp.Length + 8;
        U32(78, (uint)(sizeFirst - mpfTiffAt));
        mpfBytes = Segment(0xe2, payload);
        var combined = new byte[sizeFirst + secondary.Length];
        Buffer.BlockCopy(primary, 0, combined, 0, insert);
        Buffer.BlockCopy(iso, 0, combined, insert, iso.Length);
        Buffer.BlockCopy(vendorApp, 0, combined, insert + iso.Length,
            vendorApp.Length);
        Buffer.BlockCopy(mpfBytes, 0, combined,
            insert + iso.Length + vendorApp.Length, mpfBytes.Length);
        Buffer.BlockCopy(primary, insert, combined,
            insert + iso.Length + vendorApp.Length + mpfBytes.Length,
            primary.Length - insert);
        Buffer.BlockCopy(secondary, 0, combined, sizeFirst, secondary.Length);
        File.WriteAllBytes(jpeg, combined);

        var sourceHash = JpegGpsPatchPrototype.CompressedImageHash(jpeg);
        var modificationTime = File.GetLastWriteTimeUtc(jpeg);
        using var writer = new ExifToolKeywordWriter.Session { ForceStagedJpegWrites = true };
        writer.Write(jpeg, new[] { "2025", "La Palma" });
        writer.WriteGps(jpeg, 53.5, 10.25);
        writer.WriteOrientation(jpeg, 6, CancellationToken.None);
        writer.WriteExactExifDates(jpeg, new Dictionary<string,string?>
        {
            ["EXIF:DateTimeOriginal"] = "2024:01:02 03:04:05"
        });
        if (writer.LastVerifiedExif is not { } staged ||
            !ImageExifReader.SourceFileMatches(staged.Json, jpeg, true) ||
            MetadataFileWriter.Orientation(staged) != 6 ||
            staged.DateTimeOriginal != "2024:01:02 03:04:05")
            throw new Exception("MPF metadata publication did not return verified original identity.");
        if (!sourceHash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(jpeg)))
            throw new Exception("MPF edit changed the original compressed picture stream.");
        var meta = new ImageExifReader().Read(jpeg);
        if (meta.GpsLatitude is not double lat ||
            Math.Abs(lat - 53.5) > 0.0001)
            throw new Exception("MPF GPS did not survive native edit.");
        if (!writer.ReadSnapshot(jpeg).Combined.Contains("2025") ||
            !writer.ReadSnapshot(jpeg).Combined.Contains("La Palma"))
            throw new Exception("MPF tags did not survive native edit.");
        if (File.GetLastWriteTimeUtc(jpeg) == modificationTime)
            throw new Exception("MPF editing did not advance timestamp.");
        if (Directory.GetFiles(sandbox.Images).Length != 1)
            throw new Exception("MPF editing leaked local candidate in image folder.");

        static byte[] Segment(byte marker, byte[] payload)
        {
            var segment = new byte[payload.Length + 4];
            segment[0] = 0xff; segment[1] = marker;
            var length = payload.Length + 2;
            segment[2] = (byte)(length >> 8);
            segment[3] = (byte)length;
            Buffer.BlockCopy(payload, 0, segment, 4, payload.Length);
            return segment;
        }
    }

    private static void SequentialFaceNamingKeepsThumbnails()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"two-faces.jpg");
        WriteJpeg(path);
        var (db,root,scanner)=sandbox.Prepare();
        if(scanner.Scan(root).Failed!=0)throw new Exception("Cannot seed face metadata test.");
        var id=new ImageCatalogRepository(db).GetImageId(path)??throw new Exception("No image.");
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(root.Id,root.LocalPath,true);
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        if(!catalog.TryComplete(catalog.TryBegin(id)!,"test",new byte[32],new[]{
            new FaceCatalogRepository.Observation(.1,.1,.3,.4,.9,vector),
            new FaceCatalogRepository.Observation(.6,.1,.3,.4,.9,vector.Select(x=>-x).ToArray())}))
            throw new Exception("Cannot seed two faces.");
        var ops=new FacePersonOperations(db,tagConfirmed:true);
        var people=ops.People(known:false);
        if(people.Count!=2)throw new Exception("Two groups expected.");
        var filter=new FacePersonFilter(db);
        var before=people.Select(p=>ops.Faces(p.Id).Single()).ToArray();
        var cache=new BrowseCacheRepository(db);
        var tiers=new BrowseThumbnailProfileRepository(db).Get().Tiers;
        var projections=tiers.ToDictionary(t=>t,t=>cache.GetGalleryProjection(t).Single(x=>x.ImageId==id));
        var locations=tiers.ToDictionary(t=>t,t=>cache.ResolveThumbnailLocations(new[]{projections[t]})[id]);
        using var writer=new ExifToolKeywordWriter.Session{ForceStagedJpegWrites=true};
        var tags=new ImageTagRepository(db);
        void CheckViewerHash()
        {
            var info=new PhotoViewerImageRepository(db).Get(id)!;
            var verified=PhotoViewerImageLoader.LoadVerified(info,512,CancellationToken.None);
            if(info.ContentFingerprint is null||!info.ContentFingerprint.SequenceEqual(verified.Hash))
                throw new Exception("Opening the metadata-only edited original would force recataloguing.");
        }
        long first=ops.NameSelected(people[0].Id,new[]{id},"First test name","First","test name",default);
        tags.ApplyPendingImageEdits(id,tags.PendingEditsForImage(id),writer,default);
        CheckViewerHash();
        if(!filter.ImageIds(new[]{people[1].Id},reviewOnly:true).Contains(id)||
           !filter.ImageIds(new[]{first},includePersonTags:true).Contains(id)||
           catalog.TryBegin(id) is not null)
            throw new Exception("First name write invalidated the other face or its photo.");
        var firstTicks=File.GetLastWriteTimeUtc(path).Ticks;
        foreach(var tier in tiers)
        {
            // The existing compact projection predates the new physical
            // revision. It must still resolve the identical immutable pixels.
            var resolved=cache.ResolveThumbnailLocations(new[]{projections[tier]});
            if(firstTicks==projections[tier].ModifiedUtcTicks||
                !resolved.TryGetValue(id,out var entry)||entry.ModifiedUtcTicks!=firstTicks||
                entry.PackFile!=locations[tier].PackFile||
                entry.ByteOffset!=locations[tier].ByteOffset||entry.ByteLength!=locations[tier].ByteLength)
                throw new Exception("First name write lost a cached thumbnail tier or failed to advance its source stamp.");
        }
        long second=ops.NameSelected(people[1].Id,new[]{id},"Second test name","Second","test name",default);
        tags.ApplyPendingImageEdits(id,tags.PendingEditsForImage(id),writer,default);
        CheckViewerHash();
        if(catalog.TryBegin(id) is not null||
            ops.Faces(first).Single().Id!=before[0].Id||
            ops.Faces(second).Single().Id!=before[1].Id||
            !filter.ImageIds(new[]{first},includePersonTags:true).Contains(id)||
            !filter.ImageIds(new[]{second},includePersonTags:true).Contains(id))
            throw new Exception("Second name write changed face identity or membership.");
        var secondTicks=File.GetLastWriteTimeUtc(path).Ticks;
        foreach(var tier in tiers)
        {
            var resolved=cache.ResolveThumbnailLocations(new[]{projections[tier]});
            if(secondTicks==firstTicks||!resolved.TryGetValue(id,out var entry)||
                entry.ModifiedUtcTicks!=secondTicks||entry.PackFile!=locations[tier].PackFile||
                entry.ByteOffset!=locations[tier].ByteOffset||entry.ByteLength!=locations[tier].ByteLength)
                throw new Exception("Second name write lost a cached thumbnail tier or failed to advance its source stamp.");
            // A generic page token or mismatched packed identity cannot
            // use metadata as permission to accept a different revision.
            if(cache.ResolveThumbnailLocations(new[]{projections[tier] with {DeferredLocationSnapshot=1}}).Count!=0||
               cache.ResolveThumbnailLocations(new[]{projections[tier] with {DeferredLocationSnapshot=projections[tier].DeferredLocationSnapshot==long.MinValue?long.MinValue+1:long.MinValue}}).Count!=0)
                throw new Exception("Unproven preview identity bypassed source revision validation.");
        }
        // Simulate a later replacement of the physical packed span using
        // the real cache-revision trigger, even though a metadata receipt
        // is still current. Old gallery rows must never cross that boundary.
        using(var conn=db.OpenConnection())using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="UPDATE thumbnail_entries SET byte_offset=byte_offset WHERE image_id=$id;";
            cmd.Parameters.AddWithValue("$id",id);
            cmd.ExecuteNonQuery();
        }
        foreach(var tier in tiers)
            if(cache.ResolveThumbnailLocations(new[]{projections[tier]}).Count!=0)
                throw new Exception("A metadata receipt allowed a replaced packed span to resolve.");

    }

    private static void SamePhotoFacesAndBmpRepair()
    {
        using var sandbox=new Sandbox();
        var jpg=Path.Combine(sandbox.Images,"two-appearances.jpg");
        var bmp=Path.Combine(sandbox.Images,"windows-bitmap.bmp");
        WriteJpeg(jpg);
        var pixels=Enumerable.Repeat((byte)120,40*24*3).ToArray();
        var bitmap=BitmapSource.Create(40,24,96,96,PixelFormats.Bgr24,null,pixels,40*3);
        var encoder=new BmpBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var output=File.Create(bmp))encoder.Save(output);
        var (db,root,scanner)=sandbox.Prepare();
        var result=scanner.Scan(root);
        if(result.Failed!=0)throw new Exception("BMP failed in actual Windows import pipeline.");
        var repository=new ImageCatalogRepository(db);
        var jpgId=repository.GetImageId(jpg)!.Value;
        var bmpId=repository.GetImageId(bmp)!.Value;
        var faceCatalog=new FaceCatalogRepository(db);
        faceCatalog.SetFolderEnabled(root.Id,root.LocalPath,true);
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        if(!faceCatalog.TryComplete(faceCatalog.TryBegin(jpgId)!,"test",new byte[32],new[]{
            new FaceCatalogRepository.Observation(.1,.1,.3,.3,.9,vector),
            new FaceCatalogRepository.Observation(.6,.1,.3,.3,.9,vector.Select(x=>-x).ToArray())}))
            throw new Exception("Same-photo face fixture failed.");
        var ops=new FacePersonOperations(db,tagConfirmed:true);
        var groups=ops.ImageFaces(jpgId).Select(f=>f.PersonId!.Value).Distinct().ToArray();
        if(groups.Length!=2)throw new Exception("Fixture needs two independently selectable faces.");
        var named=ops.NameSelected(groups,new[]{jpgId},"Same person",null,null);
        if(ops.ImageFaces(jpgId).Count(f=>f.PersonId==named&&f.State==FaceAssignmentState.Confirmed)!=2)
            throw new Exception("Two selected observations on the same photo were not assigned.");
        var tags=new ImageTagRepository(db);
        if(tags.PendingEditsForImage(jpgId).Count!=1)
            throw new Exception("Same-photo assignment queued duplicate original tags.");
        if(tags.QueueTagEdit(new[]{bmpId},"Unsupported BMP original tag",false)!=0||
            tags.PendingEditsForImage(bmpId).Count!=0)
            throw new Exception("Unsupported BMP write was admitted.");
        using(var dbConnection=db.OpenConnection())using(var cmd=dbConnection.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET import_error='previous decoder',import_decoder_revision=0 WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",bmpId);cmd.ExecuteNonQuery();
        }
        var inventory=new CatalogInventoryCheck(db).Check(root,[],[],CancellationToken.None);
        if(!inventory.Changes.Any(x=>x.Path==bmp&&x.Kind==BackgroundFolderChangeKind.ScanFile&&x.ForceExifRefresh))
            throw new Exception("Old BMP import error was not automatically scheduled for retry.");
        if(scanner.ScanFile(root,bmp,forceExifRefresh:true).Failed!=0)
            throw new Exception("Old BMP decoder entry could not be repaired.");
        foreach(var tier in new BrowseThumbnailProfileRepository(db).Get().Tiers)
        {
            var entry=new BrowseCacheRepository(db).GetGalleryIndex(tier).Single(x=>x.ImageId==bmpId);
            using var reader=new PackedThumbnailReader();
            if(entry.HasImportError||reader.Load(entry,CancellationToken.None) is null)
                throw new Exception("BMP has no valid packed thumbnail in tier "+tier);
        }
        if(new CatalogInventoryCheck(db).Check(root,[],[],CancellationToken.None).Changes.Count!=0)
            throw new Exception("Repaired decoder entry was repeatedly requested.");
    }

    private static void DisguisedPngMetadataRoundTrip()
    {
        using var sandbox=new Sandbox();
        var path=Path.Combine(sandbox.Images,"gemini.jpg");
        var pixels=Enumerable.Repeat((byte)120,64*64*4).ToArray();
        var bitmap=BitmapSource.Create(64,64,96,96,PixelFormats.Bgr32,null,pixels,64*4);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var stream=File.Create(path))encoder.Save(stream);
        var stamp=File.GetLastWriteTimeUtc(path);
        using var writer=new ExifToolKeywordWriter.Session{ForceStagedJpegWrites=true};
        writer.Write(path,new[]{"Gemini","Person"});
        if(MetadataFileWriter.ImageContainer(path)!=".png"||
            !writer.ReadSnapshot(path).Xmp.Contains("Gemini")||
            !writer.ReadSnapshot(path).Combined.Contains("Person"))
            throw new Exception("Disguised PNG keywords did not persist.");
        writer.WriteGps(path,53.5,10.25);
        writer.WriteExactExifDates(path,new Dictionary<string,string?>{["EXIF:DateTimeOriginal"]="2024:01:02 03:04:05"});
        if(writer.LastVerifiedExif is not { } meta||
            meta.DateTimeOriginal!="2024:01:02 03:04:05"||
            meta.GpsLatitude is not double lat||Math.Abs(lat-53.5)>.0001||
            !ImageExifReader.SourceFileMatches(meta.Json,path,true))
            throw new Exception("Disguised PNG metadata not verified.");
        writer.Write(path,Array.Empty<string>());
        if(writer.ReadSnapshot(path).Combined.Count!=0||
            File.GetLastWriteTimeUtc(path)==stamp||Directory.GetFiles(sandbox.Images).Length!=1)
            throw new Exception("PNG metadata deletion, timestamp or cleanup failed.");
    }

    private static void JpegOriginalWriterRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "jpeg-fast-original.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original",
            "-EXIF:Make=Sony", "-EXIF:Model=ILCE-7M4",
            "-EXIF:Artist=Original",
            "-EXIF:DateTimeOriginal=2024:07:01 13:45:11",
            "-EXIF:GPSLatitude=48.135", "-EXIF:GPSLatitudeRef=N",
            "-EXIF:GPSLongitude=11.582", "-EXIF:GPSLongitudeRef=E", path);
        var before = JpegGpsPatchPrototype.CompressedImageHash(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var standard = RunExifTool("-s3", "-EXIF:Make", "-EXIF:Model",
            "-EXIF:Artist", "-EXIF:DateTimeOriginal", path);
        using (var writer = new ExifToolKeywordWriter.Session { ForceStagedJpegWrites = true })
        {
            writer.Write(path, new[] { "Keep", "Added" });
            var afterTags = writer.ReadSnapshot(path);
            if (!afterTags.Xmp.Contains("Keep") ||
                !afterTags.Iptc.Contains("Added"))
                throw new Exception("Optimized original Tag writer did not persist keywords.");
            writer.WriteGps(path, 53.5, 10.25);
            using (var exif = new ImageExifReader())
            {
                var result = exif.Read(path);
                if (result.GpsLatitude is not double lat ||
                    result.GpsLongitude is not double lon ||
                    Math.Abs(lat - 53.5) > 0.0001 ||
                    Math.Abs(lon - 10.25) > 0.0001)
                    throw new Exception("Optimized GPS original not updated.");
            }
            writer.WriteGps(path, null, null);
            using var final = new ImageExifReader();
            if (final.Read(path).GpsLatitude is not null ||
                final.Read(path).GpsLongitude is not null)
                throw new Exception("Optimized original GPS deletion failed.");
            writer.Write(path, Array.Empty<string>());
            if (writer.ReadSnapshot(path).Combined.Count != 0)
                throw new Exception("Optimized original Tag deletion failed.");
        }
        if (!before.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(path)) ||
            File.GetLastWriteTimeUtc(path) == stamp ||
            RunExifTool("-s3", "-EXIF:Make", "-EXIF:Model",
                "-EXIF:Artist", "-EXIF:DateTimeOriginal", path) != standard)
            throw new Exception("Fast original JPEG edits changed pixels, timestamp or camera EXIF.");
        if (Directory.EnumerateFiles(sandbox.Images).Count() != 1)
            throw new Exception("Fast original JPEG editing leaked temporary copies or sidecars.");

        // Unknown file types MUST be sent to the existing ExifTool writer.
        if (JpegMetadataOriginalWriter.TryWriteTags(
            Path.Combine(sandbox.Images, "unsupported.nef"), new[] { "X" },
            new ExifToolKeywordWriter.Session(), CancellationToken.None))
            throw new Exception("RAW format was accepted by JPEG-only writer.");
    }

    private static void JpegTagAndGpsPrototypeRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "combined-jpeg-original.jpg");
        var updated = Path.Combine(sandbox.Images, "combined-jpeg-updated.jpg");
        var cleared = Path.Combine(sandbox.Images, "combined-jpeg-cleared.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original",
            "-EXIF:Make=Sony", "-EXIF:Model=ILCE-7M4",
            "-EXIF:DateTimeOriginal=2024:04:03 09:01:02",
            "-EXIF:Artist=Preserve EXIF",
            "-EXIF:GPSLatitude=50.12345", "-EXIF:GPSLatitudeRef=N",
            "-EXIF:GPSLongitude=8.67891", "-EXIF:GPSLongitudeRef=E",
            path);
        using (var writer = new ExifToolKeywordWriter.Session())
            writer.Write(path, new[] { "Keep", "Delete" });
        var hash = JpegGpsPatchPrototype.CompressedImageHash(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var sourceFields = RunExifTool("-s3", "-EXIF:DateTimeOriginal",
            "-EXIF:Artist", "-EXIF:Make", "-EXIF:Model", path);

        using (var session = new ExifToolKeywordWriter.Session())
        {
            JpegTagRewritePrototype.CreateMetadataCopy(path, updated,
                new[] { "Keep", "Added" }, 53.5, 10.25, session);
            JpegTagRewritePrototype.CreateMetadataCopy(updated, cleared,
                new[] { "Keep" }, null, null, session);
        }

        using var gpsReader = new ImageExifReader();
        var input = gpsReader.Read(path);
        var newGps = gpsReader.Read(updated);
        var removedGps = gpsReader.Read(cleared);
        if (input.GpsLatitude is not double startLat ||
            Math.Abs(startLat - 50.12345) > 0.001 ||
            input.GpsLongitude is not double startLon ||
            Math.Abs(startLon - 8.67891) > 0.001)
            throw new Exception("JPEG Tag/GPS prototype changed the source.");
        if (newGps.GpsLatitude is not double lat ||
            Math.Abs(lat - 53.5) > 0.0001 ||
            newGps.GpsLongitude is not double lon ||
            Math.Abs(lon - 10.25) > 0.0001)
            throw new Exception("JPEG prototype did not update existing GPS.");
        if (removedGps.GpsLatitude is not null ||
            removedGps.GpsLongitude is not null)
            throw new Exception("JPEG prototype did not remove GPS.");
        using (var reader = new ExifToolKeywordWriter.Session())
        {
            var added = reader.ReadSnapshot(updated);
            var removed = reader.ReadSnapshot(cleared);
            foreach (var field in new[] { added.Xmp, added.Iptc })
                if (field.Count != 2 ||
                    !field.Contains("Keep") || !field.Contains("Added"))
                    throw new Exception("JPEG prototype failed combined Tag additions/deletions.");
            foreach (var field in new[] { removed.Xmp, removed.Iptc })
                if (field.Count != 1 || !field.Contains("Keep"))
                    throw new Exception("JPEG prototype failed Tag removal.");
        }
        foreach (var output in new[] { updated, cleared })
        {
            if (!hash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(output)) ||
                File.GetLastWriteTimeUtc(output) != stamp ||
                RunExifTool("-s3", "-EXIF:DateTimeOriginal",
                    "-EXIF:Artist", "-EXIF:Make", "-EXIF:Model", output) != sourceFields)
                throw new Exception("Prototype changed JPEG pixels or unrelated EXIF.");
        }
    }

    private static void JpegTagBenchmarkCreatesOnlyVerifiedCopies()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "benchmark-source.jpg");
        WriteJpeg(path);
        using (var writer = new ExifToolKeywordWriter.Session())
            writer.Write(path, new[] { "Existing Tag" });
        var originalHash = JpegGpsPatchPrototype.CompressedImageHash(path);
        var originalStamp = File.GetLastWriteTimeUtc(path);
        var initialFiles = Directory.GetFiles(sandbox.Images)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();

        var result = JpegTagBenchmarkRunner.Run(path);
        if (result.ExifToolElapsed <= TimeSpan.Zero ||
            result.PrototypeElapsed <= TimeSpan.Zero ||
            result.SourceBytes <= 0 ||
            !result.Verified || result.ToString().Contains("nicht verifiziert",
                StringComparison.OrdinalIgnoreCase))
            throw new Exception("User JPEG benchmark did not complete and verify.");
        // Multiple images share one native ExifTool session; verify that
        // each image still receives both Tag and GPS changes and leaves
        // no test output in the original folder.
        if (!Directory.GetFiles(sandbox.Images)
            .OrderBy(p => p, StringComparer.Ordinal)
            .SequenceEqual(initialFiles))
            throw new Exception("Single-file JPEG benchmark did not clean its test copies.");
        var second = Path.Combine(sandbox.Images, "benchmark-second.jpg");
        WriteJpeg(second);
        var secondHash = JpegGpsPatchPrototype.CompressedImageHash(second);
        var batchBefore = Directory.GetFiles(sandbox.Images)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var batchResult = JpegTagBenchmarkRunner.RunMany(new[] { path, second });
        if (!batchResult.Contains("2 Bilder", StringComparison.Ordinal) ||
            !batchResult.Contains("Alle Tag-/GPS-/Bilddatenprüfungen: Bestanden",
                StringComparison.Ordinal) ||
            !Directory.GetFiles(sandbox.Images)
                .OrderBy(p => p, StringComparer.Ordinal)
                .SequenceEqual(batchBefore) ||
            !secondHash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(second)))
            throw new Exception("Multi-file Tag/GPS benchmark changed originals or left copies.");
        if (!Directory.GetFiles(sandbox.Images)
            .OrderBy(p => p, StringComparer.Ordinal)
            .SequenceEqual(batchBefore) ||
            !JpegGpsPatchPrototype.CompressedImageHash(path)
                .SequenceEqual(originalHash) ||
            File.GetLastWriteTimeUtc(path) != originalStamp)
            throw new Exception("JPEG benchmark modified original or left test copies.");
    }

    private static void JpegTagRewritePrototypeRoundTrip()
    {
        using var sandbox = new Sandbox();
        var original = Path.Combine(sandbox.Images, "tag-prototype-original.jpg");
        var first = Path.Combine(sandbox.Images, "tag-prototype-added.jpg");
        var second = Path.Combine(sandbox.Images, "tag-prototype-removed.jpg");
        WriteJpeg(original);
        var originalHash = JpegGpsPatchPrototype.CompressedImageHash(original);
        using (var writer = new ExifToolKeywordWriter.Session())
            writer.Write(original, new[] { "Original", "Keep" });
        // Test source identity is the file AS GIVEN to the prototype,
        // after preparing the test JPEG with ExifTool.
        var originalTime = File.GetLastWriteTimeUtc(original);
        var inputHash = JpegGpsPatchPrototype.CompressedImageHash(original);
        if (!originalHash.SequenceEqual(inputHash))
            throw new Exception("ExifTool baseline changed compressed pixels.");

        // Compare equivalent operations: create a new test JPEG and add
        // keywords by the production ExifTool writer. Local results do
        // NOT establish SMB performance; remote gains require real testing.
        var baselinePath = Path.Combine(sandbox.Images, "tag-prototype-exiftool.jpg");
        var baselineTimer = System.Diagnostics.Stopwatch.StartNew();
        File.Copy(original, baselinePath);
        using (var standard = new ExifToolKeywordWriter.Session())
            standard.Write(baselinePath,
                new[] { "Original", "Keep", "Added with Ümlaut", "Another" });
        baselineTimer.Stop();
        if (!inputHash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(baselinePath)))
            throw new Exception("ExifTool benchmark copy changed compressed image bytes.");

        // This prototype generates new JPEG headers on a tiny local image
        // and copies original compressed bytes without touching source.
        var add = JpegTagRewritePrototype.CreateTagCopy(original, first,
            new[] { "Original", "Keep", "Added with Ümlaut", "Another" });
        using (var reader = new ExifToolKeywordWriter.Session())
        {
            var snap = reader.ReadSnapshot(first);
            foreach (var field in new[] { snap.Xmp, snap.Iptc })
                foreach (var name in new[] { "Original", "Keep",
                    "Added with Ümlaut", "Another" })
                    if (!field.Contains(name, StringComparer.Ordinal))
                        throw new Exception("Prototype failed to add tags in both metadata namespaces: " + name);
        }

        var remove = JpegTagRewritePrototype.CreateTagCopy(first, second,
            new[] { "Keep", "Another" });
        using (var reader = new ExifToolKeywordWriter.Session())
        {
            var snap = reader.ReadSnapshot(second);
            foreach (var field in new[] { snap.Xmp, snap.Iptc })
                if (field.Count != 2 ||
                    !field.Contains("Keep", StringComparer.Ordinal) ||
                    !field.Contains("Another", StringComparer.Ordinal))
                    throw new Exception("Prototype failed to remove existing tags.");
            var originalTags = reader.ReadSnapshot(original);
            if (!originalTags.Xmp.Contains("Original") ||
                originalTags.Xmp.Contains("Another"))
                throw new Exception("Prototype changed an original JPEG.");
        }
        if (!inputHash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(first)))
            throw new Exception("Added-tag JPEG changed compressed image bytes.");
        if (!inputHash.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(second)))
            throw new Exception("Removed-tag JPEG changed compressed image bytes.");
        if (File.GetLastWriteTimeUtc(original) != originalTime)
            throw new Exception("Tag prototype changed the original timestamp.");
        if (File.GetLastWriteTimeUtc(first) != originalTime)
            throw new Exception("Added-tag JPEG did not retain source timestamp.");
        if (File.GetLastWriteTimeUtc(second) != originalTime)
            throw new Exception("Removed-tag JPEG did not retain source timestamp.");
        if (Directory.EnumerateFiles(sandbox.Images).Any(p =>
            p.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith("_exiftool_tmp", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith("_original", StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Prototype left a sidecar/ExifTool orphan.");

        Console.WriteLine($"JPEG TAG PROTOTYPE local benchmark: ExifTool-copy-write=" +
            $"{baselineTimer.Elapsed.TotalMilliseconds:F0}ms; " +
            $"prototype-copy-write={(add.MetadataTime + add.CopyTime).TotalMilliseconds:F0}ms. " +
            "NOT a prediction for SMB/VPN.");
        Console.WriteLine($"JPEG TAG PROTOTYPE: add metadata={add.MetadataTime.TotalMilliseconds:F0}ms " +
            $"rewrite={add.CopyTime.TotalMilliseconds:F0}ms, " +
            $"remove metadata={remove.MetadataTime.TotalMilliseconds:F0}ms " +
            $"rewrite={remove.CopyTime.TotalMilliseconds:F0}ms; " +
            $"source={add.SourceBytes}B; " +
            $"header={add.OriginalMetadataBytes}->{add.ResultMetadataBytes}B; " +
            $"serverCopy={(add.ServerSideCopyUsed ? "yes" : "no")}");
    }

    private static void RawGpsCatalogOverridePreservesSource()
    {
        using var sandbox = new Sandbox();
        var jpegPath = Path.Combine(sandbox.Images, "raw-gps-seed.jpg");
        WriteJpeg(jpegPath);
        var (database, root, scanner) = sandbox.Prepare();
        if (scanner.Scan(root).Failed != 0)
            throw new Exception("Unable to index test image.");
        var id = new ImageCatalogRepository(database).GetImageId(jpegPath)
            ?? throw new Exception("Test image was not indexed.");
        // The bytes are a valid JPEG fixture, deliberately renamed to RAW
        // AFTER indexing so no actual proprietary RAW decoder is required.
        // This tests the safety decision by extension on the final source path.
        var rawPath = Path.Combine(sandbox.Images, "raw-gps-seed.arw");
        File.Move(jpegPath, rawPath);
        var file = new FileInfo(rawPath);
        var before = SHA256.HashData(File.ReadAllBytes(rawPath));
        using (var db = database.OpenConnection())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE images
                   SET local_path=$path,file_name=$name,file_size=$size,
                       modified_utc_ticks=$ticks
                 WHERE id=$id;
                """;
            cmd.Parameters.AddWithValue("$path", rawPath);
            cmd.Parameters.AddWithValue("$name", Path.GetFileName(rawPath));
            cmd.Parameters.AddWithValue("$size", file.Length);
            cmd.Parameters.AddWithValue("$ticks", file.LastWriteTimeUtc.Ticks);
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() != 1)
                throw new Exception("Test RAW catalog source was not updated.");
        }
        var gps = new GpsMetadataRepository(database);
        gps.Apply(id, 53.5, 10.25, GpsMetadataRepository.EditMode.Replace,
            CancellationToken.None);
        void AssertRawPosition(double? expectedLatitude, double? expectedLongitude)
        {
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT x.gps_latitude,x.gps_longitude,
                       o.gps_latitude,o.gps_longitude
                  FROM image_exif x JOIN raw_gps_overrides o ON o.image_id=x.image_id
                 WHERE x.image_id=$id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new Exception("RAW GPS catalog override was not saved.");
            for (var i = 0; i < 4; i += 2)
            {
                double? lat = row.IsDBNull(i) ? null : row.GetDouble(i);
                double? lon = row.IsDBNull(i+1) ? null : row.GetDouble(i+1);
                if ((lat is null) != (expectedLatitude is null) ||
                    (lon is null) != (expectedLongitude is null) ||
                    lat is double y && Math.Abs(y - expectedLatitude!.Value) > .0000001 ||
                    lon is double x && Math.Abs(x - expectedLongitude!.Value) > .0000001)
                    throw new Exception("RAW GPS location differs from persisted override.");
            }
        }
        AssertRawPosition(53.5,10.25);
        // Simulate scanner reparsing the unchanged RAW source without GPS.
        // The trigger must keep the user's assigned catalog coordinates.
        using (var db = database.OpenConnection())
        using (var command = db.CreateCommand())
        {
            command.CommandText =
                "UPDATE image_exif SET gps_latitude=NULL,gps_longitude=NULL WHERE image_id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
        AssertRawPosition(53.5, 10.25);
        gps.Apply(id, null, null, GpsMetadataRepository.EditMode.Remove,
            CancellationToken.None);
        AssertRawPosition(null, null);
        if (!SHA256.HashData(File.ReadAllBytes(rawPath)).SequenceEqual(before))
            throw new Exception("RAW source bytes changed during GPS assignment/removal.");
        database.Initialize();
        AssertRawPosition(null, null);
    }

    private static void GpsPngAndRelocation()
    {
        using var sandbox = new Sandbox();
        var original = Path.Combine(sandbox.Images, "Old");
        Directory.CreateDirectory(original);
        var png = Path.Combine(original, "photo.png");
        var jpeg = Path.Combine(sandbox.Images, "other.jpg");
        var pixels = Enumerable.Repeat((byte)120, 64*64*4).ToArray();
        var bitmap = BitmapSource.Create(64,64,96,96,PixelFormats.Bgra32,null,pixels,64*4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(png)) encoder.Save(stream);
        WriteJpeg(jpeg);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        var catalog = new ImageCatalogRepository(db);
        var id = catalog.GetImageId(png)!.Value;
        var jpegId = catalog.GetImageId(jpeg)!.Value;
        var before = PixelHash(png);
        var gps = new GpsMetadataRepository(db);
        if (!GpsCatalogOperations.SupportsEdit(png) || !GpsCatalogOperations.SupportsEdit(jpeg))
            throw new Exception("Mixed-folder PNG/JPEG selection rejected.");
        foreach (var target in new[]{id,jpegId})
            gps.Apply(target,53.5,10.25,GpsMetadataRepository.EditMode.Replace,CancellationToken.None);
        void AssertSource(string path)
        {
            using var connection = db.OpenConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT json_extract(x.exif_json,'$.SourceFile'),x.gps_latitude,x.gps_longitude
                FROM image_exif x WHERE x.image_id=$id;
                """;
            cmd.Parameters.AddWithValue("$id",id);
            using var row = cmd.ExecuteReader();
            if (!row.Read() || !ImageExifReader.IsSameSourcePath(row.GetString(0),path) ||
                Math.Abs(row.GetDouble(1)-53.5)>0.0001 || Math.Abs(row.GetDouble(2)-10.25)>0.0001)
                throw new Exception("GPS path or coordinates lost during relocation.");
            using var reader = new ImageExifReader();
            var exif = reader.Read(path);
            if (exif.GpsLatitude is not double lat || exif.GpsLongitude is not double lon ||
                Math.Abs(lat-53.5)>0.0001 || Math.Abs(lon-10.25)>0.0001 ||
                !before.SequenceEqual(PixelHash(path)))
                throw new Exception("PNG GPS write did not preserve pixels and native coordinates.");
        }
        AssertSource(png);
        var renamed = Path.Combine(sandbox.Images,"New");
        Directory.Move(original,renamed);
        new CatalogRenameService(db).RebaseDirectory(original,renamed,original,renamed);
        var newPng = Path.Combine(renamed,"photo.png");
        AssertSource(newPng);
        var final = Path.Combine(renamed,"renamed.png");
        File.Move(newPng,final);
        if (!catalog.RelocateImage(id,newPng,final,root))
            throw new Exception("Single image relocation failed.");
        AssertSource(final);
        // An unrelated embedded source must not be certified by a rename.
        using (var conn = db.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE image_exif SET exif_json=json_set(exif_json,'$.SourceFile',$wrong) WHERE image_id=$id";
            cmd.Parameters.AddWithValue("$wrong",jpeg);
            cmd.Parameters.AddWithValue("$id",id);
            cmd.ExecuteNonQuery();
        }
        var final2 = Path.Combine(renamed,"again.png");
        File.Move(final,final2);
        if (!catalog.RelocateImage(id,final,final2,root))
            throw new Exception("Second image relocation failed.");
        using var check = db.OpenConnection();
        using var select = check.CreateCommand();
        select.CommandText = "SELECT json_extract(exif_json,'$.SourceFile') FROM image_exif WHERE image_id=$id";
        select.Parameters.AddWithValue("$id",id);
        if (!ImageExifReader.IsSameSourcePath(select.ExecuteScalar() as string,jpeg))
            throw new Exception("Relocation certified unrelated EXIF source.");
    }

    private static void JpegGpsEditRoundTrip()
    {
        // The common Tag/GPS native writer starts with the proven SMB
        // size allowance. The same regression suite separately checks
        // link-learning, fast/slow adaptation and source isolation.
        var timeouts = new AdaptiveMetadataWriteTimeout();
        var budget = timeouts.GetTimeout("SMB:G:\\", 7L * 1024 * 1024);
        if (timeouts.GetTimeout("SMB:G:\\", 0) != TimeSpan.FromMinutes(2) ||
            budget != TimeSpan.FromSeconds(330) ||
            timeouts.GetTimeout("SMB:G:\\", long.MaxValue) != TimeSpan.FromMinutes(30))
            throw new Exception("Initial Tag/GPS timeout is not size-aware and bounded.");

        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "gps-edit.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original","-EXIF:DateTimeOriginal=2024:07:06 05:04:03",
            "-XMP-dc:Subject=Keep-GPS-Tag","-IPTC:Keywords=Keep-IPTC-Tag",path);
        using var nativeKeywords=new ExifToolKeywordWriter.Session();
        var originalKeywords=nativeKeywords.ReadSnapshot(path);
        var originalDates=ExifDateMetadata.ReadFields(path);
        var pixels = PixelHash(path);
        var originalTime = File.GetLastWriteTimeUtc(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        using var connection = db.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id FROM images LIMIT 1";
        var id = Convert.ToInt64(query.ExecuteScalar());
        var edit = new GpsMetadataRepository(db);

        void AssertGps(double? lat, double? lon)
        {
            using var reader = new ImageExifReader();
            var source = reader.Read(path);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT x.gps_latitude, x.gps_longitude,
                       x.source_file_size, i.file_size,
                       x.source_modified_utc_ticks,i.modified_utc_ticks
                  FROM image_exif x JOIN images i ON i.id=x.image_id
                 WHERE x.image_id=$id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new Exception("Missing GPS catalog projection.");
            double? catalogLat = row.IsDBNull(0) ? null : row.GetDouble(0);
            double? catalogLon = row.IsDBNull(1) ? null : row.GetDouble(1);
            static bool Equal(double? a, double? b) =>
                a is null && b is null ||
                a is double x && b is double y && Math.Abs(x-y) < 0.0001;
            if (!Equal(source.GpsLatitude,lat) || !Equal(source.GpsLongitude,lon) ||
                !Equal(catalogLat,lat) || !Equal(catalogLon,lon))
                throw new Exception("GPS original and SQLite no longer agree.");
            if (row.GetInt64(2) != row.GetInt64(3) ||
                row.GetInt64(4) != row.GetInt64(5))
                throw new Exception("GPS EXIF index provenance became stale.");
            var keywords=nativeKeywords.ReadSnapshot(path);
            if(!keywords.Xmp.SequenceEqual(originalKeywords.Xmp)||
                !keywords.Iptc.SequenceEqual(originalKeywords.Iptc)||
                ExifDateMetadata.ReadFields(path)!=originalDates)
                throw new Exception("GPS modification changed native keywords or capture dates.");
            if (File.GetLastWriteTimeUtc(path) == originalTime ||
                !pixels.SequenceEqual(PixelHash(path)))
                throw new Exception("GPS modification changed pixels or source timestamp.");
            if (Directory.EnumerateFiles(sandbox.Images).Any(file =>
                file.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith("_original", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith("_exiftool_tmp", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("GPS editing produced a forbidden sidecar or native orphan.");
        }

        bool observerReleased=false;
        void ObserveFolder(long _)
        {
            // Callback exceptions are deliberately isolated by CatalogChanges.
            // Test the result, not a thrown exception from that callback.
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                using var admission=db.EnterCatalogWrite(manual:true,token:deadline.Token);
                observerReleased=true;
            }
            catch(OperationCanceledException){}
        }
        CatalogChanges.PhotoFolderChanged+=ObserveFolder;
        try
        {
            edit.Apply(id, -33.81, 151.2, GpsMetadataRepository.EditMode.MissingOnly,
                CancellationToken.None);
            if(!observerReleased)
                throw new Exception("GPS publication held the catalog writer gate during observer notification.");
        }
        finally{CatalogChanges.PhotoFolderChanged-=ObserveFolder;}
        AssertGps(-33.81,151.2);
        edit.Apply(id, 50.1, 11.3, GpsMetadataRepository.EditMode.MissingOnly,
            CancellationToken.None);
        AssertGps(-33.81,151.2); // protected existing position
        edit.Apply(id, 50.1, 11.3, GpsMetadataRepository.EditMode.Replace,
            CancellationToken.None);
        AssertGps(50.1,11.3);
        edit.Apply(id, null, null, GpsMetadataRepository.EditMode.Remove,
            CancellationToken.None);
        AssertGps(null,null);

        // A later P0 GPS intent must remain authoritative, even after the
        // newer package completes and the earlier one resumes after a restart.
        var journal = new DurablePackageJournal(db);
        var olderKey = "gps:edit:older";
        var newerKey = "gps:edit:newer";
        journal.Put(olderKey, "gps-edit-v1",
            System.Text.Json.JsonSerializer.Serialize(new {ImageIds=new[] {id}}),
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        journal.Put(newerKey, "gps-edit-v1",
            System.Text.Json.JsonSerializer.Serialize(new {ImageIds=new[] {id}}),
            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
        edit.Apply(id, 44.2, 13.4, GpsMetadataRepository.EditMode.Replace,
            CancellationToken.None, packageKey: newerKey);
        AssertGps(44.2,13.4);
        edit.Apply(id, 52.1, 9.9, GpsMetadataRepository.EditMode.Replace,
            CancellationToken.None, packageKey: olderKey);
        AssertGps(44.2,13.4);
        try
        {
            using var writer = new ExifToolKeywordWriter.Session();
            writer.WriteGps(Path.ChangeExtension(path, ".cr3"), 1, 2);
            throw new Exception("Unsupported GPS RAW format was accepted.");
        }
        catch (NotSupportedException) { }
    }

    private static void JpegTagRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "keywords.jpg");
        WriteJpeg(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        using var conn = db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM images LIMIT 1";
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        var tags = new ImageTagRepository(db);
        var originalWriteTime = File.GetLastWriteTimeUtc(path);
        void AssertMetadataOnlyWrite()
        {
            var currentWriteTime=File.GetLastWriteTimeUtc(path);
            if (currentWriteTime == originalWriteTime)
                throw new Exception("Tag write did not publish a new source revision.");
            originalWriteTime=currentWriteTime;
            using var stateDb = db.OpenConnection();
            using var state = stateDb.CreateCommand();
            state.CommandText = """
                SELECT i.file_size, i.modified_utc_ticks,
                       x.source_file_size, x.source_modified_utc_ticks,i.content_sha256
                FROM images i LEFT JOIN image_exif x ON x.image_id = i.id
                WHERE i.id = $id;
                """;
            state.Parameters.AddWithValue("$id", id);
            using var row = state.ExecuteReader();
            if (!row.Read() ||
                row.GetInt64(0) != new FileInfo(path).Length ||
                row.GetInt64(1) != originalWriteTime.Ticks ||
                row.IsDBNull(2) || row.GetInt64(2) != row.GetInt64(0) ||
                row.GetInt64(3) != originalWriteTime.Ticks||
                row.IsDBNull(4)||!((byte[])row.GetValue(4)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
                throw new Exception("Tag-only edit invalidated catalog EXIF/cache fingerprint.");
            var scan = scanner.Scan(root);
            if (scan.Updated != 0 ||
                new BrowseCacheRepository(db).CountMissing(
                    new BrowseThumbnailProfileRepository(db).Get()) != 0)
                throw new Exception("Tag-only edit triggered an unnecessary image/cache re-import.");
        }
        tags.ChangeKeywords(id, "PCasaRegressionKeyword", remove: false);
        AssertMetadataOnlyWrite();
        var value = ImageTagRepository.ReadKeywords(path);
        if (value is null || !value.Contains("PCasaRegressionKeyword", StringComparison.Ordinal))
            throw new Exception("JPEG metadata tag was not saved in the original.");
        tags.ChangeKeywords(id, "PCasaRegressionKeyword", remove: true);
        AssertMetadataOnlyWrite();
        value = ImageTagRepository.ReadKeywords(path);
        if (value is null || value.Contains("PCasaRegressionKeyword", StringComparison.Ordinal))
            throw new Exception("Removing a tag did not update original JPEG metadata.");

        // A genuine repair request predating a metadata write must survive.
        // Its original scheduler receipt must not be replaced by the trigger.
        using(var pending=db.OpenConnection())using(var job=pending.CreateCommand())
        {
            job.CommandText="""
                INSERT INTO browse_cache_jobs(image_id,state,updated_utc)
                VALUES($id,'PENDING','2000-01-01T00:00:00.000Z');
                """;
            job.Parameters.AddWithValue("$id",id);
            job.ExecuteNonQuery();
        }
        tags.ChangeKeywords(id,"ExistingRepairMustSurvive",remove:false);
        using(var pending=db.OpenConnection())using(var job=pending.CreateCommand())
        {
            job.CommandText="SELECT updated_utc FROM browse_cache_jobs WHERE image_id=$id;";
            job.Parameters.AddWithValue("$id",id);
            if(!Equals(job.ExecuteScalar(),"2000-01-01T00:00:00.000Z"))
                throw new Exception("Metadata-only write discarded or replaced an existing cache repair.");
        }
    }

    private static void CatalogCleanupIndexesExist()
    {
        using var sandbox = new Sandbox();
        var (db, _, _) = sandbox.Prepare();
        using var connection = db.OpenConnection();
        foreach (var index in new[] {
            "idx_thumbnail_entries_pack_offset",
            "idx_images_root_local"
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name";
            command.Parameters.AddWithValue("$name", index);
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new Exception("Missing cleanup performance index: " + index);
        }
    }

    private static void NumericLookingKeywordsRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "numeric-looking-tags.jpg");
        WriteJpeg(path);
        var expected = new[] { "2025", "La Palma", "0012" };
        void AssertBothFields(ExifToolKeywordWriter.Session session)
        {
            var snapshot = session.ReadSnapshot(path);
            foreach (var field in new[] { snapshot.Xmp, snapshot.Iptc })
            {
                if (!field.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(expected))
                    throw new Exception(
                        "ExifTool JSON keyword read omitted numeric-looking text.");
            }
        }
        using (var writer = new ExifToolKeywordWriter.Session())
        {
            writer.Write(path, expected);
            AssertBothFields(writer); // same persistent ExifTool process
        }
        using (var independentReader = new ExifToolKeywordWriter.Session())
            AssertBothFields(independentReader);
    }

    private static void ExifToolOwnedWritersTerminate()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "owned-exiftool-child.jpg");
        WriteJpeg(path);
        using var session = new ExifToolKeywordWriter.Session();
        session.Read(path);
        var field = typeof(ExifToolKeywordWriter.Session).GetField(
            "_process", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("ExifTool process owner field missing.");
        var child = (System.Diagnostics.Process?)field.GetValue(session)
            ?? throw new Exception("ExifTool session did not start its own process.");
        if (!ExifToolKeywordWriter.HasLiveSessions || child.HasExited)
            throw new Exception("Owned ExifTool process was not registered.");
        var childPid = child.Id;
        ExifToolKeywordWriter.StopAll();
        // Dispose releases Process handles; inspecting child.HasExited after
        // dispose raises InvalidOperationException even if it exited cleanly.
        static bool IsProcessAlive(int pid)
        {
            try
            {
                using var probe = System.Diagnostics.Process.GetProcessById(pid);
                return !probe.HasExited;
            }
            catch (ArgumentException) { return false; }
        }
        if (IsProcessAlive(childPid) || ExifToolKeywordWriter.HasLiveSessions)
            throw new Exception("Shutdown left an owned ExifTool process running.");
        // The durable file writer must still work after an orderly shutdown
        // of the previous native session, without sharing a dead process.
        using var next = new ExifToolKeywordWriter.Session();
        next.Write(path, new[] { "After clean ExifTool shutdown" });
        if (!ExifToolKeywordWriter.HasLiveSessions)
            throw new Exception("Replacement ExifTool process was not tracked.");
        ExifToolKeywordWriter.StopAll();
        if (ExifToolKeywordWriter.HasLiveSessions ||
            !(ImageTagRepository.ReadKeywords(path) ?? "")
                .Contains("After clean ExifTool shutdown", StringComparison.Ordinal))
            throw new Exception("Tag write or ExifTool final shutdown did not finish cleanly.");
    }

    private static void JpegTagTemporaryOutputsAreCleaned()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "metadata-temporary.jpg");
        WriteJpeg(path);
        var temporary = path + "_exiftool_tmp";

        // A previous failed native write left exactly ExifTool's own suffix
        // next to an intact original. It must not block a new metadata write
        // or grow an archive of temporary copies.
        File.WriteAllText(temporary, "abandoned-output");
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddHours(-2));
        using (var session = new ExifToolKeywordWriter.Session())
            session.Write(path, new[] { "No temp graveyard" });
        if (File.Exists(temporary) || !File.Exists(path) ||
            !ImageTagRepository.ReadKeywords(path)!.Contains("No temp graveyard"))
            throw new Exception("ExifTool left an abandoned temp or lost the original.");

        // A second PC may own a fresh native temp, or the process may still
        // hold the file. Neither case may be "cleaned" on assumption.
        var cleanup = typeof(ExifToolKeywordWriter.Session).GetMethod(
            "TryRemoveAbandonedTemporaryOutput",
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static)
            ?? throw new Exception("Scoped ExifTool cleanup missing.");
        void Prune() => cleanup.Invoke(null, new object[]
        {
            path, TimeSpan.FromMinutes(30)
        });
        File.WriteAllText(temporary, "fresh-output");
        Prune();
        if (!File.Exists(temporary))
            throw new Exception("Cleanup deleted a live ExifTool temp.");
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddHours(-2));
        using (var open = new FileStream(temporary, FileMode.Open,
            FileAccess.ReadWrite, FileShare.None))
        {
            Prune();
            if (!File.Exists(temporary))
                throw new Exception("Cleanup deleted another writer's locked temp.");
        }
        Prune();
        if (File.Exists(temporary) || !File.Exists(path))
            throw new Exception("Stale temp was not safely removed.");

        // If the original is absent, a temp could be the only remaining
        // data; never remove it, even if stale.
        var movedOriginal = path + ".preserved";
        File.WriteAllText(temporary, "only-recoverable-data");
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddHours(-2));
        File.Move(path, movedOriginal);
        try
        {
            Prune();
            if (!File.Exists(temporary))
                throw new Exception("Cleanup erased the only surviving file.");
        }
        finally
        {
            File.Move(movedOriginal, path);
            File.Delete(temporary);
        }
    }

    private static void JpegUnicodeTagPreservesPixels()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "Bilder mit Umlauten Äußeres.jpg");
        WriteJpeg(path);
        var before = PixelHash(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        using var connection = db.OpenConnection();
        using var image = connection.CreateCommand();
        image.CommandText = "SELECT id FROM images LIMIT 1";
        var id = Convert.ToInt64(image.ExecuteScalar());
        var keywords = new ImageTagRepository(db);
        try
        {
            keywords.ChangeKeywords(id, "Frühstück São Paulo", remove: false);
        }
        catch (Exception ex)
        {
            var observed = ImageTagRepository.ReadKeywords(path);
            throw new Exception("Unicode JPEG keyword verification failed. WIC read = '" +
                observed + "' (codepoints " +
                string.Join(" ", (observed ?? "").Select(c => ((int)c).ToString("X4"))) + ")", ex);
        }
        keywords.ChangeKeywords(id, "PCasa-Second-Tag", remove: false);
        var written = ImageTagRepository.ReadKeywords(path) ?? "";
        if (!written.Contains("Frühstück São Paulo", StringComparison.Ordinal) ||
            !written.Contains("PCasa-Second-Tag", StringComparison.Ordinal))
            throw new Exception("Unicode keyword or existing keyword was lost.");
        keywords.ChangeKeywords(id, "PCasa-Second-Tag", remove: true);
        var remaining = ImageTagRepository.ReadKeywords(path) ?? "";
        if (!remaining.Contains("Frühstück São Paulo", StringComparison.Ordinal) ||
            remaining.Contains("PCasa-Second-Tag", StringComparison.Ordinal))
            throw new Exception("Removing one keyword damaged another keyword.");
        if (!before.SequenceEqual(PixelHash(path)))
            throw new Exception("JPEG decoded pixels changed during lossless tag editing.");
    }

    private static void RawFormatsRecognized()
    {
        foreach (var extension in new[]
            { ".ARW", ".nef", ".NRW", ".cr2", ".cr3", ".DNG", ".RAF",
              ".RW2", ".orf", ".pef", ".srw", ".crw" })
        {
            var image = Path.Combine(Path.GetTempPath(), "camera" + extension);
            if (!RawImageSource.IsRawPath(image) ||
                !FolderScanner.IsSupportedImagePath(image))
                throw new Exception("Camera RAW not accepted by central scanner: " + extension);
        }
        if (RawImageSource.IsRawPath("photo.jpg") ||
            RawImageSource.Resolve("photo.jpg").Path != "photo.jpg")
            throw new Exception("RAW source handler changed JPEG code path.");
    }

    private static void ScanProgressUsesLocalThumbnails()
    {
        using var sandbox = new Sandbox();
        var image = Path.Combine(sandbox.Images, "scan-progress-preview.jpg");
        WriteJpeg(image);
        var (db, root, scanner) = sandbox.Prepare();

        void Verify(bool expectUnchanged)
        {
            ScanProgress? observed = null;
            var phaseStarted = false;
            var progress = new InlineProgress<ScanProgress>(p =>
            {
                if (!string.Equals(p.CurrentFile, image,
                        StringComparison.OrdinalIgnoreCase)) return;
                if (!p.PreviewCommitted)
                {
                    // This event describes CURRENT work, before slow
                    // thumbnail/EXIF processing. No uncommitted photo may
                    // be offered as a completed preview.
                    phaseStarted = true;
                    if (p.ReadingNew != !expectUnchanged ||
                        p.CurrentThumbnailPath is not null)
                        throw new Exception(
                            "Active scan phase did not distinguish reading a new picture from checking an existing one.");
                    return;
                }
                observed = p;
                if (p.CurrentThumbnailPath is not string preview ||
                    !File.Exists(preview) ||
                    string.Equals(preview, image, StringComparison.OrdinalIgnoreCase))
                    throw new Exception(
                        "Scan UI did not receive a valid committed LOCAL preview.");
                // Preview is published only after durable image/cache commit.
                if (new ImageCatalogRepository(db).GetImageId(image) is null)
                    throw new Exception("Scan preview was published before catalog commit.");
            });
            var result = scanner.Scan(root, progress);
            if (result.Failed != 0 || observed is null || !phaseStarted)
                throw new Exception("Scan never published its active operation and committed local preview.");
            if (expectUnchanged && result.Unchanged != 1)
                throw new Exception("Unchanged scan image was unnecessarily decoded.");
        }

        Verify(false);
        Verify(true);
    }

    private static void ScannerPublishesFoldersIncrementally()
    {
        using var sandbox = new Sandbox();
        var first = Path.Combine(sandbox.Images, "01-First");
        var second = Path.Combine(sandbox.Images, "02-Second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        WriteJpeg(Path.Combine(first, "photo1.jpg"));
        WriteJpeg(Path.Combine(second, "photo2.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        var committedImages = new List<(string Path, long FolderId)>();
        void OnIndexed(string path, long folderId)
        {
            if (new ImageCatalogRepository(db).GetImageId(path) is null)
                throw new Exception("Targeted gallery notification preceded durable image commit.");
            committedImages.Add((path, folderId));
        }
        CatalogChanges.ImageIndexed += OnIndexed;
        try
        {
            TestScan();
        }
        finally
        {
            CatalogChanges.ImageIndexed -= OnIndexed;
        }
        if (committedImages.Count != 2 ||
            committedImages.Select(entry => entry.FolderId).Distinct().Count() != 2)
            throw new Exception("Targeted gallery notifications did not identify both committed images.");

        void TestScan()
        {
        using var cancel = new CancellationTokenSource();
        ScanProgress? discovered = null;
        var callback = new InlineProgress<ScanProgress>(progress =>
        {
            if (progress.DiscoveredPhotoFolderId is not long folderId) return;
            if (discovered is not null) return;
            discovered = progress;

            // The directory event is published only after the first image
            // and its thumbnail index have committed. This is before the
            // scan has enumerated the second directory.
            var indexed = new ImageCatalogRepository(db).GetPhotoFolders();
            if (!indexed.Any(folder => folder.Id == folderId &&
                string.Equals(folder.LocalPath,
                    progress.DiscoveredPhotoFolderPath,
                    StringComparison.OrdinalIgnoreCase) && folder.ImageCount > 0))
                throw new Exception("Folder progress event preceded catalog commit.");
            if (new ImageCatalogRepository(db).CountAll() != 1)
                throw new Exception("Folder event was not incremental.");
            cancel.Cancel();
        });
        try
        {
            scanner.Scan(root, callback, cancel.Token);
            throw new Exception("Scanner ignored cancellation after first directory.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (discovered is not { DiscoveredPhotoFolderId: > 0 } ||
            new ImageCatalogRepository(db).CountAll() != 1)
            throw new Exception("New directory was not visible before completion.");

        var subsequent = new List<string>();
        var complete = new InlineProgress<ScanProgress>(p =>
        {
            if (p.DiscoveredPhotoFolderPath is string path)
                subsequent.Add(path);
        });
        scanner.Scan(root, complete);
        if (new ImageCatalogRepository(db).CountAll() != 2 ||
            !subsequent.Contains(second, StringComparer.OrdinalIgnoreCase))
            throw new Exception("Subsequent scan did not publish newly discovered sibling.");
        }
    }

    private static void ViewerDecodedGeometry()
    {
        // The Samsung original is stored 4032 x 3024 but EXIF 6 yields a
        // 3024 x 4032 portrait. The bitmap and viewer surface must have the
        // same aspect; Fit, 100% and the navigator use corrected dimensions.
        if (!ViewerImageGeometry.NeedsAxisSwap(4032, 3024, 3024, 4032))
            throw new Exception("EXIF 90-degree axes were not recognized.");
        if (ViewerImageGeometry.NeedsAxisSwap(4032, 3024, 4032, 3024))
            throw new Exception("Normal landscape was accidentally rotated.");
        if (ViewerImageGeometry.NeedsAxisSwap(4032, 3024, 1024, 768))
            throw new Exception("Downsampled landscape was accidentally rotated.");
        if (!ViewerImageGeometry.NeedsAxisSwap(4032, 3024, 384, 512))
            throw new Exception("Packed portrait preview was not recognized.");
        if (ViewerImageGeometry.NeedsAxisSwap(1000, 1000, 64, 64))
            throw new Exception("Square image must not swap axes.");
    }

    private static void RawPreviewOrientation()
    {
        using var sandbox = new Sandbox();
        // The historical test merely checked metadata width/height. A lazy
        // 90-degree libvips rotation may report correct dimensions but fail
        // at the first real PNG/JPEG encode with "out of order read".
        //
        // Use a JPEG-sized *embedded RAW preview*, not a tiny 96x48 icon,
        // because the sequential JPEG reader must cross several line-cache
        // boundaries before the backward/column-wise failure is observable.
        var original = Path.Combine(sandbox.Images, "embedded-preview.jpg");
        const int width = 1600, height = 900;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = (y * width + x) * 4;
            pixels[p] = (byte)(x % 255);
            pixels[p + 1] = (byte)(y % 255);
            pixels[p + 2] = 180;
            pixels[p + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgr32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(original)) encoder.Save(output);
        var sha = SHA256.HashData(File.ReadAllBytes(original));

        foreach (var size in new[] { 512, 1280 })
        foreach (var orientation in new[] { 1, 2, 3, 4, 5, 6, 7, 8 })
        {
            using var unrotated = NetVips.Image.Thumbnail(original, size,
                height: size, size: NetVips.Enums.Size.Down, noRotate: true);
            var expectedWidth = unrotated.Width;
            var expectedHeight = unrotated.Height;
            using var oriented = RawImageSource.ApplyOrientation(unrotated, orientation);
            var swapsAxes = orientation is 5 or 6 or 7 or 8;
            expectedWidth = swapsAxes ? unrotated.Height : unrotated.Width;
            expectedHeight = swapsAxes ? unrotated.Width : unrotated.Height;

            // Require actual pixel evaluation, not just lazy dimensions.
            // This is precisely the point where the former code failed.
            var png = oriented.PngsaveBuffer(compression: 1);
            using var decoded = NetVips.Image.NewFromBuffer(png);
            if (decoded.Width != expectedWidth ||
                decoded.Height != expectedHeight)
                throw new Exception(
                    $"RAW preview {size}px EXIF {orientation}: " +
                    $"{decoded.Width}x{decoded.Height} != {expectedWidth}x{expectedHeight}.");
            if (!sha.SequenceEqual(SHA256.HashData(File.ReadAllBytes(original))))
                throw new Exception("RAW preview orientation modified its source.");
        }
    }

    private static void EditedCandidateMetadataReplaced()
    {
        using var sandbox=new Sandbox();
        using var reader=new ImageExifReader();
        foreach(bool sourceHasDates in new[]{false,true})
        {
            var original=Path.Combine(sandbox.Images,"source-"+sourceHasDates+".jpg");
            WriteJpeg(original);
            // Set an explicit source metadata contract, including absent
            // fields. Source without a date must not inherit the editor date.
            RunExifTool("-overwrite_original","-EXIF:all=","-XMP:all=","-IPTC:all=",
                "-EXIF:Artist=Original photographer","-XMP-dc:Subject=Original tag",original);
            if(sourceHasDates)
                RunExifTool("-overwrite_original","-EXIF:DateTimeOriginal=2024:01:02 03:04:05",
                    "-EXIF:CreateDate=2024:01:02 04:04:05","-EXIF:ModifyDate=2024:02:03 05:06:07",
                    "-EXIF:OffsetTimeOriginal=+01:00","-EXIF:SubSecTimeOriginal=123",
                    "-XMP-exif:DateTimeOriginal=2024:01:02 03:04:05+01:00",original);
            var originalHash=SHA256.HashData(File.ReadAllBytes(original));
            // Both chunk orders from upstream ExifTool 13.60 PNG.t test 8.
            // A minimal synthetic C2PA JUMBF descriptor, not a real signature.
            // Before the upstream fix, caBX before eXIf hides the EXIF IFD.
            foreach(var (extension,jumbfAfter) in new[]{(".jpg",""),(".png",""),
                (".png","IHDR"),(".png","eXIf")})
            {
                var result=Path.Combine(sandbox.Images,"dirty-"+sourceHasDates+jumbfAfter+extension);
                if(extension==".jpg")WriteJpeg(result);
                else
                {
                    var pixels=new byte[]{0,0,0,0,40,60,80,128,100,120,140,255,1,2,3,200};
                    var bitmap=BitmapSource.Create(2,2,96,96,PixelFormats.Bgra32,null,pixels,8);
                    var encoder=new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream=File.Create(result);encoder.Save(stream);
                }
                RunExifTool("-overwrite_original","-EXIF:DateTimeOriginal=2030:03:04 05:06:07",
                    "-EXIF:CreateDate=2030:03:04 05:06:07","-EXIF:ModifyDate=2030:03:04 05:06:07",
                    "-EXIF:OffsetTimeOriginal=-05:00","-EXIF:SubSecTimeOriginal=999",
                    "-EXIF:Artist=Other artist","-EXIF:Make=Foreign camera",
                    "-EXIF:Model=Foreign model","-EXIF:UserComment=Foreign comment",
                    "-XMP-exif:DateTimeOriginal=2031:03:04 05:06:07",
                    "-XMP-dc:Subject=Editor tag","-XMP-dc:Description=Editor description",result);
                byte[] jumbfChunk=Convert.FromBase64String("AAAAJmNhQlgAAAAmanVtYgAAAB5qdW1kYzJwYQARABCAAACqADibcQNjMnBhAOMyX1k=");
                if(jumbfAfter.Length!=0)
                {
                    var bytes=File.ReadAllBytes(result);
                    int position=8;
                    bool inserted=false;
                    while(position+12<=bytes.Length)
                    {
                        int length=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(position,4));
                        if(length<0||length>bytes.Length-position-12)
                            throw new Exception("Invalid PNG fixture chunk length.");
                        string type=System.Text.Encoding.ASCII.GetString(bytes,position+4,4);
                        position+=length+12;
                        if(type!=jumbfAfter)continue;
                        using var output=new MemoryStream();
                        output.Write(bytes,0,position);
                        output.Write(jumbfChunk);
                        output.Write(bytes,position,bytes.Length-position);
                        File.WriteAllBytes(result,output.ToArray());
                        inserted=true;
                        break;
                    }
                    if(!inserted)throw new Exception("PNG fixture lacks "+jumbfAfter+" chunk.");
                }
                byte[] PixelBytes()
                {
                    using var stream=File.OpenRead(result);
                    var frame=BitmapDecoder.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                    var bitmap=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
                    var pixels=new byte[bitmap.PixelWidth*bitmap.PixelHeight*4];bitmap.CopyPixels(pixels,bitmap.PixelWidth*4,0);
                    return pixels;
                }
                var before=PixelBytes();
                if(extension==".png"&&!before.Where((_,index)=>index%4==3).Any(alpha=>alpha<255))
                    throw new Exception("Transparent PNG fixture lacks alpha.");
                var dirty=reader.Read(result);
                if(dirty.DateTimeOriginal!="2030:03:04 05:06:07"||dirty.CameraMake!="Foreign camera")
                    throw new Exception("Dirty external metadata fixture was not established.");
                // Exercise both initial preparation and an unaccepted retry.
                for(int attempt=0;attempt<2;attempt++)
                {
                    ExternalResultMetadata.CopyAll(original,result);
                    ExifDateMetadata.VerifyUnchanged(original,result);
                    var actual=reader.Read(result);
                    if(actual.CameraMake is not null||actual.CameraModel is not null||
                        RunExifTool("-s3","-EXIF:Artist",result).Trim()!="Original photographer"||
                        RunExifTool("-s3","-EXIF:UserComment","-XMP-dc:Description",result).Trim().Length!=0)
                        throw new Exception("Foreign metadata survived source transfer.");
                    if(!before.SequenceEqual(PixelBytes())||!originalHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(original))))
                        throw new Exception("Metadata replacement changed rendered pixels, alpha, or source bytes.");
                    if(jumbfAfter.Length!=0&&File.ReadAllBytes(result).AsSpan().IndexOf(jumbfChunk)<0)
                        throw new Exception("Metadata replacement removed or modified the PNG JUMBF chunk.");
                }
            }
        }
    }

    private static void ExternalResultGeometryPreserved()
    {
        using var sandbox=new Sandbox();
        var original=Path.Combine(sandbox.Images,"source-landscape-pixels.jpg");
        void WriteGeometry(string path,int width,int height)
        {
            var pixels=new byte[width*height*4];
            for(int i=0;i<pixels.Length;i+=4)
            {
                pixels[i]=(byte)(i%251);
                pixels[i+1]=125;pixels[i+2]=180;pixels[i+3]=255;
            }
            var bitmap=BitmapSource.Create(width,height,96,96,PixelFormats.Bgr32,null,pixels,width*4);
            var encoder=new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream=File.Create(path);
            encoder.Save(stream);
        }
        WriteGeometry(original,96,48);
        RunExifTool("-overwrite_original","-IFD0:Orientation#=6","-XMP-tiff:Orientation#=6",
            "-EXIF:ExifImageWidth=96","-EXIF:ExifImageHeight=48",
            "-XMP-tiff:ImageWidth=96","-XMP-tiff:ImageHeight=48",
            "-EXIF:DateTimeOriginal=2024:01:02 03:04:05","-EXIF:Make=PCasa Test",
            "-EXIF:Model=Test Camera","-XMP-dc:Subject=XMP-only "+new string('x',80),
            "-IPTC:Keywords=IPTC-only",original);
        using var nativeKeywords=new ExifToolKeywordWriter.Session();
        var sourceKeywords=nativeKeywords.ReadSnapshot(original);
        if(sourceKeywords.Xmp.Count!=1||sourceKeywords.Iptc.Count!=1)
            throw new Exception("Test native keyword fields were not established.");
        var originalBytes=SHA256.HashData(File.ReadAllBytes(original));
        Dictionary<string,string> Geometry(string path)
        {
            using var json=System.Text.Json.JsonDocument.Parse(RunExifTool("-j","-G1","-a","-s","-n",
                "-Orientation","-ImageWidth","-ImageHeight","-ExifImageWidth","-ExifImageHeight",path));
            return json.RootElement[0].EnumerateObject()
                .Where(field=>field.Name!="SourceFile")
                .ToDictionary(field=>field.Name,field=>field.Value.ToString());
        }
        var sourceGeometry=Geometry(original);
        if(!sourceGeometry.TryGetValue("IFD0:Orientation",out var sourceOrientation)||sourceOrientation!="6"||
            !sourceGeometry.TryGetValue("XMP-tiff:Orientation",out var sourceXmp)||sourceXmp!="6")
            throw new Exception("Test source has no nontrivial EXIF/XMP orientation.");
        foreach(var orientation in new[]{0,1,8})
        {
            var result=Path.Combine(sandbox.Images,$"portrait-{orientation}.jpg");
            WriteGeometry(result,48,96);
            var args=new List<string>{"-overwrite_original",
                "-EXIF:ExifImageWidth=48","-EXIF:ExifImageHeight=96",
                "-XMP-tiff:ImageWidth=48","-XMP-tiff:ImageHeight=96"};
            if(orientation!=0)
            {
                args.Add($"-IFD0:Orientation#={orientation}");
                args.Add($"-XMP-tiff:Orientation#={orientation}");
            }
            else
            {
                args.Add("-IFD0:Orientation=");
                args.Add("-XMP-tiff:Orientation=");
            }
            args.Add("-XMP-dc:Subject=Editor-added");
            args.Add("-IPTC:Keywords=Editor-added");
            args.Add(result);
            RunExifTool(args.ToArray());
            var expected=Geometry(result);
            var expectedOrientation=expected.Where(pair=>pair.Key.EndsWith(":Orientation",StringComparison.Ordinal)).ToArray();
            if(orientation==0?expectedOrientation.Length!=0:
                expectedOrientation.Length<2||expectedOrientation.Any(pair=>pair.Value!=orientation.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                throw new Exception("Test result orientation was not established: "+orientation);
            var pixels=JpegGpsPatchPrototype.CompressedImageHash(result);
            // Exercise the common transfer both with and without the
            // protected-date reconciliation used by durable batch results.
            ExternalResultMetadata.CopyAll(original,result,
                preserveProtectedDates:orientation!=1);
            var tags=nativeKeywords.ReadSnapshot(result);
            if(!tags.Xmp.SequenceEqual(sourceKeywords.Xmp)||!tags.Iptc.SequenceEqual(sourceKeywords.Iptc))
                throw new Exception("External result changed native keyword fields.");
            var actual=Geometry(result);
            if(expected.Count!=actual.Count||expected.Any(pair=>
                !actual.TryGetValue(pair.Key,out var value)||value!=pair.Value))
                throw new Exception("Source geometry overwrote the external result: "+orientation);
            if(!pixels.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(result)))
                throw new Exception("External result metadata changed compressed pixels.");
            using var reader=new ImageExifReader();
            var metadata=reader.Read(result);
            if(metadata.CameraMake!="PCasa Test"||metadata.CameraModel!="Test Camera"||
                metadata.DateTimeOriginal!="2024:01:02 03:04:05")
                throw new Exception("Capture metadata was not preserved.");
        }
        if(!originalBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(original))))
            throw new Exception("External metadata transfer modified the original.");
    }

    private static void GalleryRotationPreservesBytes()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "rotation.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original", "-IFD0:Orientation#=1",
            "-EXIF:DateTimeOriginal=2024:01:02 03:04:05", path);
        var pixels = JpegGpsPatchPrototype.CompressedImageHash(path);
        var dates = ExifDateMetadata.ReadFields(path);
        JpegCropWriter.RotateGalleryImage(path, 1, CancellationToken.None);
        using (var input = File.OpenRead(path))
            if (ExifOrientation.Read(input) != 6)
                throw new Exception("Clockwise rotation was not written to original.");
        JpegCropWriter.SetGalleryOrientation(path, 6, CancellationToken.None);
        using (var input = File.OpenRead(path))
            if (ExifOrientation.Read(input) != 6)
                throw new Exception("Absolute orientation replay rotated a second time.");
        JpegCropWriter.RotateGalleryImage(path, -1, CancellationToken.None);
        using (var input = File.OpenRead(path))
            if (ExifOrientation.Read(input) != 1)
                throw new Exception("Inverse rotation was not written to original.");
        if (!pixels.SequenceEqual(JpegGpsPatchPrototype.CompressedImageHash(path)) ||
            ExifDateMetadata.ReadFields(path) != dates)
            throw new Exception("Rotation changed protected image content.");
    }

    private static void JpegExifOrientationViewer()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "original-exif.jpg");
        const int originalWidth = 96, originalHeight = 48;
        var pixels = new byte[originalWidth * originalHeight * 4];
        for (var y = 0; y < originalHeight; y++)
        for (var x = 0; x < originalWidth; x++)
        {
            var p = (y * originalWidth + x) * 4;
            pixels[p] = x < originalWidth / 2 ? (byte)20 : (byte)200;
            pixels[p + 1] = y < originalHeight / 2 ? (byte)50 : (byte)170;
            pixels[p + 2] = 110;
            pixels[p + 3] = 255;
        }
        var source = BitmapSource.Create(originalWidth, originalHeight, 96, 96,
            PixelFormats.Bgr32, null, pixels, originalWidth * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using (var stream = File.Create(path)) encoder.Save(stream);

        foreach (var orientation in new[] { 1, 3, 6, 8 })
        {
            RunExifTool("-overwrite_original", $"-EXIF:Orientation#={orientation}", path);
            var shaBefore = SHA256.HashData(File.ReadAllBytes(path));
            using (var input = File.OpenRead(path))
            {
                if (ExifOrientation.Read(input) != orientation)
                    throw new Exception($"EXIF Orientation={orientation} was not read from JPEG.");
            }
            var info = new PhotoViewerImageInfo(1, path, Path.GetFileName(path),
                originalWidth, originalHeight);
            var actual = PhotoViewerImageLoader.Load(info, 4096,
                CancellationToken.None);
            var expectedWidth = orientation is 6 or 8
                ? originalHeight : originalWidth;
            var expectedHeight = orientation is 6 or 8
                ? originalWidth : originalHeight;
            if (actual.PixelWidth != expectedWidth ||
                actual.PixelHeight != expectedHeight)
                throw new Exception(
                    $"Orientation={orientation}: Viewer {actual.PixelWidth}x{actual.PixelHeight}, expected {expectedWidth}x{expectedHeight}.");
            if (!shaBefore.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
                throw new Exception("Viewing a JPEG unexpectedly changed source bytes.");
        }
    }

    private static void PartialCaptureDates()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "historical.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original", "-EXIF:DateTimeOriginal=",
            "-EXIF:CreateDate=2020:03:04 05:06:07", "-EXIF:Artist=Photographer", path);
        var pixels = PixelHash(path);
        var old = ExifDateMetadata.ReadFields(path);
        foreach (var date in new[] { "1977", "1977:05", "1977:05:15", "1977:05:15 12:34:56" })
        {
            ExifDateMetadata.SaveExplicit(path, old with { DateTimeOriginal = date });
            using var reader = new ImageExifReader();
            if (ExifDateMetadata.ReadFields(path) != (old with { DateTimeOriginal = date }) ||
                reader.Read(path).DateTimeOriginal != date || !pixels.SequenceEqual(PixelHash(path)))
                throw new Exception("Partial date failed actual native metadata round trip: " + date);
            if (date.Length < 19 && !string.IsNullOrWhiteSpace(RunExifTool("-s3", "-EXIF:DateTimeOriginal", path)))
                throw new Exception("Partial date falsely stored a complete EXIF timestamp.");
        }
        if (PathClassifier.CombineMappedPath(@"\\192.168.1.2\photos\", "") != @"\\192.168.1.2\photos" ||
            PathClassifier.CombineMappedPath(@"\\192.168.1.2\photos", @"AI\2020") != @"\\192.168.1.2\photos\AI\2020")
            throw new Exception("Mapped drive root fallback lost its UNC path.");
        var year = new BrowseThumbnailIndexEntry(1,1,384,"",0,0,1,1,
            TakenUtcTicks: new DateTime(1977,1,1).Ticks, CaptureDatePrecision:1);
        if (!GalleryFolderOrdering.MatchesCaptureDate(year,new DateTime(1977,1,1),new DateTime(1977,12,31)) ||
            GalleryFolderOrdering.MatchesCaptureDate(year,new DateTime(1977,1,1),new DateTime(1977,1,1)))
            throw new Exception("A year-only capture date matched an invented day.");
    }

    private static void CaptureDateFromFilenameRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "20240525_102030.jpg");
        var existing = Path.Combine(sandbox.Images, "20240526_112233.jpg");
        WriteJpeg(path);
        WriteJpeg(existing);
        RunExifTool("-overwrite_original", "-EXIF:DateTimeOriginal=",
            "-EXIF:CreateDate=2020:03:04 05:06:07",
            "-EXIF:ModifyDate=2021:03:04 05:06:07", "-EXIF:Artist=Photographer", path);
        RunExifTool("-overwrite_original", "-EXIF:DateTimeOriginal=2000:01:02 03:04:05", existing);
        var pixels = PixelHash(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var created = File.GetCreationTimeUtc(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        const string pendingKey="hash-upgrade:pending";
        new DurablePackageJournal(db).Put(pendingKey,"tag-edit-v2","{}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        // Recreate Alpha.191's transient table with its matching v25 ready
        // marker, then test a falsely v27-stamped catalog missing a table.
        foreach(var marker in new[]{"catalog-schema-ready-v25:","catalog-schema-ready-v27:"})
        {
            using(var legacy=db.OpenConnection())using(var cmd=legacy.CreateCommand())
            {
                cmd.CommandText="""
                    CREATE TABLE metadata_hash_transition(
                        image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                        old_hash BLOB NOT NULL,new_hash BLOB NOT NULL);
                    """;
                cmd.ExecuteNonQuery();
                if(marker.EndsWith("v27:",StringComparison.Ordinal))
                {
                    cmd.CommandText="DROP TABLE metadata_hash_verification;";
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText="PRAGMA schema_version;";
                var cookie=Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText="INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES($key);";
                cmd.Parameters.AddWithValue("$key",marker+cookie);
                cmd.ExecuteNonQuery();
            }
            db=new LocalDatabase(db.DatabasePath);
            db.Initialize();
            db.Initialize();
            using(var verified=db.OpenConnection())using(var cmd=verified.CreateCommand())
            {
                cmd.CommandText="""
                    SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                        AND name='metadata_hash_transition';
                    """;
                if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
                    throw new Exception("Retired hash transition table survived upgrade.");
                cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='metadata_hash_verification';";
                if(Convert.ToInt32(cmd.ExecuteScalar())!=1)
                    throw new Exception("Required hash verification table missing after upgrade.");
            }
            Require(db,2);
            if(!new DurablePackageJournal(db).Pending().Any(row=>row.Key==pendingKey))
                throw new Exception("Hash transition migration lost a durable job.");
        }
        // Real metadata publication and invalid-proof cases below exercise
        // the new revision guard on the upgraded catalog.
        using var conn = db.OpenConnection();
        (long Id, string Thumb, string? Date, long Size) Read(string file)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT i.id,i.thumbnail_path,x.date_time_original,i.file_size
                FROM images i LEFT JOIN image_exif x ON x.image_id=i.id
                WHERE i.local_path=$path;
                """;
            cmd.Parameters.AddWithValue("$path", file);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new Exception("Missing capture-date fixture.");
            return (row.GetInt64(0),row.GetString(1),row.IsDBNull(2)?null:row.GetString(2),row.GetInt64(3));
        }
        var before = Read(path);
        var old = Read(existing);
        var undoDirectory = Path.Combine(Path.GetDirectoryName(sandbox.Images)!, "undo");
        var worker = new FilenameCaptureDateWriter(db, new UndoOptions
        {
            DirectoryPath = undoDirectory
        });
        var requested = PhotoDateFromFilename.Recognize(Path.GetFileName(path))?.AsExifDateTime
            ?? throw new Exception("Filename date not recognized.");
        worker.Apply(before.Id, requested, true, CancellationToken.None);
        var after = Read(path);
        if (after.Id != before.Id || after.Thumb != before.Thumb ||
            after.Date != "2024:05:25 10:20:30" || after.Size != new FileInfo(path).Length ||
            File.GetLastWriteTimeUtc(path) == stamp || File.GetCreationTimeUtc(path) != created ||
            !pixels.SequenceEqual(PixelHash(path)) ||
            RunExifTool("-s3", "-EXIF:CreateDate", path).Trim() != "2020:03:04 05:06:07" ||
            RunExifTool("-s3", "-EXIF:ModifyDate", path).Trim() != "2021:03:04 05:06:07" ||
            RunExifTool("-s3", "-EXIF:Artist", path).Trim() != "Photographer" ||
            !OriginalFileMutationReceipts.IsConfirmedNotification(db, path))
            throw new Exception("Capture date lost a native metadata field, pixel data, stamp or catalog receipt.");
        var bytes = SHA256.HashData(File.ReadAllBytes(path));
        worker.Apply(before.Id, requested, true, CancellationToken.None);
        if (!bytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
            throw new Exception("Resumed date step rewrote an already committed original.");
        // The metadata publisher must reject a stale revision or path even
        // when an image ID is valid. A matching revision remains usable.
        using(var verify=db.OpenConnection())using(var tx=verify.BeginTransaction())
        {
            var info=new FileInfo(path);
            if(MetadataCatalogRevision.TryAdvanceStamp(verify,tx,before.Id,existing,info.Length,info.LastWriteTimeUtc.Ticks,info)||
               MetadataCatalogRevision.TryAdvanceStamp(verify,tx,before.Id,path,info.Length+1,info.LastWriteTimeUtc.Ticks,info)||
               !MetadataCatalogRevision.TryAdvanceStamp(verify,tx,before.Id,path,info.Length,info.LastWriteTimeUtc.Ticks,info))
                throw new Exception("Metadata publication accepted a stale or unrelated source revision.");
            tx.Rollback();
        }
        // Simulate exactly the formerly unhandled hash-baseline mismatch
        // after a verified metadata-only write with matching file stamps.
        using(var verify=db.OpenConnection())using(var tx=verify.BeginTransaction())
        {
            if(ContentHashService.RecordVerifiedHash(verify,tx,before.Id,new FileInfo(path),
                new OriginalFileMutationReceipts.MetadataHashProof(path,new byte[32],bytes)))
                throw new Exception("Unproven metadata hash transition was accepted.");
            OriginalFileMutationReceipts.RecordConfirmed(verify,tx,before.Id,new FileInfo(path));
            tx.Commit();
        }
        if(OriginalFileMutationReceipts.IsConfirmedNotification(db,path))
            throw new Exception("Own-write receipt suppressed required content verification.");
        if(!OriginalFileMutationReceipts.IsConfirmedNotification(db,path,notificationOnly:true))
            throw new Exception("Watcher did not recognize the already acknowledged own write.");
        var changes=new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),CancellationToken.None);
        if(!changes.Changes.Any(c=>c.Path==path&&c.DiagnosticReason?.Contains("HashVerification=True")==true))
            throw new Exception("Matching file stamps hid pending hash verification.");
        scanner.ScanFile(root,path);
        var clean=new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),CancellationToken.None);
        if(clean.Changes.Any(c=>c.Path==path)||!PixelHash(path).SequenceEqual(pixels))
            throw new Exception("Verified hash repair was not retired or changed pixels.");
        // A confirmed mutation without a usable proof must not silently
        // advance a previously verified reference. Reconcile this one image.
        using(var verify=db.OpenConnection())using(var tx=verify.BeginTransaction())
        {
            if(ContentHashService.RecordVerifiedHash(verify,tx,before.Id,new FileInfo(path),null))
                throw new Exception("Missing hash proof was accepted.");
            tx.Commit();
        }
        if(!new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),
            CancellationToken.None).Changes.Any(c=>c.Path==path&&
                (c.Origins&AutomaticChangeOrigin.HashVerification)!=0))
            throw new Exception("Missing proof lost a previously verified baseline.");
        scanner.ScanFile(root,path);
        // Missing SHA without a verification marker uses a metadata-only
        // repair (no thumbnail replacement or new image identity).
        var legacyThumb=Read(path).Thumb;
        using(var verify=db.OpenConnection())using(var cmd=verify.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET content_sha256=NULL WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",before.Id);cmd.ExecuteNonQuery();
        }
        if(!new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),
            CancellationToken.None).Changes.Any(c=>c.Path==path&&
                (c.Origins&AutomaticChangeOrigin.HashVerification)!=0))
            throw new Exception("Unhashed historical file was not scheduled through inventory verification.");
        scanner.ScanFile(root,path);
        using(var verify=db.OpenConnection())using(var cmd=verify.CreateCommand())
        {
            cmd.CommandText="SELECT content_sha256 FROM images WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",before.Id);
            if(cmd.ExecuteScalar() is not byte[] reference||!reference.SequenceEqual(bytes))
                throw new Exception("Unchanged source repair did not persist the real SHA-256.");
        }
        if(Read(path).Id!=before.Id||Read(path).Thumb!=legacyThumb||
           new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),
               CancellationToken.None).Changes.Any(c=>c.Path==path))
            throw new Exception("Hash-only repair replaced the thumbnail or generated repeated work.");
        // Missing historical reference is a separate, one-time import case,
        // never a fabricated successful hash comparison.
        using(var verify=db.OpenConnection())using(var tx=verify.BeginTransaction())
        {
            using var clear=verify.CreateCommand();clear.Transaction=tx;
            clear.CommandText="UPDATE images SET content_sha256=NULL WHERE id=$id";
            clear.Parameters.AddWithValue("$id",before.Id);clear.ExecuteNonQuery();
            if(ContentHashService.RecordVerifiedHash(verify,tx,before.Id,new FileInfo(path),
                new OriginalFileMutationReceipts.MetadataHashProof(path,bytes,bytes)))
                throw new Exception("Missing historical baseline was guessed.");
            tx.Commit();
        }
        scanner.ScanFile(root,path);
        using(var verify=db.OpenConnection())using(var cmd=verify.CreateCommand())
        {
            cmd.CommandText="SELECT content_sha256 FROM images WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",before.Id);
            if(cmd.ExecuteScalar() is not byte[] reference||!reference.SequenceEqual(bytes))
                throw new Exception("Targeted import failed to establish the real reference hash.");
        }
        if(new CatalogInventoryCheck(db).Check(root,Array.Empty<string>(),Array.Empty<string>(),
            CancellationToken.None).Changes.Any(c=>c.Path==path))
            throw new Exception("Confirmed legacy baseline generated another verification.");
        var oldBytes = SHA256.HashData(File.ReadAllBytes(existing));
        worker.Apply(old.Id, "2024:05:26 11:22:33", true, CancellationToken.None);
        if (!oldBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(existing))) ||
            Read(existing).Date != old.Date)
            throw new Exception("Missing-only mode overwrote a preexisting date.");
        worker.Apply(old.Id, "2024:05:26 11:22:33", false, CancellationToken.None);
        if (Read(existing).Date != "2024:05:26 11:22:33")
            throw new Exception("Explicit overwrite did not use the date and clock time in the filename.");
        if (Directory.Exists(undoDirectory) && Directory.EnumerateFileSystemEntries(undoDirectory).Any())
            throw new Exception("Metadata-only capture date created an Undo snapshot.");
        if (!FilenameCaptureDateWriter.Supports("20260720_161031.mp4") ||
            FilenameCaptureDateWriter.Supports("20260720_161031.mkv"))
            throw new Exception("MP4 date-write admission is not format-specific.");
        var video = Path.Combine(sandbox.Images, "20260720_161031.mp4");
        // Real one-frame 16x16 MPEG-4 video generated for this test.
        File.WriteAllBytes(video, Convert.FromBase64String(
            "AAAAHGZ0eXBpc29tAAACAGlzb21pc28ybXA0MQAAA0Btb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAD6AABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAACa3RyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAAAAAD6AAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAEAAAABAAAAAAACRlZHRzAAAAHGVsc3QAAAAAAAAAAQAAA+gAAAAAAAEAAAAAAeNtZGlhAAAAIG1kaGQAAAAAAAAAAAAAAAAAAEAAAABAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAGObWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAABTnN0YmwAAADqc3RzZAAAAAAAAAABAAAA2m1wNHYAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAEAAQAEgAAABIAAAAAAAAAAETTGF2YzYxLjE5LjEwMSBtcGVnNAAAAAAAAAAAAAAAAAAY//8AAABgZXNkcwAAAAADgICATwABAASAgIBBIBEAAAAAAw1AAAAAoAWAgIAvAAABsAEAAAG1iRMAAAEAAAABIADEjYgADQCEAhRjAAABskxhdmM2MS4xOS4xMDEGgICAAQIAAAAQcGFzcAAAAAEAAAABAAAAFGJ0cnQAAAAAAAMNQAAAAKAAAAAYc3R0cwAAAAAAAAABAAAAAQAAQAAAAAAcc3RzYwAAAAAAAAABAAAAAQAAAAEAAAABAAAAFHN0c3oAAAAAAAAAFAAAAAEAAAAUc3RjbwAAAAAAAAABAAADbAAAAGF1ZHRhAAAAWW1ldGEAAAAAAAAAIWhkbHIAAAAAAAAAAG1kaXJhcHBsAAAAAAAAAAAAAAAALGlsc3QAAAAkqXRvbwAAABxkYXRhAAAAAQAAAABMYXZmNjEuNy4xMDMAAAAIZnJlZQAAABxtZGF0AAABswAQBwAAAbYWBRhQbYLIHg8="));
        byte[] MediaPayload(string file)
        {
            var data = File.ReadAllBytes(file);
            for (var offset = 0; offset + 8 <= data.Length;)
            {
                var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(
                    data.AsSpan(offset, 4));
                if (size < 8 || size > data.Length - offset) break;
                if (data.AsSpan(offset + 4, 4).SequenceEqual("mdat"u8))
                    return data.AsSpan(offset + 8, size - 8).ToArray();
                offset += size;
            }
            throw new Exception("MP4 media payload missing.");
        }
        RunExifTool("-overwrite_original", "-QuickTime:CreateDate=2026:07:20 14:10:33", video);
        var media = MediaPayload(video);
        var videoStamp = File.GetLastWriteTimeUtc(video);
        scanner.Scan(root);
        var videoBefore = Read(video);
        var videoBytes = SHA256.HashData(File.ReadAllBytes(video));
        worker.Apply(videoBefore.Id, "2026:07:20 16:10:31", true, CancellationToken.None);
        if (!videoBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(video))))
            throw new Exception("Missing-only date edit modified MP4 with existing capture date.");
        worker.Apply(videoBefore.Id, "2026:07:20 16:10:31", false, CancellationToken.None);
        using var videoReader = new ImageExifReader();
        var videoAfter = Read(video);
        if (videoAfter.Date != "2026:07:20 16:10:31" ||
            videoReader.Read(video).DateTimeOriginal != "2026:07:20 16:10:31" ||
            videoAfter.Thumb != videoBefore.Thumb ||
            videoAfter.Size != new FileInfo(video).Length ||
            File.GetLastWriteTimeUtc(video) == videoStamp ||
            !media.SequenceEqual(MediaPayload(video)) ||
            RunExifTool("-s3", "-QuickTime:CreateDate", video).Trim() != "2026:07:20 14:10:33")
            throw new Exception("MP4 capture date did not round trip exactly or changed media/other dates.");
        var committedVideoBytes = SHA256.HashData(File.ReadAllBytes(video));
        worker.Apply(videoBefore.Id, "2026:07:20 16:10:31", false, CancellationToken.None);
        if (!committedVideoBytes.SequenceEqual(SHA256.HashData(File.ReadAllBytes(video))))
            throw new Exception("MP4 date replay rewrote an already committed video.");
        if (PhotoDateFromFilename.Recognize("IMG-20240525-WA0001.jpg")?.Time is not null)
            throw new Exception("Date-only filename acquired an invented time.");
    }

    private static void JpegExifFieldsSurviveTags()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "metadata-preservation.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original",
            "-EXIF:DateTimeOriginal=2018:07:06 05:04:03",
            "-EXIF:Artist=Original Photographer",
            "-EXIF:GPSLatitude=53.5","-EXIF:GPSLatitudeRef=N",
            "-EXIF:GPSLongitude=10.25","-EXIF:GPSLongitudeRef=E",path);
        var dateBefore = RunExifTool("-s3", "-EXIF:DateTimeOriginal", path).Trim();
        var artistBefore = RunExifTool("-s3", "-EXIF:Artist", path).Trim();
        using var gpsReader=new ImageExifReader();
        var gpsBefore=gpsReader.Read(path);
        if (dateBefore != "2018:07:06 05:04:03" ||
            artistBefore != "Original Photographer")
            throw new Exception("EXIF metadata setup failed.");

        var pixelsBefore = PixelHash(path);
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM images LIMIT 1";
        var id = Convert.ToInt64(command.ExecuteScalar());
        var tags = new ImageTagRepository(db);
        tags.ChangeKeywords(id, "TemporaryTag", remove: false);
        tags.ChangeKeywords(id, "TemporaryTag", remove: true);

        var dateAfter = RunExifTool("-s3", "-EXIF:DateTimeOriginal", path).Trim();
        var artistAfter = RunExifTool("-s3", "-EXIF:Artist", path).Trim();
        var gpsAfter=gpsReader.Read(path);
        if (dateAfter != dateBefore || artistAfter != artistBefore ||
            gpsBefore.GpsLatitude!=gpsAfter.GpsLatitude||gpsBefore.GpsLongitude!=gpsAfter.GpsLongitude)
            throw new Exception("EXIF metadata or GPS was changed by adding or removing keywords.");
        if (!pixelsBefore.SequenceEqual(PixelHash(path)))
            throw new Exception("Decoded pixels changed during metadata editing.");
        if ((ImageTagRepository.ReadKeywords(path) ?? "").Contains("TemporaryTag"))
            throw new Exception("Removed keyword still exists in the original JPEG.");
    }

    private static void ExifCatalogRoundTrip()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Images, "gps-camera.jpg");
        WriteJpeg(path);
        RunExifTool("-overwrite_original",
            "-EXIF:Make=Sony",
            "-EXIF:Model=ILCE-7M4",
            "-EXIF:DateTimeOriginal=2024:07:06 05:04:03",
            "-EXIF:GPSLatitude=53.5", "-EXIF:GPSLatitudeRef=N",
            "-EXIF:GPSLongitude=10.25", "-EXIF:GPSLongitudeRef=E",
            "-EXIF:Artist=Test Photographer", path);
        var (db, root, scanner) = sandbox.Prepare();
        var result = scanner.Scan(root);
        if (result.Failed != 0 || result.Updated != 1)
            throw new Exception("Source with EXIF was not indexed successfully.");
        using var conn = db.OpenConnection();
        static (long Id, string Cache, string? Json, string? Make, string? Model,
            double? Lat, double? Lon) Read(Microsoft.Data.Sqlite.SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT i.id, i.thumbnail_path, x.exif_json, x.camera_make,
                    x.camera_model, x.gps_latitude, x.gps_longitude
                FROM images i LEFT JOIN image_exif x ON x.image_id = i.id
                WHERE i.file_name = 'gps-camera.jpg';
                """;
            using var row = cmd.ExecuteReader();
            if (!row.Read()) throw new Exception("Missing EXIF catalog image.");
            return (row.GetInt64(0), row.GetString(1),
                row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : row.GetString(3),
                row.IsDBNull(4) ? null : row.GetString(4),
                row.IsDBNull(5) ? null : row.GetDouble(5),
                row.IsDBNull(6) ? null : row.GetDouble(6));
        }
        var before = Read(conn);
        var browseIndex = new BrowseCacheRepository(db).GetIndex(384);
        var indexed = browseIndex.FirstOrDefault(image => image.ImageId == before.Id)
            ?? throw new Exception("Imported image not in thumbnail catalog.");
        if (!indexed.HasGps || indexed.HasTags || indexed.IsRaw ||
            indexed.FileName != "gps-camera.jpg")
            throw new Exception("Thumbnail labels/GPS flags disagree with EXIF catalog.");
        if (before.Make != "Sony" || before.Model != "ILCE-7M4" ||
            Math.Abs((before.Lat ?? 0) - 53.5) > 0.001 ||
            Math.Abs((before.Lon ?? 0) - 10.25) > 0.001 ||
            before.Json is null || !before.Json.Contains("Test Photographer") ||
            !before.Json.Contains("DateTimeOriginal"))
            throw new Exception($"Camera/GPS/full EXIF tags were not preserved: make={before.Make}, model={before.Model}, lat={before.Lat}, lon={before.Lon}, raw={before.Json}");
        // Simulate upgrading an old catalog: strip ONLY metadata, never cache.
        using (var remove = conn.CreateCommand())
        {
            remove.CommandText = "DELETE FROM image_exif WHERE image_id = $id;";
            remove.Parameters.AddWithValue("$id", before.Id);
            remove.ExecuteNonQuery();
        }
        result = scanner.Scan(root);
        var after = Read(conn);
        if (result.Updated != 0 || after.Id != before.Id ||
            after.Cache != before.Cache || after.Json is null ||
            after.Make != "Sony" || Math.Abs((after.Lat ?? 0) - 53.5) > 0.001)
            throw new Exception("Legacy EXIF backfill unexpectedly rebuilt thumbnails or changed identity.");
        using (var missing = conn.CreateCommand())
        {
            missing.CommandText = "SELECT COUNT(*) FROM image_exif WHERE image_id=$id;";
            missing.Parameters.AddWithValue("$id", before.Id);
            if (Convert.ToInt32(missing.ExecuteScalar()) != 1)
                throw new Exception("Backfill failed to create exactly one EXIF row.");
        }

        // Simulate the old ExifTool response mix-up: the gallery ID and
        // thumbnail are correct, but EXIF claims another original and its
        // indexed coordinates point to Fort Lauderdale rather than Hamburg.
        // The provenance audit must discover this row WITHOUT walking the
        // directory; the SAME scanner then restores real original metadata
        // without touching original bytes or thumbnail identity.
        var originalBytes = File.ReadAllBytes(path);
        using (var corrupt = conn.CreateCommand())
        {
            corrupt.CommandText = """
                UPDATE image_exif SET
                    exif_json=json_set(exif_json,'$.SourceFile',$wrong),
                    gps_latitude=26.12,gps_longitude=-80.14
                WHERE image_id=$id;
                """;
            corrupt.Parameters.AddWithValue("$wrong", @"C:\other-photo.jpg");
            corrupt.Parameters.AddWithValue("$id", before.Id);
            if (corrupt.ExecuteNonQuery() != 1)
                throw new Exception("Couldn't seed misassociated GPS source.");
        }
        var audit = new GpsSourceIntegrityAudit(db);
        if(audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource,CancellationToken.None))
            throw new Exception("Unrepaired EXIF source mismatch was acknowledged.");
        using var sharedReader=scanner.CreateExifReader();
        var bad = audit.ReadPage(root.Id, 0, 100);
        if (bad.MismatchedPaths.Count != 1 ||
            !string.Equals(bad.MismatchedPaths[0], path, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Catalog provenance audit missed a wrong GPS association.");
        result = scanner.ScanFile(root,path,sharedExifReader:sharedReader);
        var repaired = Read(conn);
        if (result.MetadataUpdated != 1 || repaired.Id != before.Id ||
            repaired.Cache != before.Cache ||
            Math.Abs((repaired.Lat ?? 0) - 53.5) > 0.001 ||
            Math.Abs((repaired.Lon ?? 0) - 10.25) > 0.001 ||
            audit.ReadPage(root.Id, 0, 100).MismatchedPaths.Count != 0 ||
            !File.ReadAllBytes(path).SequenceEqual(originalBytes))
            throw new Exception(
                "Targeted EXIF repair failed to restore original GPS without rebuilding the thumbnail or changing the file.");

        if(!audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource,CancellationToken.None)||
           audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource|AutomaticChangeOrigin.WatcherChanged,CancellationToken.None)||
           audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.Unknown,CancellationToken.None))
            throw new Exception("Satisfied historical repair was not distinguished from new/unknown observations.");
        using(var verify=conn.CreateCommand())
        {
            verify.CommandText="INSERT OR IGNORE INTO metadata_hash_verification(image_id) VALUES($id)";
            verify.Parameters.AddWithValue("$id",before.Id);verify.ExecuteNonQuery();
            if(audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource|AutomaticChangeOrigin.HashVerification,CancellationToken.None))
                throw new Exception("Pending hash verification was suppressed.");
            // Exact whole-source SHA proof must retire the marker without
            // creating a second thumbnail or reading metadata again.
            var confirmed=scanner.ScanFile(root,path,sharedExifReader:sharedReader);
            if(confirmed.Unchanged!=1||confirmed.Updated!=0||confirmed.MetadataUpdated!=0||
               Read(conn).Cache!=before.Cache)
                throw new Exception("Matching hash verification rebuilt an unchanged photo.");
            verify.CommandText="SELECT COUNT(*) FROM metadata_hash_verification WHERE image_id=$id";
            if(Convert.ToInt32(verify.ExecuteScalar())!=0)
                throw new Exception("Confirmed hash verification remained pending.");
        }
        var originalStamp=File.GetLastWriteTimeUtc(path);
        try
        {
            File.SetLastWriteTimeUtc(path,originalStamp.AddMinutes(2));
            if(audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource,CancellationToken.None))
                throw new Exception("A changed original was acknowledged as an already satisfied repair.");
        }
        finally{File.SetLastWriteTimeUtc(path,originalStamp);}

        if(!AutomaticChangeAdmission.IsMaintenanceOnly(AutomaticChangeOrigin.DecoderRetry|AutomaticChangeOrigin.HashVerification)||
            AutomaticChangeAdmission.IsMaintenanceOnly(AutomaticChangeOrigin.DecoderRetry|AutomaticChangeOrigin.WatcherChanged)||
            AutomaticChangeAdmission.IsMaintenanceOnly(AutomaticChangeOrigin.Unknown))
            throw new Exception("Historical repairs and genuine changes share an incorrect admission class.");
        using(var decoder=conn.CreateCommand())
        {
            decoder.Parameters.AddWithValue("$id",before.Id);
            try
            {
                decoder.CommandText="UPDATE images SET import_error='fixture',import_decoder_revision=0 WHERE id=$id";
                decoder.ExecuteNonQuery();
                if(audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.DecoderRetry,CancellationToken.None))
                    throw new Exception("An untried historical decoder error was suppressed.");
                decoder.CommandText="UPDATE images SET import_decoder_revision=1 WHERE id=$id";decoder.ExecuteNonQuery();
                if(!audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.DecoderRetry,CancellationToken.None)||
                    audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.DecoderRetry|AutomaticChangeOrigin.WatcherChanged,CancellationToken.None))
                    throw new Exception("A stale decoder receipt was not distinguished from new source work.");
            }
            finally
            {
                decoder.CommandText="UPDATE images SET import_error=NULL,import_decoder_revision=1 WHERE id=$id";
                decoder.ExecuteNonQuery();
            }
        }

        // A subtler corruption has a CORRECT SourceFile but foreign GPS
        // columns. The stored native EXIF JSON must expose the mismatch;
        // the targeted verifier then re-reads only this original.
        using (var corruptColumns = conn.CreateCommand())
        {
            corruptColumns.CommandText = """
                UPDATE image_exif SET gps_latitude=26.12,
                    gps_longitude=-80.14 WHERE image_id=$id;
                """;
            corruptColumns.Parameters.AddWithValue("$id", before.Id);
            corruptColumns.ExecuteNonQuery();
        }
        var wrongColumns = audit.ReadPage(root.Id, 0, 100);
        if (wrongColumns.MismatchedPaths.Count != 1||
            !wrongColumns.CoordinateMismatchedPaths.SequenceEqual(wrongColumns.MismatchedPaths)||
            bad.CoordinateMismatchedPaths.Count!=0)
            throw new Exception("Catalog audit did not distinguish coordinate mismatches from path discrepancies.");
        if(audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifCoordinates,CancellationToken.None))
            throw new Exception("Unrepaired GPS columns were acknowledged.");
        result = scanner.ScanFile(root,path,forceExifRefresh:true,sharedExifReader:sharedReader);
        repaired = Read(conn);
        if (result.MetadataUpdated != 1 ||
            Math.Abs((repaired.Lat ?? 0) - 53.5) > 0.001 ||
            Math.Abs((repaired.Lon ?? 0) - 10.25) > 0.001 ||
            audit.ReadPage(root.Id, 0, 100).MismatchedPaths.Count != 0 ||
            !File.ReadAllBytes(path).SequenceEqual(originalBytes))
            throw new Exception("Targeted GPS column repair damaged original or failed.");

        // Unknown legacy provenance is NOT proof of wrong coordinates:
        // quarantine it for investigation instead of overwriting native GPS.
        using (var legacy = conn.CreateCommand())
        {
            legacy.CommandText = """
                UPDATE image_exif SET
                    exif_json=json_remove(exif_json,'$.SourceFile')
                WHERE image_id=$id;
                """;
            legacy.Parameters.AddWithValue("$id", before.Id);
            legacy.ExecuteNonQuery();
        }
        var unknown = audit.ReadPage(root.Id, 0, 100);
        if (unknown.UnverifiedGpsRows != 1 || unknown.MismatchedPaths.Count != 0 ||
            audit.IsRepairSatisfied(root,path,AutomaticChangeOrigin.ExifSource,CancellationToken.None))
            throw new Exception("Legacy GPS without provenance was misclassified or prematurely acknowledged.");
        scanner.ScanFile(root, path, forceExifRefresh: true);
    }

    private static string RunExifTool(params string[] arguments)
    {
        var executable = Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            executable = Path.Combine(AppContext.BaseDirectory, "exiftool", "exiftool.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Verified ExifTool missing in catalog tests.", executable);
        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new IOException("ExifTool process could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ExifTool metadata preservation test timed out.");
        }
        var output = stdout.GetAwaiter().GetResult();
        var errors = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new IOException("ExifTool metadata preservation test failed: " + errors);
        return output;
    }

    private static byte[] PixelHash(string file)
    {
        using var stream = File.OpenRead(file);
        var decoder = BitmapDecoder.Create(stream,
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return SHA256.HashData(pixels);
    }

    private static void GalleryExplorerSelection()
    {
        var model = new GallerySelection();
        var visible = Enumerable.Range(0, 8).Select(i =>
            new BrowseThumbnailIndexEntry(i + 1, i < 5 ? 10 : 20,
                192, "test.pack", 0, 100, 96, 96)).ToArray();
        var selected = new HashSet<long>();
        model.ClickKnown(visible[1], System.Windows.Input.ModifierKeys.None, visible, selected);
        model.ClickKnown(visible[3], System.Windows.Input.ModifierKeys.Control, visible, selected);
        if (!GallerySelection.PreserveGroupUntilDragDecision(2,
                System.Windows.Input.ModifierKeys.None, selected) ||
            !GallerySelection.PreserveGroupUntilDragDecision(2,
                System.Windows.Input.ModifierKeys.Control, selected) ||
            GallerySelection.PreserveGroupUntilDragDecision(3,
                System.Windows.Input.ModifierKeys.None, selected))
            throw new Exception("Selected-photo CTRL drag collapsed selection before drag threshold.");
        if (!selected.SetEquals(new long[] { 2, 4 }))
            throw new Exception("Ctrl-click did not toggle the clicked image.");
        model.Click(5, System.Windows.Input.ModifierKeys.Shift, visible, selected);
        if (!selected.SetEquals(new long[] { 2, 3, 4, 5 }))
            throw new Exception("Shift did not select anchored contiguous range.");
        model.Click(3, System.Windows.Input.ModifierKeys.Control |
            System.Windows.Input.ModifierKeys.Shift, visible, selected);
        if (!selected.SetEquals(new long[] { 2, 3, 4, 5 }))
            throw new Exception("Ctrl+Shift removed photos from an existing selection.");
        model.Click(2, System.Windows.Input.ModifierKeys.None, visible, selected);
        model.Click(7, System.Windows.Input.ModifierKeys.Control, visible, selected);
        model.Click(4, System.Windows.Input.ModifierKeys.Control |
            System.Windows.Input.ModifierKeys.Shift, visible, selected);
        if (!selected.SetEquals(new long[] { 2, 3, 4, 7 }))
            throw new Exception("Ctrl+Shift did not add its range to the selection.");
        model.SelectFolder(20, visible, selected);
        if (!selected.SetEquals(new long[] { 6, 7, 8 }) || model.FocusedId != 6)
            throw new Exception("Ctrl+A selected images from an unrelated folder.");
        model.Click(3, System.Windows.Input.ModifierKeys.Shift, visible, selected);
        if (!selected.SetEquals(new long[] { 3, 4, 5, 6 }))
            throw new Exception("Shift range did not span adjacent visible photo folders.");
        model.Click(4, System.Windows.Input.ModifierKeys.None, visible, selected);
        var moved = model.MoveFocus(-1, true, visible, selected);
        if (moved != 3 || !selected.SetEquals(new long[] { 3, 4 }))
            throw new Exception("Shift-arrow did not extend selection by one photo.");
        model.Click(5, System.Windows.Input.ModifierKeys.None, visible, selected);
        moved = model.MoveFocus(1, false, visible, selected);
        if (moved != 6 || !selected.SetEquals(new long[] { 6 }))
            throw new Exception("Arrow navigation stopped at the next photo folder.");
        moved = model.MoveFocus(-1, true, visible, selected);
        if (moved != 5 || !selected.SetEquals(new long[] { 5, 6 }))
            throw new Exception("Shift-arrow failed across a photo folder boundary.");

        var withHidden = Enumerable.Range(0, 8).Select(i =>
            new BrowseThumbnailIndexEntry(i + 1,
                i < 3 ? 10 : i < 5 ? 20 : 30,
                192, "test.pack", 0, 100, 96, 96)).ToArray();
        var hidden = new HashSet<long> { 20 };
        model.Click(2, System.Windows.Input.ModifierKeys.None,
            withHidden, selected, hidden);
        model.Click(8, System.Windows.Input.ModifierKeys.Shift,
            withHidden, selected, hidden);
        if (!selected.SetEquals(new long[] { 2, 3, 6, 7, 8 }))
            throw new Exception("Shift range selected photos from collapsed folders.");
        model.Click(3, System.Windows.Input.ModifierKeys.None,
            withHidden, selected, hidden);
        moved = model.MoveFocus(1, false, withHidden, selected, hidden);
        if (moved != 6 || !selected.SetEquals(new long[] { 6 }))
            throw new Exception("Arrow navigation stopped in a collapsed photo folder.");
        model.SelectAll(visible.Take(2).ToArray(),selected,followScope:true);
        model.ReconcileScope(new long[]{1,2,3},selected);
        if(!model.FollowsScope||!selected.SetEquals(new long[]{1,2,3}))
            throw new Exception("Live select-all omitted a newly published photo.");
        model.ReconcileScope(Array.Empty<long>(),selected);
        model.ReconcileScope(new long[]{4,5},selected);
        if(!model.FollowsScope||!selected.SetEquals(new long[]{4,5}))
            throw new Exception("An empty intermediate projection lost live select-all.");
        model.ClickKnown(visible[3],System.Windows.Input.ModifierKeys.None,visible,selected);
        model.ReconcileScope(new long[]{4,5,6},selected);
        if(model.FollowsScope||!selected.SetEquals(new long[]{4}))
            throw new Exception("Explicit photo selection unexpectedly followed new photos.");
        model.Reset();model.RestoreScopeMode(true);
        model.ReconcileScope(new long[]{6,7},selected);
        if(!selected.SetEquals(new long[]{6,7}))
            throw new Exception("Restored live selection did not include new photos.");
        model.SelectAll(visible.Take(2).ToArray(),selected);
        model.ReconcileScope(new long[]{1,2,3},selected);
        if(model.FollowsScope||!selected.SetEquals(new long[]{1,2}))
            throw new Exception("Ordinary gallery selection changed its snapshot behavior.");
    }

    private static void GalleryAnchorSurvivesWidthChange()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 90)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                i < 45 ? 1 : 2, 192, "unused.pack", 0, 1, 180, 120))
            .ToArray();
        var folders = new[] {
            new PhotoFolderSummary(1, 1, @"C:\\a", @"C:\\a", "A", 45),
            new PhotoFolderSummary(2, 1, @"C:\\b", @"C:\\b", "B", 45)
        };
        var gallery = new BrowseGallerySurface();
        cache.SetIndex(index);
        gallery.SetData(index, folders, cache);
        gallery.Measure(new System.Windows.Size(1100, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1100, gallery.DesiredSize.Height));
        var before = gallery.CaptureImageAnchor(1100)
            ?? throw new Exception("Failed to capture anchor before width change.");
        gallery.SetViewport(1100, 600);
        gallery.Measure(new System.Windows.Size(720, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 720, gallery.DesiredSize.Height));
        var afterTop = gallery.GetImageAnchorOffset(before.ImageId, before.RelativeY)
            ?? throw new Exception("Image identity disappeared after sidebar resize.");
        // Changing the number of columns cannot preserve the exact *first*
        // image in each row. It must preserve visibility of the anchored image
        // within the new viewport and keep the same source folder.
        gallery.SetViewport(afterTop, 600);
        var visible = gallery.GetVisibleIndexRange()
            ?? throw new Exception("No visible gallery range after width change.");
        var anchoredIndex = Array.FindIndex(index, entry => entry.ImageId == before.ImageId);
        if (anchoredIndex < visible.First || anchoredIndex > visible.Last)
            throw new Exception("Sidebar resize scrolled the anchored photo outside the viewport.");
        var after = gallery.CaptureImageAnchor(afterTop)
            ?? throw new Exception("Failed to capture anchor after width change.");
        if (index[(int)after.ImageId - 1].PhotoFolderId !=
            index[(int)before.ImageId - 1].PhotoFolderId)
            throw new Exception("Sidebar layout changed the source folder.");
    }

    private static void ResizeThumbnailPreservesImageAnchor()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 180)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                i < 90 ? 7 : 8, 192, "not-loaded.pack", 0, 1,
                i % 3 == 0 ? 120 : 200, i % 3 == 0 ? 190 : 120))
            .ToArray();
        var folders = new[] {
            new PhotoFolderSummary(7, 1, @"C:\\photos\\A",
                @"C:\\photos\\A", "A", 90),
            new PhotoFolderSummary(8, 1, @"C:\\photos\\B",
                @"C:\\photos\\B", "B", 90)
        };
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, folders, cache);
        gallery.Measure(new System.Windows.Size(1090, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1090, gallery.DesiredSize.Height));

        var original = gallery.CaptureImageAnchor(2800)
            ?? throw new Exception("Cannot capture gallery position.");
        var originalIndex = Array.FindIndex(index, photo => photo.ImageId == original.ImageId);
        if (originalIndex < 0) throw new Exception("Original photo is missing.");

        foreach (var size in new[] { 125d, 320d, 170d, 280d, 180d })
        {
            gallery.SetThumbnailWidth(size);
            gallery.Measure(new System.Windows.Size(830, double.PositiveInfinity));
            gallery.Arrange(new System.Windows.Rect(0, 0, 830, gallery.DesiredSize.Height));
            var target = gallery.GetImageAnchorOffset(original.ImageId, original.RelativeY)
                ?? throw new Exception("Image anchor lost after thumbnail resizing.");
            gallery.SetViewport(Math.Max(0, target), 580);
            var range = gallery.GetVisibleIndexRange()
                ?? throw new Exception("Gallery has no thumbnails after reflow.");
            if (originalIndex < range.First || originalIndex > range.Last)
                throw new Exception($"Photo {original.ImageId} moved outside viewport at {size}px.");
        }
    }

    private static void SpacingPreviewRetainsImageAnchor()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 240)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                i < 120 ? 5 : 6, 192, "not-loaded.pack", 0, 1,
                i % 3 == 0 ? 120 : 200, i % 3 == 0 ? 190 : 120))
            .ToArray();
        var folders = new[] {
            new PhotoFolderSummary(5, 1, @"C:\\pictures\\A",
                @"C:\\pictures\\A", "A", 120),
            new PhotoFolderSummary(6, 1, @"C:\\pictures\\B",
                @"C:\\pictures\\B", "B", 120)
        };
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, folders, cache);
        gallery.Measure(new System.Windows.Size(970, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 970, gallery.DesiredSize.Height));
        var original = gallery.CaptureImageAnchor(2900)
            ?? throw new Exception("Cannot capture spacing dialog anchor.");
        var originalIndex = Array.FindIndex(index, image => image.ImageId == original.ImageId);
        if (originalIndex < 0) throw new Exception("Original photo missing.");

        gallery.BeginSpacingPreview();
        foreach (var spacing in new[] { 0d, 20d, 40d, 5d, 10d })
        {
            gallery.SetThumbnailSpacing(spacing);
            gallery.Measure(new System.Windows.Size(970, double.PositiveInfinity));
            gallery.Arrange(new System.Windows.Rect(0, 0, 970, gallery.DesiredSize.Height));
            var anchorTop = gallery.GetImageAnchorOffset(
                original.ImageId, original.RelativeY)
                ?? throw new Exception("Live spacing adjustment lost the current image.");
            gallery.SetViewport(Math.Max(0, anchorTop), 600);
            var range = gallery.GetVisibleIndexRange()
                ?? throw new Exception("Spacing preview left gallery empty.");
            if (originalIndex < range.First || originalIndex > range.Last)
                throw new Exception($"Spacing {spacing} replaced the anchored photo.");
        }

        gallery.SetThumbnailSpacing(160);
        gallery.Measure(new System.Windows.Size(970, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 970, gallery.DesiredSize.Height));
        if (Math.Abs((double)typeof(BrowseGallerySurface).GetField("_rowGap",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(gallery)! - 160) > 0.01)
            throw new Exception("Large spacing setting did not change vertical spacing.");

        var liveColumns=gallery.VisibleColumnCount;
        var liveHeight=gallery.DesiredSize.Height;
        gallery.EndSpacingPreview();
        gallery.Measure(new System.Windows.Size(970,double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0,0,970,gallery.DesiredSize.Height));
        if(gallery.VisibleColumnCount!=liveColumns||Math.Abs(gallery.DesiredSize.Height-liveHeight)>.01)
            throw new Exception("Spacing preview and final geometry diverge.");
        gallery.BeginSizePreview();
        gallery.SetThumbnailWidth(72);
        gallery.Measure(new System.Windows.Size(970,double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0,0,970,gallery.DesiredSize.Height));
        liveColumns=gallery.VisibleColumnCount;liveHeight=gallery.DesiredSize.Height;
        gallery.EndSizePreview();
        gallery.Measure(new System.Windows.Size(970,double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0,0,970,gallery.DesiredSize.Height));
        if(gallery.VisibleColumnCount!=liveColumns||Math.Abs(gallery.DesiredSize.Height-liveHeight)>.01)
            throw new Exception("Size preview and final geometry diverge.");
        gallery.SetThumbnailWidth(190);
        // No filename caption: the gap between uniform landscape photo rows
        // must be exactly the same as the chosen horizontal minimum.
        gallery.SetThumbnailAnnotations(false, true);
        gallery.SetThumbnailSpacing(25);
        gallery.Measure(new System.Windows.Size(970, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 970, gallery.DesiredSize.Height));
        var captionFreeSections = (System.Collections.IEnumerable)typeof(BrowseGallerySurface)
            .GetField("_sections", System.Reflection.BindingFlags.NonPublic |
                                   System.Reflection.BindingFlags.Instance)!
            .GetValue(gallery)!;
        var first = captionFreeSections.Cast<object>().First();
        var offsets = (double[])first.GetType().GetProperty("RowOffsets")!
            .GetValue(first)!;
        var photoHeights = (double[])first.GetType().GetProperty("RowImageHeights")!
            .GetValue(first)!;
        if (Math.Abs(offsets[1] - offsets[0] - photoHeights[0] - 25) > 0.05)
            throw new Exception("Row spacing without captions is not the configured spacing.");
        gallery.SetThumbnailSpacing(160);
        gallery.Measure(new System.Windows.Size(970, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 970, gallery.DesiredSize.Height));

        // The live slider's value is BOTH the row spacing and the actual
        // MINIMUM between consecutive image columns. Excess horizontal width
        // is distributed; it is never subtracted from the minimum.
        var flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance;
        var rows = (double)typeof(BrowseGallerySurface)
            .GetField("_rowGap", flags)!.GetValue(gallery)!;
        if (Math.Abs(rows - 160) > 0.01)
            throw new Exception("Vertical spacing does not match the slider.");
        var sections = (System.Collections.IEnumerable)typeof(BrowseGallerySurface)
            .GetField("_sections", flags)!.GetValue(gallery)!;
        var firstSection = sections.Cast<object>().First();
        var columns = (int)firstSection.GetType().GetProperty("ColumnCount")!
            .GetValue(firstSection)!;
        if (columns < 2)
            throw new Exception("Spacing regression cannot measure two columns.");
        var getLeft = typeof(BrowseGallerySurface)
            .GetMethod("ImageColumnLeft", flags)!;
        var left0 = (double)getLeft.Invoke(gallery, [firstSection, 0])!;
        var left1 = (double)getLeft.Invoke(gallery, [firstSection, 1])!;
        var horizontalGap = left1 - left0 - gallery.ThumbnailWidth;
        if (horizontalGap < 159.9)
            throw new Exception($"Horizontal minimum spacing lost: {horizontalGap:F1}px.");
        Console.WriteLine("PASS: Horizontal minimum and vertical spacing match slider.");

        var finalTop = gallery.GetImageAnchorOffset(original.ImageId, original.RelativeY)
            ?? throw new Exception("Ending preview lost the original image.");
        gallery.SetViewport(Math.Max(0, finalTop), 600);
        var finalRange = gallery.GetVisibleIndexRange()
            ?? throw new Exception("No images after spacing dialog closed.");
        if (originalIndex < finalRange.First || originalIndex > finalRange.Last)
            throw new Exception("Closing spacing dialog changed gallery image.");
    }

    private static void CollapsedFolderKeepsVisibleImage()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 240)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                20 + i / 80, 192, "not-loaded.pack", 0, 1, 200, 130))
            .ToArray();
        var folders = Enumerable.Range(0, 3)
            .Select(i => new PhotoFolderSummary(20 + i, 1,
                @"C:\\photos\\folder" + i, @"C:\\photos\\folder" + i,
                "Folder " + i, 80)).ToArray();
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, folders, cache);
        gallery.Measure(new System.Windows.Size(1050, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1050, gallery.DesiredSize.Height));

        var original = gallery.CaptureImageAnchor(gallery.GetFolderOffset(22)!.Value + 450)
            ?? throw new Exception("No original gallery anchor.");
        var selectedIndex = Array.FindIndex(index, item => item.ImageId == original.ImageId);
        if (selectedIndex < 0) throw new Exception("Anchored photo missing.");

        if (!gallery.SetHiddenFolders(new HashSet<long> { 21 }))
            throw new Exception("Hiding a visible section was not recognized.");
        gallery.Measure(new System.Windows.Size(1050, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1050, gallery.DesiredSize.Height));
        var afterCollapse = gallery.GetImageAnchorOffset(original.ImageId, original.RelativeY)
            ?? throw new Exception("Collapse lost image in unrelated folder.");
        gallery.SetViewport(Math.Max(0, afterCollapse), 600);
        var visible = gallery.GetVisibleIndexRange()
            ?? throw new Exception("Collapsed gallery has no visible images.");
        if (selectedIndex < visible.First || selectedIndex > visible.Last)
            throw new Exception("Collapse unexpectedly scrolled to a different photo.");

        if (gallery.SetHiddenFolders(new HashSet<long> { 21 }))
            throw new Exception("Identical hidden folder set triggered another reflow.");
        if (!gallery.SetHiddenFolders(new HashSet<long>()))
            throw new Exception("Reopening hidden folder was not recognized.");
        gallery.Measure(new System.Windows.Size(1050, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1050, gallery.DesiredSize.Height));
        if (gallery.GetImageAnchorOffset(original.ImageId, original.RelativeY) is null)
            throw new Exception("Image identity disappeared when folder was reopened.");
    }

    private static void SelectedFolderExpandsTreeAncestors()
    {
        var tree = new System.Windows.Controls.TreeView();
        var root = new System.Windows.Controls.TreeViewItem { Header = "Root" };
        var parent = new System.Windows.Controls.TreeViewItem { Header = "Parent" };
        var target = new System.Windows.Controls.TreeViewItem { Header = "Photo folder" };
        tree.Items.Add(root);
        root.Items.Add(parent);
        parent.Items.Add(target);
        root.IsExpanded = false;
        parent.IsExpanded = false;

        if (!FolderTreeNavigation.ExpandAncestors(target))
            throw new Exception("Navigation did not recognize collapsed ancestors.");
        if (!root.IsExpanded || !parent.IsExpanded)
            throw new Exception("Selected photo folder remains hidden in its tree.");
        if (FolderTreeNavigation.ExpandAncestors(target))
            throw new Exception("An already visible folder caused repeated tree mutations.");
    }

    private static void AsyncGalleryRefreshLatestWins()
    {
        var requests = new LatestViewRequest();
        var published = new List<string>();
        var oldReady = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var newReady = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        async Task PublishAfterAsync(long generation, string name,
            TaskCompletionSource<bool> ready)
        {
            await ready.Task;
            if (requests.IsCurrent(generation))
                published.Add(name);
        }

        var oldGeneration = requests.Begin();
        var oldWorker = PublishAfterAsync(oldGeneration, "obsolete index", oldReady);
        var newGeneration = requests.Begin();
        var newWorker = PublishAfterAsync(newGeneration, "current index", newReady);

        // Complete the NEW request first, then the OLD one.
        newReady.SetResult(true);
        newWorker.GetAwaiter().GetResult();
        oldReady.SetResult(true);
        oldWorker.GetAwaiter().GetResult();
        if (published.Count != 1 || published[0] != "current index")
            throw new Exception("Late gallery refresh rolled back a newer index.");

        requests.Invalidate();
        if (requests.IsCurrent(newGeneration))
            throw new Exception("Closed gallery accepted an old async refresh.");
    }

    private static void SidebarAsyncResultsRespectRequest()
    {
        var requests = new SidebarInfoRequestGate();
        var selected = new HashSet<long> { 101 };
        var initial = requests.Begin("Info", selected);
        if (!requests.IsCurrent(initial, "Info", selected))
            throw new Exception("A current Info request was unexpectedly rejected.");

        // Old load fails after a second photo has been selected. Its error
        // must never replace the multi-selection explanation.
        selected.Add(202);
        if (requests.IsCurrent(initial, "Info", selected))
            throw new Exception("Old read/error may overwrite multi-selection.");

        var multi=requests.Begin("Info",selected);
        if(!requests.IsCurrent(multi,"Info",selected))
            throw new Exception("Current multi-selection could not publish its Info result.");
        selected.Remove(101);selected.Add(303);
        if(requests.IsCurrent(multi,"Info",selected))
            throw new Exception("Equal-sized replacement selection accepted outdated Info.");
        selected.Clear();selected.Add(101);
        var newer = requests.Begin("Info", selected);
        if (requests.IsCurrent(initial, "Info", selected) ||
            !requests.IsCurrent(newer, "Info", selected))
            throw new Exception("Older request may overwrite a newer Info result.");

        var gps = requests.Begin("GPS", selected);
        if (requests.IsCurrent(newer, "GPS", selected) ||
            !requests.IsCurrent(gps, "GPS", selected))
            throw new Exception("Switching sidebar mode did not invalidate Info.");

        // Same mode and image after closing/reopening is also a new session.
        requests.Invalidate();
        if (requests.IsCurrent(gps, "GPS", selected))
            throw new Exception("Closed sidebar accepts an obsolete result.");
        var reopened = requests.Begin("GPS", selected);
        if (!requests.IsCurrent(reopened, "GPS", selected))
            throw new Exception("Reopened sidebar cannot display current result.");
    }

    private static void TagSearchRetainsOriginalNavigation()
    {
        var session = new GallerySearchNavigationSession();
        var original = new GallerySearchNavigationSession.Snapshot(
            (ImageId: 91L, RelativeY: -14d, SectionId: 7L), ActivePhotoFolderId: 7L,
            SelectedTreePath: @"C:\\pictures");
        session.Begin(original);
        // Changing the search phrase and clicking search results must not
        // rewrite the original folder focus or its return image position.
        session.Begin(new GallerySearchNavigationSession.Snapshot(
            (ImageId: 201L, RelativeY: 0d, SectionId: 9L), ActivePhotoFolderId: 9L,
            SelectedTreePath: @"C:\\pictures\\results"));
        if (!session.IsActive || session.End() != original || session.IsActive)
            throw new Exception("Search navigation discarded the original focus.");
        if (session.End() is not null)
            throw new Exception("The previous search state leaked into a new search.");

        // A selected parent may have no photo folder ID or image anchor.
        var parent = new GallerySearchNavigationSession.Snapshot(
            null, null, @"C:\\pictures\\parent");
        session.Begin(parent);
        if (session.End() != parent)
            throw new Exception("Parent folder selection without a photo ID was lost.");
    }

    private static void TagSearchGalleryRoundTrip()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 180)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                i < 90 ? 1 : 2, 192, "not-loaded.pack", 0, 1,
                160, 120)).ToArray();
        var folders = new[] {
            new PhotoFolderSummary(1, 1, @"C:\\photos\\one",
                @"C:\\photos\\one", "One", 90),
            new PhotoFolderSummary(2, 1, @"C:\\photos\\two",
                @"C:\\photos\\two", "Two", 90)
        };
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, folders, cache);
        var selected = new HashSet<long> { 34, 121 };
        gallery.SetSelection(selected);
        gallery.Measure(new System.Windows.Size(1040, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1040, gallery.DesiredSize.Height));

        var anchor = gallery.CaptureImageAnchor(2600)
            ?? throw new Exception("Gallery has no original scroll anchor.");
        var originalIndex = Array.FindIndex(index, image => image.ImageId == anchor.ImageId);
        if (originalIndex < 0) throw new Exception("Original image not found.");

        var session = new GallerySearchNavigationSession();
        session.Begin(new GallerySearchNavigationSession.Snapshot(
            anchor, 1L, @"C:\\photos"));
        var filtered = index.Where(image => image.ImageId >= 120 && image.ImageId <= 132)
            .ToArray();
        cache.SetIndex(filtered);
        gallery.SetData(filtered, folders, cache);
        gallery.SetSelection(selected);
        gallery.Measure(new System.Windows.Size(760, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 760, gallery.DesiredSize.Height));
        gallery.SetViewport(0, 600);
        if (!selected.SetEquals(new[] { 34L, 121L }))
            throw new Exception("Filtering changed the user's multiselection.");

        cache.SetIndex(index);
        gallery.SetData(index, folders, cache);
        gallery.Measure(new System.Windows.Size(760, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 760, gallery.DesiredSize.Height));
        var returned = session.End()
            ?? throw new Exception("Search return state missing.");
        var position = gallery.GetImageAnchorOffset(returned.ImageAnchor!.Value.ImageId,
            returned.ImageAnchor!.Value.RelativeY)
            ?? throw new Exception("Original image was not restored after search.");
        gallery.SetViewport(Math.Max(0, position), 600);
        var range = gallery.GetVisibleIndexRange()
            ?? throw new Exception("No visible thumbnails after search.");
        if (originalIndex < range.First || originalIndex > range.Last)
            throw new Exception("Gallery returned to wrong image after filter.");
        if (returned.ActivePhotoFolderId != 1L ||
            returned.SelectedTreePath != @"C:\\photos")
            throw new Exception("Search altered pre-existing folder focus.");
    }

    private static void HiddenGalleryGapStaysSparse()
    {
        using var cache = new BrowseThumbnailPageCache();
        var index = Enumerable.Range(0, 2020)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1,
                i < 10 ? 10 : i < 2010 ? 11 : 12,
                192, "missing-but-optional.pack", 0, 1, 190, 130))
            .ToArray();
        var folders = new[] {
            new PhotoFolderSummary(10, 1, @"C:\\gallery\\first",
                @"C:\\gallery\\first", "First", 10),
            new PhotoFolderSummary(11, 1, @"C:\\gallery\\hidden",
                @"C:\\gallery\\hidden", "Hidden", 2000),
            new PhotoFolderSummary(12, 1, @"C:\\gallery\\last",
                @"C:\\gallery\\last", "Last", 10)
        };
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, folders, cache);
        gallery.SetHiddenFolders(new HashSet<long> { 11 });
        gallery.Measure(new System.Windows.Size(1040, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1040, gallery.DesiredSize.Height));
        gallery.SetViewport(0, 2500);
        var ranges = gallery.GetVisibleIndexRanges();
        if (ranges.Count != 2 || ranges[0].First != 0 || ranges[0].Last != 9 ||
            ranges[1].First != 2010 || ranges[1].Last != 2019)
            throw new Exception("Visible cache intervals include collapsed image rows.");
        gallery.WarmVisibleAsync().GetAwaiter().GetResult();
    }

    private static void LargeGalleryLastImageReachable()
    {
        const int imageCount = 500_000;
        var index = Enumerable.Range(0, imageCount)
            .Select(i => new BrowseThumbnailIndexEntry(i + 1, 1, 192,
                "test-only.pack", 0, 1,
                i % 2 == 0 ? 180 : 120, i % 2 == 0 ? 120 : 180))
            .ToArray();
        var folder = new PhotoFolderSummary(1, 1, @"C:\\photos",
            @"C:\\photos", "Photos", imageCount);
        using var cache = new BrowseThumbnailPageCache();
        cache.SetIndex(index);
        var gallery = new BrowseGallerySurface();
        gallery.SetData(index, new[] { folder }, cache);
        gallery.Measure(new System.Windows.Size(1080, double.PositiveInfinity));
        gallery.Arrange(new System.Windows.Rect(0, 0, 1080, gallery.DesiredSize.Height));

        if (gallery.GetFolderOffset(1) is null)
            throw new Exception("Folder section disappeared from large layout.");
        var lastOffset = gallery.GetImageOffset(imageCount - 1)
            ?? throw new Exception("Last image has no scroll target.");
        // Match ScrollViewer's real bottom boundary: it cannot scroll
        // beyond total content height minus its viewport height.
        var scrollableBottom = Math.Max(0, gallery.DesiredSize.Height - 600);
        if (lastOffset > gallery.DesiredSize.Height)
            throw new Exception("Last image scroll target exceeds gallery extent.");
        gallery.SetViewport(scrollableBottom, 600);
        var visible = gallery.GetVisibleIndexRange()
            ?? throw new Exception("End of gallery has no visible images.");
        if (visible.Last != imageCount - 1)
            throw new Exception("Gallery does not expose the last catalog image.");
    }

    private static void MultiImageTagDraftStaysAcrossSelections()
    {
        var draft = new TagEditDraft();
        draft.Stage(new long[] { 10, 11 }, "Familie", remove: false);
        draft.Stage(new long[] { 12 }, "Reise", remove: false);
        draft.Stage(new long[] { 10 }, "Alt", remove: true);
        draft.Stage(new long[] { 12 }, "Reise", remove: true);
        draft.Stage(new long[] { 12 }, "Reise", remove: false);
        if (draft.ImageCount != 3 || draft.ChangeCount != 4)
            throw new Exception("Draft does not keep per-photo edits across selections.");
        var source = new Dictionary<long, HashSet<string>>
        {
            [10] = new(StringComparer.OrdinalIgnoreCase) { "Alt" },
            [11] = new(StringComparer.OrdinalIgnoreCase) { "Ort" },
            [12] = new(StringComparer.OrdinalIgnoreCase) { "Jahr" }
        };
        var selected = draft.ProjectCounts(new long[] { 10, 12 }, source);
        if (selected.GetValueOrDefault("Familie") != 1 ||
            selected.GetValueOrDefault("Reise") != 1 ||
            selected.ContainsKey("Alt") || selected.GetValueOrDefault("Jahr") != 1)
            throw new Exception("Draft projection over selectable photo IDs is incorrect.");
        var different = draft.ProjectCounts(new long[] { 11 }, source);
        if (different.GetValueOrDefault("Familie") != 1 ||
            different.GetValueOrDefault("Ort") != 1 ||
            different.ContainsKey("Reise"))
            throw new Exception("Draft applied another photo's tags to current selection.");
        var all = draft.Snapshot();
        if (all.Count != 3 || all[0].ImageId != 10 ||
            all[1].ImageId != 11 || all[2].ImageId != 12 ||
            all[2].Changes.Single().Remove)
            throw new Exception("Last staged operation did not win per photo.");
        draft.Clear();
        if (draft.HasChanges || draft.ImageCount != 0 ||
            draft.ChangeCount != 0 || draft.Snapshot().Count != 0)
            throw new Exception("Cancel did not discard the complete tag session.");
    }

    private static void PerImageTagBatchCommitsAtomically()
    {
        using var sandbox = new Sandbox();
        WriteJpeg(Path.Combine(sandbox.Images, "first.jpg"));
        WriteJpeg(Path.Combine(sandbox.Images, "second.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        long first;
        long second;
        using (var connection = db.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM images ORDER BY file_name;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new Exception("Missing first photo.");
            first = reader.GetInt64(0);
            if (!reader.Read()) throw new Exception("Missing second photo.");
            second = reader.GetInt64(0);
        }
        var repo = new ImageTagRepository(db);
        var edits = new (long ImageId, IReadOnlyList<(string Tag, bool Remove)> Edits)[]
        {
            (first, new (string Tag, bool Remove)[] { ("BatchAlpha", false) }),
            (second, new (string Tag, bool Remove)[] { ("BatchBeta", false) })
        };
        // An invalid second row must roll back the first image's changes.
        var broken = new (long ImageId, IReadOnlyList<(string Tag, bool Remove)> Edits)[]
        {
            edits[0],
            (second, new (string Tag, bool Remove)[] { ("  ", false) })
        };
        try
        {
            repo.QueueTagEdits(broken);
            throw new Exception("Invalid batch was unexpectedly accepted.");
        }
        catch (ArgumentException) { }
        if (repo.GetKeywords(first)?.Contains("BatchAlpha") == true ||
            repo.PendingEdits().Any(e => e.ImageId == first))
            throw new Exception("Per-image batch did not roll back atomically.");
        if (repo.QueueTagEdits(edits) != 2 ||
            !(repo.GetKeywords(first) ?? "").Contains("BatchAlpha") ||
            (repo.GetKeywords(first) ?? "").Contains("BatchBeta") ||
            !(repo.GetKeywords(second) ?? "").Contains("BatchBeta") ||
            (repo.GetKeywords(second) ?? "").Contains("BatchAlpha") ||
            repo.PendingEdits().Count != 2)
            throw new Exception("Per-image intent batch leaked tags across photos.");
    }

    private static void LanguageSwitchPreservesUserMetadata()
    {
        var before = UiLanguage.Current.Code;
        try
        {
            UiLanguage.Current.Select("en");
            if (UiLanguage.T("Datei") != "File" ||
                UiLanguage.T("Ordnerstatus-Legende") != "Folder status legend" ||
                UiLanguage.Format("{0:N0} Bilder", 2) != "2 images" ||
                UiLanguage.T("Urlaub") != "Urlaub" ||
                UiLanguage.T(@"C:\\Pictures\\Originals.jpg") !=
                    @"C:\\Pictures\\Originals.jpg" ||
                UiLanguage.Current.Code != "en")
                throw new Exception("English source catalog or fallback is inconsistent.");
            UiLanguage.Current.Select("de");
            if (UiLanguage.T("Datei") != "Datei" ||
                UiLanguage.T("Ordnerstatus-Legende") != "Ordnerstatus-Legende" ||
                UiLanguage.Current.Code != "de" ||
                UiLanguage.IsSupported("fr"))
                throw new Exception("German base catalog or language validation changed.");
        }
        finally { UiLanguage.Current.Select(before); }
    }

    private static void MultiTagAndSearchRequiresAllTags()
    {
        using var sandbox = new Sandbox();
        foreach (var name in new[] { "one.jpg", "two.jpg", "three.jpg", "four.jpg" })
            WriteJpeg(Path.Combine(sandbox.Images, name));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 4);
        long[] ids;
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM images ORDER BY file_name;";
            using var reader = command.ExecuteReader();
            var values = new List<long>();
            while (reader.Read()) values.Add(reader.GetInt64(0));
            ids = values.ToArray();
        }
        var tags = new ImageTagRepository(db);
        tags.ChangeKeywords(ids[0], "Summer Trip", remove: false);
        tags.ChangeKeywords(ids[0], "Paris", remove: false);
        tags.ChangeKeywords(ids[1], "Summer Trip", remove: false);
        tags.ChangeKeywords(ids[2], "Paris", remove: false);
        tags.ChangeKeywords(ids[3], "Summer Paris", remove: false);
        if (!tags.SearchImageIds("summer, paris").SetEquals(new[] { ids[0] }) ||
            !tags.SearchImageIds("PAR; SUM").SetEquals(new[] { ids[0] }) ||
            !tags.SearchImageIds(" Summer , ; Paris; ").SetEquals(new[] { ids[0] }) ||
            !tags.SearchImageIds("Summer Trip; Paris").SetEquals(new[] { ids[0] }))
            throw new Exception("Delimited Tag queries did not AND distinct stored tags.");
        if (!tags.SearchImageIds("Summer").SetEquals(
            new[] { ids[0], ids[1], ids[3] }))
            throw new Exception("Existing single-Tag prefix search was changed.");
        if (tags.SearchImageIds("Summer; Nice").Count != 0)
            throw new Exception("Tag AND query accepted a missing required Tag.");
        tags.ChangeKeywords(ids[0], "Jan Schäfer", remove: false);
        tags.ChangeKeywords(ids[1], "Jannis Schäfer", remove: false);
        tags.ChangeKeywords(ids[2], "Jan", remove: false);
        tags.ChangeKeywords(ids[2], "Schäfer", remove: false);
        tags.ChangeKeywords(ids[3], "Schäfer Jan", remove: false);
        if (!tags.SearchImageIds("jan schäfer").SetEquals(new[] { ids[0] }) ||
            !tags.SearchImageIds("annis schä").SetEquals(new[] { ids[1] }) ||
            !tags.SearchImageIds("Schäfer").SetEquals(ids) ||
            !tags.SearchImageIds("Jan; Schäfer").SetEquals(new[] { ids[2] }) ||
            !tags.SearchImageIds("ummer Tr").SetEquals(new[] { ids[0],ids[1] }))
            throw new Exception("Literal tag substring search lost matches or accepted unrelated words.");
        tags.ChangeKeywords(ids[0], "Jürgen Schäfer", remove: false);
        tags.ChangeKeywords(ids[1], "Jens-Jürgen Schäfer", remove: false);
        tags.ChangeKeywords(ids[2], "Jürgen Schäfer", remove: false);
        tags.ChangeKeywords(ids[2], "Jens-Jürgen Schäfer", remove: false);
        if (!tags.SearchImageIds("Jürgen Schäfer").SetEquals(new[] { ids[0],ids[1],ids[2] }) ||
            !tags.SearchImageIds("\"Jürgen Schäfer\"").SetEquals(new[] { ids[0],ids[2] }) ||
            !tags.SearchImageIds("\"JENS-JÜRGEN SCHÄFER\"").SetEquals(new[] { ids[1],ids[2] }) ||
            !tags.SearchImageIds("\"Jürgen Schäfer\"; Summer").SetEquals(new[] { ids[0] }) ||
            !tags.SearchImageIds("\"Jürgen Schäfer\", \"Jens-Jürgen Schäfer\"").SetEquals(new[] { ids[2] }) ||
            !tags.SearchImageIds("\"Jürgen Schäfer\", \"JÜRGEN SCHÄFER\"").SetEquals(new[] { ids[0],ids[2] }) ||
            tags.SearchImageIds("\"Jürgen Schäfer").Count != 0 ||
            tags.SearchImageIds("\"Jürgen Schäfer\" extra").Count != 0)
            throw new Exception("Quoted tag search did not preserve complete keyword identity.");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            tags.SearchImageIdsCancelable("Jan",canceled.Token);
            throw new Exception("Canceled tag search continued.");
        }
        catch(OperationCanceledException) { }
    }

    private static void MultiImageTagSearchStaysConsistent()
    {
        using var sandbox = new Sandbox();
        foreach (var name in new[] { "one.jpg", "two.jpg", "three.jpg" })
            WriteJpeg(Path.Combine(sandbox.Images, name));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 3);
        var ids = new List<long>();
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM images ORDER BY file_name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) ids.Add(reader.GetInt64(0));
        }
        var tags = new ImageTagRepository(db);
        foreach (var id in ids.Take(2))
            tags.ChangeKeywords(id, "PCasaSelected", remove: false);
        if (tags.SearchImageIds("PCasaSelected").Count != 2)
            throw new Exception("Tag search omitted a tagged image from the selection.");
        tags.ChangeKeywords(ids[0], "PCasaSelected", remove: true);
        scanner.Scan(root);
        Require(db, 3);
        if (!tags.SearchImageIds("PCasaSelected").SetEquals(new[] { ids[1] }))
            throw new Exception("Tag search was stale after selective removal and rescan.");
    }

    private static void FolderRemovalDefersPhysicalCleanup()
    {
        using var sandbox = new Sandbox();
        var otherFolder = Path.Combine(
            Path.GetDirectoryName(sandbox.Images)!, "OtherImages");
        Directory.CreateDirectory(otherFolder);
        var originalA = Path.Combine(sandbox.Images, "remove.jpg");
        var originalB = Path.Combine(otherFolder, "keep.jpg");
        WriteJpeg(originalA);
        WriteJpeg(originalB);

        var (db, root, scanner) = sandbox.Prepare();
        var repository = new FolderRepository(db);
        repository.Add(otherFolder);
        var other = repository.GetAll().Single(f =>
            string.Equals(f.LocalPath, otherFolder, StringComparison.OrdinalIgnoreCase));
        scanner.Scan(root);
        scanner.Scan(other);
        Require(db, 2);

        // Both images have already passed through the full import pipeline,
        // including the catalog's foreign-key relationships.
        var privateCacheBase = Path.Combine(
            Path.GetDirectoryName(sandbox.Images)!, "IsolatedCleanupCache");
        var privateThumbs = Path.Combine(privateCacheBase, "thumbnails");
        var privatePacks = Path.Combine(privateCacheBase, "browse-cache");
        Directory.CreateDirectory(privateThumbs);
        Directory.CreateDirectory(privatePacks);
        var liveThumb = Path.Combine(privateThumbs, "live.jpg");
        var orphanThumb = Path.Combine(privateThumbs, "orphan.jpg");
        var orphanPack = Path.Combine(privatePacks, "orphan.pack");
        File.WriteAllBytes(liveThumb, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(orphanThumb, new byte[] { 4, 5 });
        // Fresh orphan files can still belong to an in-flight encoder.
        File.SetLastWriteTimeUtc(orphanThumb, DateTime.UtcNow.AddHours(-1));
        File.WriteAllBytes(orphanPack, new byte[] { 6, 7, 8 });

        using (var connection = db.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                "UPDATE images SET thumbnail_path = $path WHERE folder_id = $id;";
            cmd.Parameters.AddWithValue("$path", liveThumb);
            cmd.Parameters.AddWithValue("$id", other.Id);
            if (cmd.ExecuteNonQuery() != 1)
                throw new Exception("Surviving image thumbnail was not prepared.");
        }

        var removedStatus = new List<string>();
        repository.Remove(root.Id, new SynchronousProgress<string>(removedStatus.Add));
        Require(db, 1);
        if (repository.GetAll().Count != 1 ||
            repository.GetAll()[0].Id != other.Id)
            throw new Exception("Folder detachment removed another monitored root.");
        if (!File.Exists(originalA) || !File.Exists(originalB))
            throw new Exception("Removing a folder deleted original image files.");
        if (!File.Exists(orphanThumb) || !File.Exists(orphanPack))
            throw new Exception("User-facing removal performed slow physical cleanup.");
        if (removedStatus.Count == 0)
            throw new Exception("Removal did not report its progress.");

        var maintenance = new CatalogRemovalService(db, privateCacheBase);
        // A fresh service represents restarting PCasa after the root was removed.
        if (!maintenance.HasPendingMaintenance())
            throw new Exception("Deferred cache cleanup was not saved to SQLite.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            maintenance.RunPendingMaintenance(cancelled.Token);
            throw new Exception("Cancelled maintenance was not interrupted.");
        }
        catch (OperationCanceledException) { }
        if (!maintenance.HasPendingMaintenance())
            throw new Exception("Interrupted cleanup lost its durable pending state.");

        if (!maintenance.RunPendingMaintenance())
            throw new Exception("Cleanup did not report its committed cache update.");
        if (maintenance.HasPendingMaintenance())
            throw new Exception("Finished cleanup still has a pending marker.");
        if (File.Exists(orphanThumb) || File.Exists(orphanPack))
            throw new Exception("Deferred cleanup left orphaned cache objects.");
        if (!File.Exists(liveThumb))
            throw new Exception("Deferred cleanup deleted a referenced thumbnail.");
        Require(db, 1);
        if (maintenance.RunPendingMaintenance())
            throw new Exception("Repeated maintenance fabricated new cache changes.");
        Require(db, 1);
    }

    private static void ConcurrentExclusionScan()
    {
        using var sandbox = new Sandbox();
        var child = Path.Combine(sandbox.Images, "Exclude");
        Directory.CreateDirectory(child);
        var removedPaths = Enumerable.Range(1, 8).Select(i =>
            Path.Combine(child, "photo" + i + ".jpg")).ToArray();
        foreach (var file in removedPaths) WriteJpeg(file);
        WriteJpeg(Path.Combine(sandbox.Images, "keep.jpg"));
        var (db, root, scanner) = sandbox.Prepare();
        scanner.Scan(root);
        Require(db, 9);
        var service = new FolderExclusionService(new FolderRepository(db), db,
            ExclusionTestScheduler.Value);
        var concurrentScan = Task.Run(() => scanner.Scan(root));
        var exclusion = service.ChangeAsync(root.Id, child, true);
        try { Task.WhenAll(concurrentScan, exclusion).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { /* Old scan was invalidated. */ }
        Require(db, 1);
        foreach (var file in removedPaths)
            if (!File.Exists(file))
                throw new Exception("Catalog-only removal deleted an original photo.");
        scanner.Scan(root);
        Require(db, 1);
    }

    private static void FolderStatusDistinguishesVerifiedAndRunning()
    {
        using var sandbox = new Sandbox();
        var root = sandbox.Images;
        var checkedChild = Path.Combine(root, "Checked");
        var anotherChild = Path.Combine(root, "Unvisited");
        var nested = Path.Combine(checkedChild, "Nested");
        var tracker = new FolderScanStatusTracker();

        tracker.Set(checkedChild, "Ready");
        if (tracker.Get(root)?.Code == "Ready" ||
            tracker.Get(anotherChild)?.Code is "Ready" or "Working")
            throw new Exception(
                "Checking one photo directory falsely verified its parent/siblings.");

        // A root scan is ONE active scheduler worker, not 1000 parallel
        // child workers. Descendants are pending rather than spinning.
        tracker.Set(root, "Working", recursive: true);
        if (tracker.Get(root)?.Code != "Working" ||
            tracker.Get(anotherChild)?.Code != "Pending" ||
            tracker.Get(checkedChild)?.Code != "Ready" ||
            tracker.Get(nested)?.Code != "Pending")
            throw new Exception(
                "The current root scan incorrectly marked all descendants Working.");

        tracker.Set(anotherChild, "Working");
        if (tracker.Get(anotherChild)?.Code != "Working" ||
            tracker.Get(checkedChild)?.Code != "Ready")
            throw new Exception("Sibling active scan contaminated other folder indicators.");

        tracker.Set(anotherChild, "Ready");
        tracker.Set(root, "Ready", recursive: true);
        if (tracker.Get(root)?.Code != "Ready" ||
            tracker.Get(nested)?.Code != "Ready")
            throw new Exception("Verified recursive scan did not produce green checks.");

        tracker.Set(root, "Working", recursive: true);
        if (tracker.Get(nested)?.Code != "Ready")
            throw new Exception("Fresh scan erased existing verified descendant evidence.");
        tracker.Set(root, "Pending", recursive: true);
        if (tracker.Get(nested)?.Code != "Pending")
            throw new Exception("Queued recursive scan left an old green confirmation.");

        var seeded = new FolderScanStatusTracker();
        seeded.SeedCompletedInitialImport(root);
        if (seeded.Get(root)?.Code != "Ready" ||
            seeded.Get(nested)?.Code != "Ready" ||
            seeded.Get(root)?.UpdatedUtc != DateTime.MinValue)
            throw new Exception("Durably completed first import was not restored on restart.");
        seeded.Set(anotherChild, "Failed");
        if (seeded.Get(root)?.Code != "Failed" ||
            seeded.Get(checkedChild)?.Code != "Ready")
            throw new Exception("Real child failure was hidden by a successful parent baseline.");
        seeded.Forget(root);
        if (seeded.Get(root) is not null || seeded.Get(nested) is not null)
            throw new Exception("Removed root retained stale status data.");
    }

    private static void RecursiveScanResolvesOldFolderErrors()
    {
        using var sandbox = new Sandbox();
        var tracker = new FolderScanStatusTracker();
        var root = sandbox.Images;
        var child = Path.Combine(root, "Nested");
        var unrelated = root + "-Unrelated";

        tracker.Set(child, "Failed");
        tracker.Set(unrelated, "Failed");
        if (tracker.Get(root)?.Code != "Failed")
            throw new Exception("Nested failure was not reflected in parent status.");

        tracker.Set(root, "Working", recursive: true);
        tracker.Set(root, "Ready", recursive: true);
        if (tracker.Get(root)?.Code != "Ready" ||
            tracker.Get(child)?.Code != "Ready")
            throw new Exception("Successful recursive rescan left a stale warning.");
        if (tracker.Get(unrelated)?.Code != "Failed")
            throw new Exception("Scan cleared failures outside the inspected subtree.");

        tracker.Set(child, "Failed");
        tracker.Set(root, "Working", recursive: false);
        tracker.Set(root, "Ready", recursive: false);
        if (tracker.Get(root)?.Code != "Failed")
            throw new Exception("Shallow scan hid an uninspected child failure.");

        tracker.Forget(child);
        if (tracker.Get(root)?.Code != "Ready")
            throw new Exception("Forgotten subtree left a stale aggregate failure.");
    }

    private static void PendingScanWorkSurvivesCompletion()
    {
        using var sandbox = new Sandbox();
        var tracker = new FolderScanStatusTracker();
        var root = sandbox.Images;
        var child = Path.Combine(root, "NewWork");

        tracker.Set(root, "Pending", recursive: true);
        tracker.Set(root, "Working", recursive: true);
        tracker.Set(child, "Pending", recursive: false);
        tracker.Set(root, "Ready", recursive: true);
        if (tracker.Get(child)?.Code != "Pending" ||
            tracker.Get(root)?.Code != "Pending")
            throw new Exception("Successful parent scan discarded a new child request.");

        tracker.Set(child, "Ready", recursive: false);
        if (tracker.Get(root)?.Code != "Ready")
            throw new Exception("Completed child update left parent pending.");

        tracker.Set(root, "Working", recursive: true);
        tracker.Set(root, "Pending", recursive: true);
        tracker.Set(root, "Ready", recursive: true);
        if (tracker.Get(root)?.Code != "Pending")
            throw new Exception("New request for the currently scanned folder was lost.");

        tracker.Set(root, "Working", recursive: true);
        tracker.Set(root, "Ready", recursive: true);
        if (tracker.Get(root)?.Code != "Ready")
            throw new Exception("Replayed update never returned to Ready.");

        // A shallow scan can receive a new recursive request while running.
        // Its completion must leave the new subtree request visible.
        tracker.Set(root, "Working", recursive: false);
        tracker.Set(root, "Pending", recursive: true);
        tracker.Set(root, "Ready", recursive: false);
        if (tracker.Get(child)?.Code != "Pending")
            throw new Exception("Queued recursive scan lost its subtree scope.");
    }

    private static void Require(LocalDatabase database, int count)
    {
        var actual = new ImageCatalogRepository(database).CountAll();
        if (actual != count)
            throw new Exception($"Expected {count} catalog images, found {actual}.");
    }

    private static void WriteJpeg(string path)
    {
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 75; pixels[i + 1] = 125;
            pixels[i + 2] = 180; pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(64, 64, 96, 96,
            PixelFormats.Bgr32, null, pixels, 64 * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private sealed class GatedObservedPaths : IReadOnlySet<string>
    {
        private readonly HashSet<string> _paths;
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;

        public GatedObservedPaths(IEnumerable<string> paths,
            ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            _paths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            _entered = entered;
            _release = release;
        }

        public int Count => _paths.Count;
        public bool Contains(string item) => _paths.Contains(item);
        public bool IsProperSubsetOf(IEnumerable<string> other) => _paths.IsProperSubsetOf(other);
        public bool IsProperSupersetOf(IEnumerable<string> other) => _paths.IsProperSupersetOf(other);
        public bool IsSubsetOf(IEnumerable<string> other) => _paths.IsSubsetOf(other);
        public bool IsSupersetOf(IEnumerable<string> other) => _paths.IsSupersetOf(other);
        public bool Overlaps(IEnumerable<string> other) => _paths.Overlaps(other);
        public bool SetEquals(IEnumerable<string> other) => _paths.SetEquals(other);

        public IEnumerator<string> GetEnumerator()
        {
            _entered.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Reconciliation gate was never released.");
            return _paths.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => GetEnumerator();
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(),
            "PCasa-CatalogTests-" + Guid.NewGuid().ToString("N"));
        public string Images => Path.Combine(_root, "Images");

        public Sandbox() => Directory.CreateDirectory(Images);

        public (LocalDatabase Database, PCasa.App.Models.MonitoredFolder Root, FolderScanner Scanner) Prepare()
        {
            var db = new LocalDatabase(Path.Combine(_root, "test.db"));
            db.Initialize();
            var folders = new FolderRepository(db);
            folders.Add(Images);
            var root = folders.GetAll().Single();
            return (db, root,
                new FolderScanner(new ImageCatalogRepository(db), new ThumbnailCache(), folders,
                    new BrowseThumbnailProfileRepository(db)));
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
    private static void GpsGeographicClustersPreserveIdentity()
    {
        var nearby = Enumerable.Range(0, 70).Select(i =>
            new GpsPhotoPosition(1000 + i, 28.415 + i * 0.000003,
                -16.568 + i * 0.000002)).ToArray();
        var world = new List<GpsPhotoPosition>(nearby)
        {
            new(1, 53.5, 10),
            new(2, 53.50001, 10.00001),
            new(3, 26, -80),
            new(4, -29, 135),
            new(5, 10, 179.999),
            new(6, 10, -179.999)
        };
        var wide = GpsGeographicClusterer.Cluster(world, 2);
        if (wide.Sum(g => g.Count) != world.Count ||
            wide.SelectMany(g => g.ImageIds).Order().Distinct().Count() != world.Count)
            throw new Exception("Clusters lost or duplicated original photo IDs.");
        if (!wide.Any(g => g.ImageIds.Contains(5) && g.ImageIds.Contains(6)))
            throw new Exception("Geographic cluster failed across the antimeridian.");
        if (!wide.Any(g => g.ImageIds.Contains(1) && g.ImageIds.Contains(2)))
            throw new Exception("Nearby GPS locations were not clustered.");
        var close = GpsGeographicClusterer.Cluster(world, 20);
        if (close.Count <= wide.Count ||
            close.Sum(g => g.Count) != world.Count)
            throw new Exception("Higher map zoom must split clusters without losing photos.");
        var reverse = GpsGeographicClusterer.Cluster(world.AsEnumerable().Reverse().ToArray(), 2);
        if (!wide.Select(g => string.Join(",", g.ImageIds.Order())).Order()
            .SequenceEqual(reverse.Select(g => string.Join(",", g.ImageIds.Order())).Order()))
            throw new Exception("GPS clustering changed when the selected-image order changed.");
        var inTenerife = wide.Single(g => g.ImageIds.Contains(1000));
        if (inTenerife.Count < 70 ||
            Math.Abs(inTenerife.Latitude - 28.415) > 0.02 ||
            Math.Abs(inTenerife.Longitude + 16.568) > 0.02)
            throw new Exception("Geographic center or cluster photo count is incorrect.");
        var invalid = GpsGeographicClusterer.Cluster(
            [new GpsPhotoPosition(1, 95, 0), new GpsPhotoPosition(2, 0, 181)], 2);
        if (invalid.Count != 0)
            throw new Exception("Invalid GPS coordinates must not create visible map markers.");
        // A real-volume worldwide selection must remain responsive without
        // depending on MapLibre's separate GeoJSON worker.
        var many = Enumerable.Range(0, 7200).Select(i =>
        {
            var n = i % 1440;
            return new GpsPhotoPosition(20000 + i,
                (i / 1440) switch
                {
                    0 => 50 + n % 60 * 0.031,
                    1 => 38 + n % 60 * 0.031,
                    2 => -28 + n % 60 * 0.031,
                    3 => -15 + n % 60 * 0.031,
                    _ => 15 + n % 60 * 0.031
                },
                (i / 1440) switch
                {
                    0 => 10 + n / 60 * 0.034,
                    1 => -120 + n / 60 * 0.034,
                    2 => 135 + n / 60 * 0.034,
                    3 => -65 + n / 60 * 0.034,
                    _ => 100 + n / 60 * 0.034
                });
        }).ToArray();
        var result = GpsGeographicClusterer.Cluster(many, 2);
        if (result.Count < 5 || result.Count >= many.Length ||
            result.Sum(g => g.Count) != 7200)
            throw new Exception("World-scale grouping dropped photographs or failed.");
    }

    private static void VideoCatalogAndPreviewSmoke()
    {
        var internalStage=".pcasa-metadata-"+Guid.NewGuid().ToString("N")+".jpg";
        if(FolderScanner.IsSupportedImagePath(internalStage)||
           !FolderScanner.IsSupportedImagePath(".pcasa-metadata-family.jpg"))
            throw new Exception("Metadata staging must be excluded without hiding ordinary images.");
        foreach (var extension in new[] {
            ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".mpg",
            ".mpeg", ".m2v", ".mts", ".m2ts", ".3gp", ".3g2", ".webm"
        })
        {
            if (!VideoFormats.IsVideo("movie" + extension) ||
                !FolderScanner.IsSupportedImagePath("movie" + extension))
                throw new Exception("Video extension missing from catalog: " + extension);
        }
        if (VideoFormats.IsVideo("photo.jpg") || VideoFormats.IsVideo("photo.png"))
            throw new Exception("Still images were misclassified as videos.");

        var directory = Path.Combine(Path.GetTempPath(),
            "PCasa-video-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var original = Path.Combine(directory, "test.mp4");
        try
        {
            // Deliberately invalid content: unknown codecs must still produce
            // a placeholder and retain the file in the catalog.
            File.WriteAllBytes(original, new byte[] { 0, 0, 0, 8, 0x66, 0x74, 0x79, 0x70 });
            var bytes = File.ReadAllBytes(original);
            var stamp = File.GetLastWriteTimeUtc(original);
            var rejectedVideoWrite = false;
            try { ExifToolKeywordWriter.Write(original, ["PCasa-test"]); }
            catch (NotSupportedException) { rejectedVideoWrite = true; }
            if (!rejectedVideoWrite)
                throw new Exception("Video keyword edits must be refused.");
            var preview = VideoThumbnailSource.Resolve(original);
            if (!File.Exists(preview) || !preview.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                throw new Exception("No local JPEG preview for unsupported video.");
            if (Path.GetDirectoryName(preview)!.Equals(directory, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Video preview is a forbidden original-directory sidecar.");
            var resolved = VideoThumbnailSource.Resolve(original);
            if (!string.Equals(preview, resolved, StringComparison.OrdinalIgnoreCase))
                throw new Exception("Unchanged videos must reuse the same cached preview.");

            // An explicit Refresh Thumbnail must regenerate a cached
            // placeholder even when size/timestamp have not changed.
            // Corrupt the local preview (not the video) to prove that the
            // forced call replaces it with a decodable JPEG.
            File.WriteAllBytes(preview, [1, 2, 3]);
            var forced = VideoThumbnailSource.Resolve(original,
                forceRefresh: true);
            if (!string.Equals(preview, forced, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(forced).Length <= 3)
                throw new Exception(
                    "Manual Refresh Thumbnail left the stale placeholder untouched.");
            using (var stream = File.OpenRead(preview))
            {
                var decoder = new JpegBitmapDecoder(stream,
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count != 1 || decoder.Frames[0].PixelWidth < 16)
                    throw new Exception("Invalid cached video preview.");
            }
            if (!File.ReadAllBytes(original).SequenceEqual(bytes) ||
                File.GetLastWriteTimeUtc(original) != stamp ||
                Directory.GetFiles(directory).Length != 1)
                throw new Exception("Video original or its directory was modified.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }


}


