# Alpha.280 – Quellstellenindex zur Stufe-1-Nachinventur

Referenz: a568eea2e60e9f857de98e850c5e45551c734f37. Siehe [Prüfbericht](stage1-alpha280-inventory.md).
Die Zeilen sind syntaktische Referenzen, kein Beweis der Laufzeitreihenfolge. SQL-Literale können DDL, TEMP, Hilfstexte oder mehrere Anweisungen enthalten. Überladungen und lokale Funktionen sind unter der umgebenden Methode gruppiert.

## Transaktionsbesitzer

| Datei / Methode | BeginTransaction | Zulassung / Kontext |
| --- | --- | --- |
| [`BrowseCacheRepository.cs.GetGalleryProjectionCore`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L135) | 135 (deferred) | Lesesnapshot |
| [`BrowseCacheRepository.cs.EnsureTransaction`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L705) | 705 | Gate-Aufruf in Methode: 704 |
| [`BrowseThumbnailProfileRepository.cs.Save`](../src/PCasa.App/Data/BrowseThumbnailProfileRepository.cs#L42) | 42 | Gate-Aufruf in Methode: 40 |
| [`FolderManagerSelectionService.cs.Apply`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L181) | 181 | Gate-Aufruf in Methode: 179 |
| [`FolderManagerSelectionService.cs.ChangeExclusion`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L549) | 549 | Gate-Aufruf in Methode: 547 |
| [`FolderManagerSelectionService.cs.ReconcilePersistedExclusions`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L617) | 617 | Gate-Aufruf in Methode: 615 |
| [`FolderRepository.cs.PruneMissingCreatedDirectories`](../src/PCasa.App/Data/FolderRepository.cs#L145) | 145 | Gate-Aufruf in Methode: 143 |
| [`FolderRepository.cs.Add`](../src/PCasa.App/Data/FolderRepository.cs#L178) | 178 | Gate-Aufruf in Methode: 176 |
| [`FolderRepository.cs.MovePendingFirstImport`](../src/PCasa.App/Data/FolderRepository.cs#L459) | 459 | Gate-Aufruf in Methode: 457 |
| [`FolderRepository.cs.CompleteRootCheck`](../src/PCasa.App/Data/FolderRepository.cs#L644) | 644 | Gate-Aufruf in Methode: 642 |
| [`FolderRepository.cs.MoveRootReview`](../src/PCasa.App/Data/FolderRepository.cs#L750) | 750 | Gate-Aufruf in Methode: 748 |
| [`FolderRepository.cs.DeleteAutomaticDirectoryInventory`](../src/PCasa.App/Data/FolderRepository.cs#L969) | 969 | Gate-Aufruf in Methode: 967 |
| [`FolderRepository.cs.RetireAbsentDirectoryChange`](../src/PCasa.App/Data/FolderRepository.cs#L999) | 999 | Gate-Aufruf in Methode: 998 |
| [`FolderRepository.cs.AcceptAutomaticChange`](../src/PCasa.App/Data/FolderRepository.cs#L1031) | 1031 | Gate-Aufruf in Methode: 1029 |
| [`FolderRepository.cs.TryAcceptWatcherChange`](../src/PCasa.App/Data/FolderRepository.cs#L1045) | 1045 | Gate-Aufruf in Methode: 1043 |
| [`FolderRepository.cs.RecoverWatcherTreeOwners`](../src/PCasa.App/Data/FolderRepository.cs#L1160) | 1160 | Initialisierung: Gate des Aufrufers |
| [`FolderRepository.cs.RetireInternalAutomaticChanges`](../src/PCasa.App/Data/FolderRepository.cs#L1262) | 1262 | Gate-Aufruf in Methode: 1260 |
| [`FolderRepository.cs.ReadFilePackage`](../src/PCasa.App/Data/FolderRepository.cs#L1374) | 1374 (deferred) | Lesesnapshot |
| [`FolderRepository.cs.CompleteFilePackageMembers`](../src/PCasa.App/Data/FolderRepository.cs#L1427) | 1427 | Gate-Aufruf in Methode: 1426 |
| [`FolderRepository.cs.FinishFilePackage`](../src/PCasa.App/Data/FolderRepository.cs#L1459) | 1459 | Gate-Aufruf in Methode: 1458 |
| [`FolderRepository.cs.DiscardFilePackages`](../src/PCasa.App/Data/FolderRepository.cs#L1489) | 1489 | Gate-Aufruf in Methode: 1488 |
| [`FolderRepository.cs.BeginOrResumeRegularScan`](../src/PCasa.App/Data/FolderRepository.cs#L1529) | 1529 | Gate-Aufruf in Methode: 1527 |
| [`FolderRepository.cs.SaveRegularScanReceipt`](../src/PCasa.App/Data/FolderRepository.cs#L1876) | 1876 | Gate-Aufruf in Methode: 1874 |
| [`FolderRepository.cs.FinishRegularScan`](../src/PCasa.App/Data/FolderRepository.cs#L1952) | 1952 | Gate-Aufruf in Methode: 1950 |
| [`FolderRepository.cs.CompleteInitialScan`](../src/PCasa.App/Data/FolderRepository.cs#L2096) | 2096 | Gate-Aufruf in Methode: 2094 |
| [`FolderRepository.cs.SetExcluded`](../src/PCasa.App/Data/FolderRepository.cs#L2191) | 2191 | Gate-Aufruf in Methode: 2189 |
| [`FolderRepository.cs.BeginManualScan`](../src/PCasa.App/Data/FolderRepository.cs#L2287) | 2287 | Gate-Aufruf in Methode: 2285 |
| [`GalleryProjectionStore.cs.Initialize`](../src/PCasa.App/Data/GalleryProjectionStore.cs#L84) | 84, 103 | Initialisierung: Gate des Aufrufers |
| [`ImageCatalogRepository.cs.EnsureTransaction`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L1086) | 1086 | Gate-Aufruf in Methode: 1085 |
| [`LocalDatabase.cs.Initialize`](../src/PCasa.App/Data/LocalDatabase.cs#L909) | 909, 1009, 1066 | Gate-Aufruf in Methode: 169 |
| [`LocalDatabase.cs.RemoveLegacyInternalStagingRows`](../src/PCasa.App/Data/LocalDatabase.cs#L1118) | 1118 | Initialisierung: Gate des Aufrufers |
| [`LocalDatabase.cs.UpgradeAutomaticOrigins`](../src/PCasa.App/Data/LocalDatabase.cs#L1244) | 1244 | Initialisierung: Gate des Aufrufers |
| [`LocalDatabase.cs.UpgradeInventoryAttributePolicy`](../src/PCasa.App/Data/LocalDatabase.cs#L1266) | 1266 | Initialisierung: Gate des Aufrufers |
| [`LocalDatabase.cs.ResetAlpha64TaskState`](../src/PCasa.App/Data/LocalDatabase.cs#L1292) | 1292 | Initialisierung: Gate des Aufrufers |
| [`OriginalWriteFailureRepository.cs.RetryLegacyJpegSignatureFailures`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L127) | 127 | Gate-Aufruf in Methode: 126 |
| [`OriginalWriteFailureRepository.cs.RetryNewlySupportedTagFormats`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L145) | 145 | Gate-Aufruf in Methode: 144 |
| [`OriginalWriteFailureRepository.cs.ClearMany`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L222) | 222 | Gate-Aufruf in Methode: 220 |
| [`MainWindow.FaceRegionWrites.cs.WriteFaceRegionChange`](../src/PCasa.App/MainWindow.FaceRegionWrites.cs#L66) | 66 | Gate-Aufruf in Methode: 65 |
| [`MainWindow.InfoDates.cs.TryCommitExplicitDateMetadata`](../src/PCasa.App/MainWindow.InfoDates.cs#L131) | 131 | Gate-Aufruf in Methode: 130 |
| [`MainWindow.PortableDerivations.cs.WriteCatalogPortableRelations`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L60) | 60 | Gate-Aufruf in Methode: 59 |
| [`MainWindow.PortableDerivations.cs.PublishExistingPortableExif`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L79) | 79 | Gate-Aufruf in Methode: 78 |
| [`MainWindow.PortableDerivations.cs.PersistManualPortablePair`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L142) | 142 | Gate-Aufruf in Methode: 141 |
| [`CatalogInventoryCheck.cs.CheckRoot`](../src/PCasa.App/Services/CatalogInventoryCheck.cs#L267) | 267, 357 | Gate-Aufruf in Methode: 266, 304, 356 |
| [`CatalogRemovalService.cs.DetachImage`](../src/PCasa.App/Services/CatalogRemovalService.cs#L82) | 82 | Gate-Aufruf in Methode: 80 |
| [`CatalogRemovalService.cs.DetachMonitoredFolder`](../src/PCasa.App/Services/CatalogRemovalService.cs#L158) | 158 | Gate-Aufruf in Methode: 156 |
| [`CatalogRemovalService.cs.Remove`](../src/PCasa.App/Services/CatalogRemovalService.cs#L413) | 413 | Gate-Aufruf in Methode: 412, 684 |
| [`CatalogRemovalService.cs.CompactBrowsePacks`](../src/PCasa.App/Services/CatalogRemovalService.cs#L822) | 822 | Gate-Aufruf in Methode: 821 |
| [`CatalogRenameService.cs.InvalidateScans`](../src/PCasa.App/Services/CatalogRenameService.cs#L25) | 25 | Gate-Aufruf in Methode: 23 |
| [`CatalogRenameService.cs.RebaseDirectory`](../src/PCasa.App/Services/CatalogRenameService.cs#L226) | 226 | Gate-Aufruf in Methode: 224 |
| [`CatalogRenameService.cs.MarkPhysicalOnlyMoveApplied`](../src/PCasa.App/Services/CatalogRenameService.cs#L540) | 540 | Gate-Aufruf in Methode: 539 |
| [`DatabaseMaintenance.cs.PrepareSelectiveDestination`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L957) | 957 | Exklusive Offline-Wartung / Staging |
| [`DatabaseMaintenance.cs.PrepareRestoredDatabase`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L1301) | 1301 | Exklusive Offline-Wartung / Staging |
| [`DurableGalleryTransferJournal.cs.SkipExecuting`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L185) | 185 | Gate-Aufruf in Methode: 183 |
| [`DurablePackageJournal.cs.Put`](../src/PCasa.App/Services/DurablePackageJournal.cs#L241) | 241 | Gate-Aufruf in Methode: 239 |
| [`DurablePackageJournal.cs.ConsolidateDuplicateManualScans`](../src/PCasa.App/Services/DurablePackageJournal.cs#L378) | 378 | Gate-Aufruf in Methode: 376 |
| [`DurablePackageJournal.cs.DiscardFaceReviewRequest`](../src/PCasa.App/Services/DurablePackageJournal.cs#L707) | 707 | Gate-Aufruf in Methode: 706 |
| [`DurablePackageJournal.cs.CancelFolderMove`](../src/PCasa.App/Services/DurablePackageJournal.cs#L827) | 827 | Gate-Aufruf in Methode: 825 |
| [`DurablePackageJournal.cs.CancelOwnedTagEdits`](../src/PCasa.App/Services/DurablePackageJournal.cs#L870) | 870 | Gate-Aufruf in Methode: 868 |
| [`DurablePackageJournal.cs.HoldLegacyGalleryTransfersOnce`](../src/PCasa.App/Services/DurablePackageJournal.cs#L971) | 971 | Gate-Aufruf in Methode: 969 |
| [`DurablePackageJournal.cs.UpgradeLegacyTagRecovery`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1088) | 1088 | Gate-Aufruf in Methode: 1086 |
| [`DurablePackageJournal.cs.Defer`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1227) | 1227 | Gate-Aufruf in Methode: 1225 |
| [`FilenameCaptureDateWriter.cs.Apply`](../src/PCasa.App/Services/FilenameCaptureDateWriter.cs#L106) | 106 | Gate-Aufruf in Methode: 105 |
| [`PCasaScheduler.cs.AcceptSessionWrite`](../src/PCasa.App/Services/PCasaScheduler.cs#L187) | 187 | Gate-Aufruf in Methode: 185 |
| [`SchedulerTaskOrderStore.cs.NormalizeLegacyJobPriorities`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L99) | 99 | Gate-Aufruf in Methode: 97 |
| [`SchedulerTaskOrderStore.cs.ReleaseStartupPauses`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L166) | 166 | Gate-Aufruf in Methode: 164 |
| [`SchedulerTaskOrderStore.cs.PromoteNowUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L230) | 230 | Scheduler-Aufrufer besitzt Zulassung |
| [`SchedulerTaskOrderStore.cs.ClearPromotionUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L317) | 317 | Scheduler-Aufrufer besitzt Zulassung |
| [`SchedulerTaskOrderStore.cs.SetPausedUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L367) | 367 | Scheduler-Aufrufer besitzt Zulassung |
| [`SchedulerTaskOrderStore.cs.ReorderGroupUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L459) | 459 | Scheduler-Aufrufer besitzt Zulassung |
| [`FaceCatalogRepository.cs.Initialize`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L12) | 12 | Initialisierung: Gate des Aufrufers |
| [`FaceCatalogRepository.cs.ReadPolicy`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L281) | 281 (deferred) | Lesesnapshot |
| [`FaceCatalogRepository.cs.SwitchToSelectedAnalysis`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L307) | 307 | Gate-Aufruf in Methode: 306 |
| [`FaceCatalogRepository.cs.ClearRecognitionData`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L336) | 336, 369 | Gate-Aufruf in Methode: 335, 368 |
| [`FaceCatalogRepository.cs.ClearUnassignedOnce`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L404) | 404 | Gate-Aufruf in Methode: 403 |
| [`FaceCatalogRepository.cs.SetFolderEnabled`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L449) | 449 | Gate-Aufruf in Methode: 447 |
| [`FaceCatalogRepository.cs.Pending`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L572) | 572 (deferred) | Lesesnapshot |
| [`FaceCatalogRepository.cs.RecordSourceFailure`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L621) | 621 | Gate-Aufruf in Methode: 619 |
| [`FaceCatalogRepository.cs.ReleaseSourceFailures`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L646) | 646 | Gate-Aufruf in Methode: 644 |
| [`FaceCatalogRepository.cs.HasEligibleSelection`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L663) | 663 (deferred) | Lesesnapshot |
| [`FaceCatalogRepository.cs.TryBegin`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L700) | 700 (deferred) | Lesesnapshot |
| [`FaceCatalogRepository.cs.PrepareGrouping`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L797) | 797 (deferred) | Lesesnapshot |
| [`FaceCatalogRepository.cs.PublishGrouping`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L835) | 835 | Gate-Aufruf in Methode: 833 |
| [`FaceGeometryCatalog.cs.Read`](../src/PCasa.Core/Data/FaceGeometryCatalog.cs#L20) | 20 (deferred) | Lesesnapshot |
| [`FaceGeometryCatalog.cs.Apply`](../src/PCasa.Core/Data/FaceGeometryCatalog.cs#L76) | 76 | Gate-Aufruf in Methode: 75 |
| [`FacePersonOperations.cs.Register`](../src/PCasa.Core/Data/FacePersonOperations.cs#L38) | 38 | Gate-Aufruf in Methode: 36 |
| [`FacePersonOperations.cs.RenamePerson`](../src/PCasa.Core/Data/FacePersonOperations.cs#L84) | 84 | Gate-Aufruf in Methode: 83 |
| [`FacePersonOperations.cs.DeletePerson`](../src/PCasa.Core/Data/FacePersonOperations.cs#L117) | 117 | Gate-Aufruf in Methode: 116 |
| [`FacePersonOperations.cs.MergePeople`](../src/PCasa.Core/Data/FacePersonOperations.cs#L152) | 152 | Gate-Aufruf in Methode: 151 |
| [`FacePersonOperations.cs.SetPeopleIgnored`](../src/PCasa.Core/Data/FacePersonOperations.cs#L412) | 412 | Gate-Aufruf in Methode: 410 |
| [`FacePersonOperations.cs.RemoveReviewMembership`](../src/PCasa.Core/Data/FacePersonOperations.cs#L448) | 448 | Gate-Aufruf in Methode: 447 |
| [`FacePersonOperations.cs.NameSelected`](../src/PCasa.Core/Data/FacePersonOperations.cs#L507) | 507 | Gate-Aufruf in Methode: 506 |
| [`FacePersonOperations.cs.Change`](../src/PCasa.Core/Data/FacePersonOperations.cs#L586) | 586 | Gate-Aufruf in Methode: 584 |
| [`FacePersonOperations.cs.MergeUnknown`](../src/PCasa.Core/Data/FacePersonOperations.cs#L734) | 734 | Gate-Aufruf in Methode: 732 |
| [`FaceRegrouping.cs.TryCompleteFollowUp`](../src/PCasa.Core/Data/FaceRegrouping.cs#L39) | 39 | Gate-Aufruf in Methode: 38 |
| [`FaceRegrouping.cs.SuggestBatch`](../src/PCasa.Core/Data/FaceRegrouping.cs#L83) | 83 | Gate-Aufruf in Methode: 82 |
| [`FaceRegrouping.cs.ReplayCore`](../src/PCasa.Core/Data/FaceRegrouping.cs#L324) | 324 | Gate-Aufruf in Methode: 317 |
| [`FavoriteRepository.cs.Set`](../src/PCasa.Core/Data/FavoriteRepository.cs#L66) | 66 | Gate-Aufruf in Methode: 64 |
| [`FavoriteRepository.cs.ReadSource`](../src/PCasa.Core/Data/FavoriteRepository.cs#L110) | 110 (deferred) | Lesesnapshot |
| [`GpsCatalogOperations.cs.Apply`](../src/PCasa.Core/Data/GpsCatalogOperations.cs#L153) | 153 | Gate-Aufruf in Methode: 152 |
| [`GpsCatalogOperations.cs.ApplyRawGpsToCatalog`](../src/PCasa.Core/Data/GpsCatalogOperations.cs#L214) | 214 | Gate-Aufruf in Methode: 213 |
| [`MediaDerivationRepository.cs.Initialize`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L16) | 16 | Initialisierung: Gate des Aufrufers |
| [`MediaDerivationRepository.cs.PlanDevelopedFolders`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L317) | 317 | Gate-Aufruf in Methode: 315 |
| [`PersonContactStore.cs.Write`](../src/PCasa.Core/Data/PersonContactStore.cs#L44) | 44 | Gate-Aufruf in Methode: 43 |
| [`PersonRegister.cs.SetLink`](../src/PCasa.Core/Data/PersonRegister.cs#L68) | 68 | Gate-Aufruf in Methode: 66 |
| [`PersonRegister.cs.ReadSelectedPortrait`](../src/PCasa.Core/Data/PersonRegister.cs#L140) | 140 (deferred) | Lesesnapshot |
| [`PersonRegister.cs.ReadPortrait`](../src/PCasa.Core/Data/PersonRegister.cs#L150) | 150 (deferred) | Lesesnapshot |
| [`PersonRegister.cs.PortraitChoices`](../src/PCasa.Core/Data/PersonRegister.cs#L172) | 172 (deferred) | Lesesnapshot |
| [`PersonRegister.cs.SetPortrait`](../src/PCasa.Core/Data/PersonRegister.cs#L197) | 197 | Gate-Aufruf in Methode: 196 |
| [`PersonRegister.cs.Read`](../src/PCasa.Core/Data/PersonRegister.cs#L265) | 265 (deferred) | Lesesnapshot |
| [`PersonTagOperations.cs.Set`](../src/PCasa.Core/Data/PersonTagOperations.cs#L27) | 27 | Gate-Aufruf in Methode: 25 |
| [`TagCatalogOperations.cs.GetKeywordsForSelection`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L271) | 271 (deferred) | Lesesnapshot |
| [`TagCatalogOperations.cs.ChangeKeywordsLocked`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L386) | 386 | Gate-Aufruf in Methode: 385 |
| [`TagCatalogOperations.cs.QueueTagEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L433) | 433 | Gate-Aufruf in Methode: 431 |
| [`TagCatalogOperations.cs.ApplyPendingImageEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L730) | 730 (deferred), 819 | Gate-Aufruf in Methode: 794, 818 |
| [`TagCatalogOperations.cs.DiscardPendingImageEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L954) | 954 | Gate-Aufruf in Methode: 953 |
| [`TagCatalogOperations.cs.IndexMissing`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L1249) | 1249 | Gate-Aufruf in Methode: 1247 |
| [`VirtualFolderRepository.cs.Move`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L58) | 58 | Gate-Aufruf in Methode: 56 |
| [`VirtualFolderRepository.cs.Copy`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L73) | 73 | Gate-Aufruf in Methode: 72 |
| [`VirtualFolderRepository.cs.ChangeMembership`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L185) | 185 | Gate-Aufruf in Methode: 183 |
| [`VirtualFolderRepository.cs.ReadPlan`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L200) | 200 | N1: nicht-deferred Lesesnapshot |
| [`VirtualFolderRepository.cs.DeleteIfUnchanged`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L237) | 237 | Gate-Aufruf in Methode: 236 |
| [`VirtualFolderRepository.cs.Export`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L258) | 258 (deferred) | Lesesnapshot |
| [`VirtualFolderRepository.cs.Import`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L319) | 319 | Gate-Aufruf in Methode: 318 |
| [`VirtualFolderRepository.cs.ResolvePending`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L392) | 392 | Gate-Aufruf in Methode: 391 |

## SQL-/Admission-Fundstellen (einschließlich delegierter Helfer)

L = SQL-Literal mit Schreib-/Schema-Token; W = ExecuteNonQuery-Aufruf; G = Gate; A = Auftragsannahme/Enqueue. Nicht jede W- oder L-Fundstelle ist ein persistenter Katalogschreibzugriff.

| Datei / Methode | L | W | G | A |
| --- | --- | --- | --- | --- |
| [`BrowseCacheRepository.cs.InvalidateImage`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L19) | 22 | 24 | 19 | – |
| [`BrowseCacheRepository.cs.Save`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L625) | – | 625 | – | – |
| [`BrowseCacheRepository.cs.MarkComplete`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L658) | 658 | 667 | – | – |
| [`BrowseCacheRepository.cs.EnsureTransaction`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L704) | – | – | 704 | – |
| [`BrowseCacheRepository.cs.BrowseCacheWriteSession (ctor)`](../src/PCasa.App/Data/BrowseCacheRepository.cs#L576) | 576 | – | – | – |
| [`BrowseThumbnailProfileRepository.cs.Save`](../src/PCasa.App/Data/BrowseThumbnailProfileRepository.cs#L40) | 51, 66, 77 | 60, 74, 82 | 40 | – |
| [`BrowseThumbnailProfileRepository.cs.RetireInactiveTiers`](../src/PCasa.App/Data/BrowseThumbnailProfileRepository.cs#L96) | 96 | 109 | – | – |
| [`BrowseThumbnailProfileRepository.cs.RequestCacheCleanup`](../src/PCasa.App/Data/BrowseThumbnailProfileRepository.cs#L116) | 116 | 120 | – | – |
| [`FolderManagerSelectionService.cs.Apply`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L179) | 218, 236, 275, 316, 337, 355, 372, 405 | 248, 285, 324, 346, 358, 393, 410 | 179 | – |
| [`FolderManagerSelectionService.cs.RehomeCatalogRows`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L467) | 484, 516 | 467, 501, 531 | – | – |
| [`FolderManagerSelectionService.cs.ChangeExclusion`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L547) | 591 | 596 | 547 | – |
| [`FolderManagerSelectionService.cs.ReconcilePersistedExclusions`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L615) | 643 | 648 | 615 | – |
| [`FolderManagerSelectionService.cs.ApplyExclusionSet`](../src/PCasa.App/Data/FolderManagerSelectionService.cs#L750) | 750, 761, 776, 792, 808, 815 | 752, 770, 784, 798, 813, 822 | – | – |
| [`FolderRepository.cs.RegisterCreatedDirectory`](../src/PCasa.App/Data/FolderRepository.cs#L51) | 54 | 64 | 51 | – |
| [`FolderRepository.cs.PruneMissingCreatedDirectories`](../src/PCasa.App/Data/FolderRepository.cs#L143) | 149 | 164 | 143 | – |
| [`FolderRepository.cs.Add`](../src/PCasa.App/Data/FolderRepository.cs#L176) | 182, 200, 224 | 193, 211, 232 | 176 | – |
| [`FolderRepository.cs.ReleaseStartupImportPauses`](../src/PCasa.App/Data/FolderRepository.cs#L360) | 363 | 368 | 360 | – |
| [`FolderRepository.cs.SetPendingFirstImportPaused`](../src/PCasa.App/Data/FolderRepository.cs#L373) | 376 | 383 | 373 | – |
| [`FolderRepository.cs.DeletePendingFirstImport`](../src/PCasa.App/Data/FolderRepository.cs#L392) | 395 | 406 | 392 | – |
| [`FolderRepository.cs.MovePendingFirstImport`](../src/PCasa.App/Data/FolderRepository.cs#L457) | 484 | 494 | 457 | – |
| [`FolderRepository.cs.AdvanceCheckSequence`](../src/PCasa.App/Data/FolderRepository.cs#L620) | 620 | 627 | – | – |
| [`FolderRepository.cs.CompleteRootCheck`](../src/PCasa.App/Data/FolderRepository.cs#L642) | 647, 681, 701, 709 | 664, 702, 710 | 642 | – |
| [`FolderRepository.cs.MoveRootReview`](../src/PCasa.App/Data/FolderRepository.cs#L748) | 784 | 797 | 748 | – |
| [`FolderRepository.cs.RequestRootReviewNow`](../src/PCasa.App/Data/FolderRepository.cs#L809) | 812 | 823 | 809 | – |
| [`FolderRepository.cs.ReleaseRootReviewRetryOnReconnect`](../src/PCasa.App/Data/FolderRepository.cs#L888) | 891 | 902 | 888 | – |
| [`FolderRepository.cs.DeferRootReview`](../src/PCasa.App/Data/FolderRepository.cs#L908) | 911 | 931 | 908 | – |
| [`FolderRepository.cs.DeleteAutomaticDirectoryInventory`](../src/PCasa.App/Data/FolderRepository.cs#L967) | 979 | 990 | 967 | – |
| [`FolderRepository.cs.RetireAbsentDirectoryChange`](../src/PCasa.App/Data/FolderRepository.cs#L998) | 1001 | 1011 | 998 | – |
| [`FolderRepository.cs.AcceptAutomaticChange`](../src/PCasa.App/Data/FolderRepository.cs#L1029) | 1201 | – | 1029 | – |
| [`FolderRepository.cs.TryAcceptWatcherChange`](../src/PCasa.App/Data/FolderRepository.cs#L1043) | – | – | 1043 | – |
| [`FolderRepository.cs.ResolveWatcherTreeOwner`](../src/PCasa.App/Data/FolderRepository.cs#L1148) | 1148 | 1150 | – | – |
| [`FolderRepository.cs.RecoverWatcherTreeOwners`](../src/PCasa.App/Data/FolderRepository.cs#L1174) | 1174 | 1180 | – | – |
| [`FolderRepository.cs.RetireInternalAutomaticChanges`](../src/PCasa.App/Data/FolderRepository.cs#L1260) | 1264, 1277 | 1271, 1278 | 1260 | – |
| [`FolderRepository.cs.RetireAutomaticChange`](../src/PCasa.App/Data/FolderRepository.cs#L1306) | 1309 | 1315 | 1306 | – |
| [`FolderRepository.cs.CompleteFilePackageMembers`](../src/PCasa.App/Data/FolderRepository.cs#L1426) | 1432, 1446, 1452 | 1438, 1451, 1453 | 1426 | – |
| [`FolderRepository.cs.FinishFilePackage`](../src/PCasa.App/Data/FolderRepository.cs#L1458) | 1474, 1478 | 1475, 1479 | 1458 | – |
| [`FolderRepository.cs.DiscardFilePackages`](../src/PCasa.App/Data/FolderRepository.cs#L1488) | – | – | 1488 | – |
| [`FolderRepository.cs.BeginOrResumeRegularScan`](../src/PCasa.App/Data/FolderRepository.cs#L1527) | 1584, 1599, 1621 | 1613, 1627 | 1527 | – |
| [`FolderRepository.cs.SaveImportFrontier`](../src/PCasa.App/Data/FolderRepository.cs#L1726) | 1729 | 1744 | 1726 | – |
| [`FolderRepository.cs.SaveDirectoryFirstPass`](../src/PCasa.App/Data/FolderRepository.cs#L1783) | 1786 | 1804 | 1783 | – |
| [`FolderRepository.cs.ImportFirstPassFromRegularScans`](../src/PCasa.App/Data/FolderRepository.cs#L1829) | 1832 | 1850 | 1829 | – |
| [`FolderRepository.cs.SaveRegularScanReceipt`](../src/PCasa.App/Data/FolderRepository.cs#L1874) | 1879, 1900, 1922 | 1893, 1912, 1942 | 1874 | – |
| [`FolderRepository.cs.FinishRegularScan`](../src/PCasa.App/Data/FolderRepository.cs#L1950) | 1986, 2008, 2020 | 2002, 2017, 2027 | 1950 | – |
| [`FolderRepository.cs.SaveInitialScanFileCursor`](../src/PCasa.App/Data/FolderRepository.cs#L2035) | 2038 | 2060 | 2035 | – |
| [`FolderRepository.cs.CompleteInitialScanDirectory`](../src/PCasa.App/Data/FolderRepository.cs#L2066) | 2069 | 2088 | 2066 | – |
| [`FolderRepository.cs.CompleteInitialScan`](../src/PCasa.App/Data/FolderRepository.cs#L2094) | 2099, 2122, 2128 | 2113, 2124, 2130 | 2094 | – |
| [`FolderRepository.cs.SetExcluded`](../src/PCasa.App/Data/FolderRepository.cs#L2189) | 2196, 2201, 2238, 2253 | 2208, 2244, 2260 | 2189 | – |
| [`FolderRepository.cs.BeginManualScan`](../src/PCasa.App/Data/FolderRepository.cs#L2285) | 2290 | – | 2285 | – |
| [`FolderRepository.cs.SetServerSync`](../src/PCasa.App/Data/FolderRepository.cs#L2355) | 2359 | 2369 | 2355 | – |
| [`GalleryProjectionStore.cs.Initialize`](../src/PCasa.App/Data/GalleryProjectionStore.cs#L87) | 87, 89, 108, 177, 181, 182, 187, 204, 221, 229 | 88, 98, 168, 171, 178, 233 | – | – |
| [`GalleryProjectionStore.cs.SynchronizeTiers`](../src/PCasa.App/Data/GalleryProjectionStore.cs#L253) | 253, 262 | 257, 266 | – | – |
| [`GalleryProjectionStore.cs.CreateSourceViewSql`](../src/PCasa.App/Data/GalleryProjectionStore.cs#L36) | 36 | – | – | – |
| [`ImageCatalogRepository.cs.BeginRelocationIntent`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L87) | 90 | 102 | 87 | – |
| [`ImageCatalogRepository.cs.ClearRelocationIntent`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L235) | 239 | 241 | 235 | – |
| [`ImageCatalogRepository.cs.RelocateImage`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L742) | 742, 750, 782, 800, 813 | 744, 770, 791, 806, 816 | – | – |
| [`ImageCatalogRepository.cs.UpdateLocation`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L843) | – | 843 | – | – |
| [`ImageCatalogRepository.cs.UpdateCreatedUtc`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L856) | – | 856 | – | – |
| [`ImageCatalogRepository.cs.TryBackfillMissingHash`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L870) | 870 | 880 | – | – |
| [`ImageCatalogRepository.cs.TryConfirmExistingHash`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L896) | 896 | 905 | – | – |
| [`ImageCatalogRepository.cs.Upsert`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L960) | – | 960 | – | – |
| [`ImageCatalogRepository.cs.SaveBrowseLocations`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L1019) | 1019, 1049 | 1041, 1051 | – | – |
| [`ImageCatalogRepository.cs.EnsureTransaction`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L1085) | – | – | 1085 | – |
| [`ImageCatalogRepository.cs.CatalogScanSession (ctor)`](../src/PCasa.App/Data/ImageCatalogRepository.cs#L489) | 489, 519, 533, 543 | – | – | – |
| [`LocalDatabase.cs.OpenConnection`](../src/PCasa.App/Data/LocalDatabase.cs#L132) | – | 132 | – | – |
| [`LocalDatabase.cs.EnsureSchedulerAcceptanceSequence`](../src/PCasa.App/Data/LocalDatabase.cs#L143) | 143 | 149 | – | – |
| [`LocalDatabase.cs.NextSchedulerAcceptanceSequence`](../src/PCasa.App/Data/LocalDatabase.cs#L157) | 157 | – | – | – |
| [`LocalDatabase.cs.Initialize`](../src/PCasa.App/Data/LocalDatabase.cs#L169) | 184, 358, 385, 421, 454, 475, 497, 510, 534, 554, 577, 647, 681, 733, 745, 772, 787, 806, 823, 856, 892, 912, 920, 930, 946, 968, 999, 1017, 1032, 1041, 1052, 1078, 1097, 1108 | 340, 377, 414, 446, 464, 485, 503, 523, 546, 567, 631, 671, 709, 737, 760, 777, 791, 814, 851, 879, 898, 917, 927, 935, 958, 980, 1001, 1038, 1046, 1060, 1090, 1098, 1110 | 169 | – |
| [`LocalDatabase.cs.RemoveLegacyInternalStagingRows`](../src/PCasa.App/Data/LocalDatabase.cs#L1128) | 1128, 1131, 1134 | 1130, 1132, 1135 | – | – |
| [`LocalDatabase.cs.UpgradeAutomaticOrigins`](../src/PCasa.App/Data/LocalDatabase.cs#L1246) | 1246, 1255 | 1251, 1256 | – | – |
| [`LocalDatabase.cs.UpgradeInventoryAttributePolicy`](../src/PCasa.App/Data/LocalDatabase.cs#L1268) | 1268, 1270 | 1269, 1284 | – | – |
| [`LocalDatabase.cs.ResetAlpha64TaskState`](../src/PCasa.App/Data/LocalDatabase.cs#L1295) | 1295, 1312, 1342 | 1302, 1329, 1343 | – | – |
| [`LocalDatabase.cs.EnsureColumn`](../src/PCasa.App/Data/LocalDatabase.cs#L1361) | 1361 | 1362 | – | – |
| [`LocalDatabase.cs.RemoveLegacyRelativePath`](../src/PCasa.App/Data/LocalDatabase.cs#L1377) | 1377, 1382 | 1378, 1383 | – | – |
| [`OriginalWriteFailureRepository.cs.OriginalWriteFailureRepository (ctor)`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L19) | – | – | 19 | – |
| [`OriginalWriteFailureRepository.cs.EnsureSchema`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L44) | 44, 69, 81 | 59, 77, 82 | – | – |
| [`OriginalWriteFailureRepository.cs.RecordFailure`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L88) | 91 | – | 88 | – |
| [`OriginalWriteFailureRepository.cs.RetryLegacyJpegSignatureFailures`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L126) | 129, 131 | 130, 136 | 126 | – |
| [`OriginalWriteFailureRepository.cs.RetryNewlySupportedTagFormats`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L144) | 147, 149 | 148, 156 | 144 | – |
| [`OriginalWriteFailureRepository.cs.ParkUnsupportedPendingTags`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L161) | 163 | 179 | 161 | – |
| [`OriginalWriteFailureRepository.cs.Clear`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L201) | 204 | 210 | 201 | – |
| [`OriginalWriteFailureRepository.cs.ClearMany`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L220) | 229 | 238 | 220 | – |
| [`OriginalWriteFailureRepository.cs.ClearIfOwned`](../src/PCasa.App/Data/OriginalWriteFailureRepository.cs#L248) | 251 | 258 | 248 | – |
| [`MainWindow.Ai.cs.StartAiAsync`](../src/PCasa.App/MainWindow.Ai.cs#L132) | – | – | – | 132 |
| [`MainWindow.BackgroundScan.cs.RunDeferredCacheMaintenanceAsync`](../src/PCasa.App/MainWindow.BackgroundScan.cs#L185) | – | – | – | 185 |
| [`MainWindow.BackgroundScan.cs.ExecuteFilePackageAsync`](../src/PCasa.App/MainWindow.BackgroundScan.cs#L1617) | – | – | – | 1617 |
| [`MainWindow.BackgroundScan.cs.BackgroundDebounceTimer_Tick`](../src/PCasa.App/MainWindow.BackgroundScan.cs#L2176) | – | – | – | 2176 |
| [`MainWindow.BackgroundScan.cs.RefreshBrowseAfterBackgroundScanAsync`](../src/PCasa.App/MainWindow.BackgroundScan.cs#L2632) | – | – | – | 2632 |
| [`MainWindow.BrowseGallery.cs.EnsureBrowseCacheAndRefreshAsync`](../src/PCasa.App/MainWindow.BrowseGallery.cs#L766) | – | – | – | 766 |
| [`MainWindow.BrowseGallery.cs.BrowseScanAll_Click`](../src/PCasa.App/MainWindow.BrowseGallery.cs#L1607) | – | – | – | 1607 |
| [`MainWindow.BrowseGallery.cs.BrowseFolderManager_Click`](../src/PCasa.App/MainWindow.BrowseGallery.cs#L1719) | – | – | – | 1719 |
| [`MainWindow.CaptureDates.cs.QueueCaptureDateRecipe`](../src/PCasa.App/MainWindow.CaptureDates.cs#L131) | – | – | – | 131 |
| [`MainWindow.ContactSync.cs.CommitContactAsync`](../src/PCasa.App/MainWindow.ContactSync.cs#L95) | – | – | – | 95, 98 |
| [`MainWindow.Database.cs.RunDatabaseBackupAsync`](../src/PCasa.App/MainWindow.Database.cs#L71) | – | – | – | 71 |
| [`MainWindow.EditSession.cs.SaveEdits`](../src/PCasa.App/MainWindow.EditSession.cs#L768) | – | – | – | 768 |
| [`MainWindow.ExternalEditors.cs.CompleteExternalReviewAsync`](../src/PCasa.App/MainWindow.ExternalEditors.cs#L1007) | – | – | – | 1007 |
| [`MainWindow.FaceRecognition.cs.RemoveSelectedRecognitionAsync`](../src/PCasa.App/MainWindow.FaceRecognition.cs#L138) | – | – | – | 138 |
| [`MainWindow.FaceRecognition.cs.RunFaceMatchingFollowUpAsync`](../src/PCasa.App/MainWindow.FaceRecognition.cs#L320) | – | – | – | 320 |
| [`MainWindow.FaceRecognition.cs.RecognizeSelectedFacesAsync`](../src/PCasa.App/MainWindow.FaceRecognition.cs#L403) | – | – | – | 403 |
| [`MainWindow.FaceRegionWrites.cs.WriteFaceRegionChange`](../src/PCasa.App/MainWindow.FaceRegionWrites.cs#L65) | – | – | 65 | – |
| [`MainWindow.FaceWorkMenu.cs.DiscardFaceWorkRequestsAsync`](../src/PCasa.App/MainWindow.FaceWorkMenu.cs#L112) | – | – | – | 112 |
| [`MainWindow.FavoriteFolders.cs.FavoriteFolderContext_Click`](../src/PCasa.App/MainWindow.FavoriteFolders.cs#L288) | – | – | – | 288 |
| [`MainWindow.FavoriteFolders.cs.AdmitFavoriteFolderSyncAsync`](../src/PCasa.App/MainWindow.FavoriteFolders.cs#L315) | – | – | – | 315 |
| [`MainWindow.FavoriteFolders.cs.CreateVirtualFavoriteRow`](../src/PCasa.App/MainWindow.FavoriteFolders.cs#L406) | – | – | – | 406 |
| [`MainWindow.FolderContext.cs.CreateGallerySubfolderAsync`](../src/PCasa.App/MainWindow.FolderContext.cs#L190) | – | – | – | 190 |
| [`MainWindow.FolderContext.cs.FolderContext_DeletePhysicalDirectory_Click`](../src/PCasa.App/MainWindow.FolderContext.cs#L245) | – | – | – | 245 |
| [`MainWindow.FolderRemoval.cs.RemoveFolderFromPcasaAsync`](../src/PCasa.App/MainWindow.FolderRemoval.cs#L48) | – | – | – | 48 |
| [`MainWindow.FolderTransfer.cs.TransferFolderCoreAsync`](../src/PCasa.App/MainWindow.FolderTransfer.cs#L570) | – | – | – | 570 |
| [`MainWindow.GalleryAttributeFilter.cs.StartPixelHashBackfill`](../src/PCasa.App/MainWindow.GalleryAttributeFilter.cs#L26) | – | – | – | 26 |
| [`MainWindow.GalleryDragDrop.cs.ReconcileMovedExternalFilesAsync`](../src/PCasa.App/MainWindow.GalleryDragDrop.cs#L247) | – | – | – | 247 |
| [`MainWindow.GalleryFileOperations.cs.TransferGalleryFilesCoreWithOriginAsync`](../src/PCasa.App/MainWindow.GalleryFileOperations.cs#L882) | – | – | – | 882 |
| [`MainWindow.GalleryFileOperations.cs.DeleteSelectedImagesCoreAsync`](../src/PCasa.App/MainWindow.GalleryFileOperations.cs#L1171) | – | – | – | 1171 |
| [`MainWindow.GalleryRotation.cs.FlushGalleryRotationsCoreAsync`](../src/PCasa.App/MainWindow.GalleryRotation.cs#L141) | – | – | – | 141 |
| [`MainWindow.GpsEdit.cs.CommitGpsEditAsync`](../src/PCasa.App/MainWindow.GpsEdit.cs#L342) | – | – | – | 342 |
| [`MainWindow.Gpx.cs.GpsGpxToGallery_Click`](../src/PCasa.App/MainWindow.Gpx.cs#L293) | – | – | – | 293 |
| [`MainWindow.ImageContext.cs.RefreshThumbnailsAsync`](../src/PCasa.App/MainWindow.ImageContext.cs#L319) | – | – | – | 319 |
| [`MainWindow.ImageContext.cs.RetryImportErrorsAsync`](../src/PCasa.App/MainWindow.ImageContext.cs#L432) | – | – | – | 432 |
| [`MainWindow.InfoBatch.cs.ExecuteInfoBatchAsync`](../src/PCasa.App/MainWindow.InfoBatch.cs#L518) | – | – | – | 518 |
| [`MainWindow.InfoDates.cs.TryCommitExplicitDateMetadata`](../src/PCasa.App/MainWindow.InfoDates.cs#L130) | – | – | 130 | – |
| [`MainWindow.ManualFolderScan.cs.ScheduleCompleteFolderScanAsync`](../src/PCasa.App/MainWindow.ManualFolderScan.cs#L390) | – | – | – | 390, 409 |
| [`MainWindow.MediaDerivations.cs.LinkDevelopedFolders`](../src/PCasa.App/MainWindow.MediaDerivations.cs#L116) | – | – | – | 116 |
| [`MainWindow.Panorama.cs.CompleteExternalBatchReviewAsync`](../src/PCasa.App/MainWindow.Panorama.cs#L1062) | – | – | – | 1062 |
| [`MainWindow.PersonRegister.cs.WritePersonExternalLinkAsync`](../src/PCasa.App/MainWindow.PersonRegister.cs#L39) | – | – | – | 39 |
| [`MainWindow.PortableDerivations.cs.WriteCatalogPortableRelations`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L59) | – | – | 59 | – |
| [`MainWindow.PortableDerivations.cs.PublishExistingPortableExif`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L78) | – | – | 78 | – |
| [`MainWindow.PortableDerivations.cs.PersistManualPortablePair`](../src/PCasa.App/MainWindow.PortableDerivations.cs#L141) | – | – | 141 | – |
| [`MainWindow.Rename.cs.RenameImageCoreAsync`](../src/PCasa.App/MainWindow.Rename.cs#L174) | – | – | – | 174 |
| [`MainWindow.Rename.cs.MoveCatalogFolderCoreWithErrorAsync`](../src/PCasa.App/MainWindow.Rename.cs#L355) | – | – | – | 355, 357 |
| [`MainWindow.Tags.cs.StartTagBackfill`](../src/PCasa.App/MainWindow.Tags.cs#L48) | – | – | – | 48 |
| [`MainWindow.Tags.cs.StartPendingTagDrain`](../src/PCasa.App/MainWindow.Tags.cs#L1387) | – | – | – | 1387 |
| [`MainWindow.Tags.cs.TogglePersonTagAsync`](../src/PCasa.App/MainWindow.Tags.cs#L1474) | – | – | – | 1474 |
| [`MainWindow.Tags.cs.TagDraftOk_Click`](../src/PCasa.App/MainWindow.Tags.cs#L1636) | – | – | – | 1636 |
| [`MainWindow.Undo.cs.UndoRestoreImage`](../src/PCasa.App/MainWindow.Undo.cs#L86) | – | – | – | 86 |
| [`MainWindow.VirtualFolders.cs.TryVirtualDrop`](../src/PCasa.App/MainWindow.VirtualFolders.cs#L599) | – | – | – | 599 |
| [`MainWindow.VirtualFolders.cs.ChooseVirtualExportAsync`](../src/PCasa.App/MainWindow.VirtualFolders.cs#L734) | – | – | – | 734 |
| [`MainWindow.VirtualFolders.cs.AdmitVirtualExportAsync`](../src/PCasa.App/MainWindow.VirtualFolders.cs#L748) | – | – | – | 748 |
| [`MainWindow.WriteErrors.cs.RetryOriginalWriteAsync`](../src/PCasa.App/MainWindow.WriteErrors.cs#L333) | – | – | – | 333 |
| [`BrowseThumbnailPageCache.cs.LoadScheduledPageAsync`](../src/PCasa.App/Services/BrowseThumbnailPageCache.cs#L505) | – | – | – | 505 |
| [`CatalogInventoryCheck.cs.CheckRoot`](../src/PCasa.App/Services/CatalogInventoryCheck.cs#L266) | 269, 305, 365, 375 | 275, 306, 373, 381 | 266, 304, 356 | – |
| [`CatalogRemovalService.cs.DetachImage`](../src/PCasa.App/Services/CatalogRemovalService.cs#L80) | 95, 108, 120 | 101, 114, 121 | 80 | – |
| [`CatalogRemovalService.cs.DetachMonitoredFolder`](../src/PCasa.App/Services/CatalogRemovalService.cs#L156) | 185, 201, 210 | 196, 203, 211 | 156 | – |
| [`CatalogRemovalService.cs.RunPendingMaintenance`](../src/PCasa.App/Services/CatalogRemovalService.cs#L255) | 257 | 262 | 255 | – |
| [`CatalogRemovalService.cs.Remove`](../src/PCasa.App/Services/CatalogRemovalService.cs#L386) | 386, 390, 532, 555, 562, 621, 629, 644, 688 | 387, 396, 538, 557, 567, 623, 634, 645, 693 | 412, 684 | – |
| [`CatalogRemovalService.cs.CompactBrowsePacks`](../src/PCasa.App/Services/CatalogRemovalService.cs#L821) | 825 | 850 | 821 | – |
| [`CatalogRenameService.cs.InvalidateScans`](../src/PCasa.App/Services/CatalogRenameService.cs#L23) | 39 | 46 | 23 | – |
| [`CatalogRenameService.cs.PrepareDirectoryRename`](../src/PCasa.App/Services/CatalogRenameService.cs#L67) | 70 | 82 | 67 | – |
| [`CatalogRenameService.cs.CompleteDirectoryRename`](../src/PCasa.App/Services/CatalogRenameService.cs#L194) | 197 | 202 | 194 | – |
| [`CatalogRenameService.cs.AbortDirectoryRename`](../src/PCasa.App/Services/CatalogRenameService.cs#L209) | 212 | 217 | 209 | – |
| [`CatalogRenameService.cs.RebaseDirectory`](../src/PCasa.App/Services/CatalogRenameService.cs#L224) | 232, 298, 340, 360, 372 | 248, 293, 305, 334, 350, 362, 377 | 224 | – |
| [`CatalogRenameService.cs.RebaseAutomaticWork`](../src/PCasa.App/Services/CatalogRenameService.cs#L430) | 430, 438, 444, 472 | 436, 448, 485 | – | – |
| [`CatalogRenameService.cs.RebaseAutomaticControl`](../src/PCasa.App/Services/CatalogRenameService.cs#L515) | 515 | 526 | – | – |
| [`CatalogRenameService.cs.MarkMoveApplied`](../src/PCasa.App/Services/CatalogRenameService.cs#L532) | 532 | 534 | – | – |
| [`CatalogRenameService.cs.MarkPhysicalOnlyMoveApplied`](../src/PCasa.App/Services/CatalogRenameService.cs#L539) | – | – | 539 | – |
| [`DatabaseMaintenance.cs.Restore`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L761) | 761 | – | – | – |
| [`DatabaseMaintenance.cs.Optimize`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L821) | 821, 822 | 822, 824 | – | – |
| [`DatabaseMaintenance.cs.PrepareSelectiveDestination`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L950) | 950, 976, 980, 1000, 1024, 1044, 1054, 1064, 1065, 1071, 1088, 1089, 1090, 1091, 1130, 1159, 1169, 1178, 1189 | 955, 985, 1009 | – | – |
| [`DatabaseMaintenance.cs.PrepareRestoredDatabase`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L1296) | 1296, 1308, 1327, 1329, 1331, 1342, 1401, 1409, 1410, 1424, 1425, 1432 | 1344, 1394, 1404, 1442 | – | – |
| [`DatabaseMaintenance.cs.SavePreRestoreDatabase`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L1529) | 1529 | – | – | – |
| [`DatabaseMaintenance.cs.Sql`](../src/PCasa.App/Services/DatabaseMaintenance.cs#L1778) | – | 1778 | – | – |
| [`DuplicateGallery.cs.Fingerprint`](../src/PCasa.App/Services/DuplicateGallery.cs#L296) | – | – | 296 | – |
| [`DurableGalleryTransferJournal.cs.DurableGalleryTransferJournal (ctor)`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L42) | 45 | 64 | 42 | – |
| [`DurableGalleryTransferJournal.cs.Prepare`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L121) | 125 | 145 | 121 | – |
| [`DurableGalleryTransferJournal.cs.Advance`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L162) | 165 | 173 | 162 | – |
| [`DurableGalleryTransferJournal.cs.SkipExecuting`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L183) | 188, 200 | 194, 202 | 183 | – |
| [`DurableGalleryTransferJournal.cs.PruneDirectCompleted`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L268) | 271 | 276 | 268 | – |
| [`DurableGalleryTransferJournal.cs.PruneCompleted`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L281) | 284 | 290 | 281 | – |
| [`DurableGalleryTransferJournal.cs.EnsureRelocationIntent`](../src/PCasa.App/Services/DurableGalleryTransferJournal.cs#L311) | 315 | 328 | 311 | – |
| [`DurablePackageJournal.cs.InitializeSchema`](../src/PCasa.App/Services/DurablePackageJournal.cs#L135) | 138, 169, 175, 183, 188, 203 | 156, 170, 176, 184, 195, 210 | 135 | – |
| [`DurablePackageJournal.cs.NormalizeLegacyJobPriorities`](../src/PCasa.App/Services/DurablePackageJournal.cs#L222) | 225 | 233 | 222 | – |
| [`DurablePackageJournal.cs.Put`](../src/PCasa.App/Services/DurablePackageJournal.cs#L239) | – | – | 239 | – |
| [`DurablePackageJournal.cs.PutInTransaction`](../src/PCasa.App/Services/DurablePackageJournal.cs#L254) | 254, 272 | 266, 281 | – | – |
| [`DurablePackageJournal.cs.ConsolidateDuplicateManualScans`](../src/PCasa.App/Services/DurablePackageJournal.cs#L376) | 422, 437 | 432, 445 | 376 | – |
| [`DurablePackageJournal.cs.DiscardFaceReviewRequest`](../src/PCasa.App/Services/DurablePackageJournal.cs#L706) | 709, 719, 724, 734 | 715, 721, 730, 742 | 706 | – |
| [`DurablePackageJournal.cs.UpdateActivePayload`](../src/PCasa.App/Services/DurablePackageJournal.cs#L808) | 811 | 817 | 808 | – |
| [`DurablePackageJournal.cs.CancelFolderMove`](../src/PCasa.App/Services/DurablePackageJournal.cs#L825) | 830, 837 | 836, 842 | 825 | – |
| [`DurablePackageJournal.cs.Cancel`](../src/PCasa.App/Services/DurablePackageJournal.cs#L849) | 852 | 859 | 849 | – |
| [`DurablePackageJournal.cs.CancelOwnedTagEdits`](../src/PCasa.App/Services/DurablePackageJournal.cs#L868) | 874, 913, 922, 930 | 882, 916, 925, 938 | 868 | – |
| [`DurablePackageJournal.cs.Pause`](../src/PCasa.App/Services/DurablePackageJournal.cs#L949) | 952 | 959 | 949 | – |
| [`DurablePackageJournal.cs.HoldLegacyGalleryTransfersOnce`](../src/PCasa.App/Services/DurablePackageJournal.cs#L969) | 974, 977 | 976, 984 | 969 | – |
| [`DurablePackageJournal.cs.ReleaseStartupPauses`](../src/PCasa.App/Services/DurablePackageJournal.cs#L995) | 998 | 1007 | 995 | – |
| [`DurablePackageJournal.cs.ResumePaused`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1012) | 1015 | 1022 | 1012 | – |
| [`DurablePackageJournal.cs.RestartDeferred`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1028) | 1031 | 1038 | 1028 | – |
| [`DurablePackageJournal.cs.RetireLegacyTransferReconciliationPackages`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1053) | 1056 | 1068 | 1053 | – |
| [`DurablePackageJournal.cs.UpgradeLegacyTagRecovery`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1086) | 1124 | 1139 | 1086 | – |
| [`DurablePackageJournal.cs.Defer`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1225) | 1252 | 1268 | 1225 | – |
| [`DurablePackageJournal.cs.ActivateDueDeferred`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1300) | 1303 | 1312 | 1300 | – |
| [`DurablePackageJournal.cs.SetState`](../src/PCasa.App/Services/DurablePackageJournal.cs#L1319) | 1322 | 1336 | 1319 | – |
| [`FilenameCaptureDateWriter.cs.Apply`](../src/PCasa.App/Services/FilenameCaptureDateWriter.cs#L105) | – | – | 105 | – |
| [`FolderExclusionService.cs.ChangeAsync`](../src/PCasa.App/Services/FolderExclusionService.cs#L34) | – | – | – | 34 |
| [`OriginalFileMutationReceipts.cs.RecordConfirmed`](../src/PCasa.App/Services/OriginalFileMutationReceipts.cs#L42) | 42 | 58 | – | – |
| [`PCasaScheduler.cs.AdmitSessionWriteAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L146) | – | – | – | 146 |
| [`PCasaScheduler.cs.AdmitDatabaseBackupAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L153) | – | – | – | 153 |
| [`PCasaScheduler.cs.RunSessionWriteAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L160) | – | – | – | 160 |
| [`PCasaScheduler.cs.EnqueueSessionWriteAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L172) | – | – | – | 172 |
| [`PCasaScheduler.cs.AcceptSessionWrite`](../src/PCasa.App/Services/PCasaScheduler.cs#L185) | – | – | 185 | 191 |
| [`PCasaScheduler.cs.PromoteTaskNowCore`](../src/PCasa.App/Services/PCasaScheduler.cs#L456) | – | – | 456 | – |
| [`PCasaScheduler.cs.CompleteTaskPromotion`](../src/PCasa.App/Services/PCasaScheduler.cs#L526) | – | – | 526 | – |
| [`PCasaScheduler.cs.RefreshRebasedAutomaticPlacements`](../src/PCasa.App/Services/PCasaScheduler.cs#L583) | – | – | 583 | – |
| [`PCasaScheduler.cs.SetExternalTaskPaused`](../src/PCasa.App/Services/PCasaScheduler.cs#L646) | – | – | 646 | – |
| [`PCasaScheduler.cs.MoveTasksGlobally`](../src/PCasa.App/Services/PCasaScheduler.cs#L741) | – | – | 741 | – |
| [`PCasaScheduler.cs.ActivateCommittedDurableRecipeAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L821) | – | – | – | 821 |
| [`PCasaScheduler.cs.EnqueueDurablePackageAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1227) | – | – | – | 1227 |
| [`PCasaScheduler.cs.AdmitDurableRecipeAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1300) | – | – | – | 1300 |
| [`PCasaScheduler.cs.AdmitDurablePackageAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1305) | – | – | – | 1305 |
| [`PCasaScheduler.cs.AdmitConfirmedDeletionAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1309) | – | – | – | 1309, 1314 |
| [`PCasaScheduler.cs.AdmitOrPromoteManualScanAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1327) | – | – | – | 1327 |
| [`PCasaScheduler.cs.EnqueuePreparedDurableRecipeAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1417) | – | – | – | 1417 |
| [`PCasaScheduler.cs.EnqueueDurableRecipeAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1440) | – | – | – | 1440 |
| [`PCasaScheduler.cs.QueueDurableExisting`](../src/PCasa.App/Services/PCasaScheduler.cs#L1533) | – | – | – | 1533 |
| [`PCasaScheduler.cs.EnqueuePackageAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1706) | – | – | – | 1706 |
| [`PCasaScheduler.cs.RunAsync`](../src/PCasa.App/Services/PCasaScheduler.cs#L1891) | – | – | – | 1891 |
| [`SchedulerTaskOrderStore.cs.SchedulerTaskOrderStore (ctor)`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L25) | 28, 54, 67, 87 | 40, 55, 68, 88 | 25 | – |
| [`SchedulerTaskOrderStore.cs.NormalizeLegacyJobPriorities`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L97) | 102, 143 | 129, 154 | 97 | – |
| [`SchedulerTaskOrderStore.cs.ReleaseStartupPauses`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L164) | 182 | 197 | 164 | – |
| [`SchedulerTaskOrderStore.cs.PromoteNow`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L223) | – | – | 223 | – |
| [`SchedulerTaskOrderStore.cs.PromoteNowUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L262) | 262 | 279 | – | – |
| [`SchedulerTaskOrderStore.cs.DiscardExternalPlacements`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L292) | 292 | 294 | – | – |
| [`SchedulerTaskOrderStore.cs.ClearPromotion`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L310) | – | – | 310 | – |
| [`SchedulerTaskOrderStore.cs.ClearPromotionUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L338) | 338, 340 | 353 | – | – |
| [`SchedulerTaskOrderStore.cs.SetPaused`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L360) | – | – | 360 | – |
| [`SchedulerTaskOrderStore.cs.SetPausedUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L370) | 370, 376, 388 | 383, 395 | – | – |
| [`SchedulerTaskOrderStore.cs.ReorderGroup`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L435) | – | – | 435 | – |
| [`SchedulerTaskOrderStore.cs.ReorderGroupUnderAdmission`](../src/PCasa.App/Services/SchedulerTaskOrderStore.cs#L485) | 485 | 500 | – | – |
| [`FaceCatalogRepository.cs.Initialize`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L15) | 15 | 194 | – | – |
| [`FaceCatalogRepository.cs.SwitchToSelectedAnalysis`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L306) | 313 | 327 | 306 | – |
| [`FaceCatalogRepository.cs.ClearRecognitionData`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L335) | 338, 380 | 350, 391 | 335, 368 | – |
| [`FaceCatalogRepository.cs.ClearUnassignedOnce`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L403) | 409, 419 | 418, 428 | 403 | – |
| [`FaceCatalogRepository.cs.SetFolderEnabled`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L447) | 469 | 478 | 447 | – |
| [`FaceCatalogRepository.cs.PurgeDisabled`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L499) | 499, 506 | 505, 511 | – | – |
| [`FaceCatalogRepository.cs.FolderPathsChanged`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L522) | 522 | 523 | – | – |
| [`FaceCatalogRepository.cs.ImageLocationChanged`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L538) | 538 | 539 | – | – |
| [`FaceCatalogRepository.cs.RecordSourceFailure`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L619) | 624 | 637 | 619 | – |
| [`FaceCatalogRepository.cs.ReleaseSourceFailures`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L644) | 650 | 655 | 644 | – |
| [`FaceCatalogRepository.cs.PublishGrouping`](../src/PCasa.Core/Data/FaceCatalogRepository.cs#L833) | 846, 870, 875, 892, 904, 918, 930, 943 | 848, 872, 884, 900, 911, 924, 931 | 833 | – |
| [`FaceGeometryCatalog.cs.Apply`](../src/PCasa.Core/Data/FaceGeometryCatalog.cs#L75) | 103, 107, 118, 130 | 108, 126, 131 | 75 | – |
| [`FacePersonOperations.cs.Register`](../src/PCasa.Core/Data/FacePersonOperations.cs#L36) | 52, 53, 63 | 64 | 36 | – |
| [`FacePersonOperations.cs.RenamePerson`](../src/PCasa.Core/Data/FacePersonOperations.cs#L83) | – | – | 83 | – |
| [`FacePersonOperations.cs.RenameInTransaction`](../src/PCasa.Core/Data/FacePersonOperations.cs#L104) | 104 | 106 | – | – |
| [`FacePersonOperations.cs.DeletePerson`](../src/PCasa.Core/Data/FacePersonOperations.cs#L116) | 126, 128, 136 | 130, 141 | 116 | – |
| [`FacePersonOperations.cs.MergePeople`](../src/PCasa.Core/Data/FacePersonOperations.cs#L151) | 173 | 189 | 151 | – |
| [`FacePersonOperations.cs.ReplacePersonTags`](../src/PCasa.Core/Data/FacePersonOperations.cs#L221) | 221, 230, 237, 240 | 226, 231, 238, 241 | – | – |
| [`FacePersonOperations.cs.SetPeopleIgnored`](../src/PCasa.Core/Data/FacePersonOperations.cs#L410) | 413 | 419 | 410 | – |
| [`FacePersonOperations.cs.RemoveReviewMembership`](../src/PCasa.Core/Data/FacePersonOperations.cs#L447) | 464, 465, 466 | 471, 472 | 447 | – |
| [`FacePersonOperations.cs.NameSelected`](../src/PCasa.Core/Data/FacePersonOperations.cs#L506) | 526, 527, 534, 537, 538 | 526, 528, 535, 537, 538 | 506 | – |
| [`FacePersonOperations.cs.IgnoreOtherUnknownFaces`](../src/PCasa.Core/Data/FacePersonOperations.cs#L560) | 560 | 568 | – | – |
| [`FacePersonOperations.cs.Change`](../src/PCasa.Core/Data/FacePersonOperations.cs#L584) | 601, 609, 649, 662, 673, 682, 689, 694 | 603, 610, 650, 662, 684, 691, 696 | 584 | – |
| [`FacePersonOperations.cs.MergeUnknown`](../src/PCasa.Core/Data/FacePersonOperations.cs#L732) | 743, 756, 760, 767 | 746, 759, 766, 770 | 732 | – |
| [`FacePersonOperations.cs.QueueConfirmedTags`](../src/PCasa.Core/Data/FacePersonOperations.cs#L803) | 803 | 805 | – | – |
| [`FacePersonOperations.cs.ReconcileReviewedResetImages`](../src/PCasa.Core/Data/FacePersonOperations.cs#L847) | 847 | 848 | – | – |
| [`FacePersonOperations.cs.ReconcileGeneratedTags`](../src/PCasa.Core/Data/FacePersonOperations.cs#L875) | 875 | 876 | – | – |
| [`FacePersonOperations.cs.RemoveTagAssignments`](../src/PCasa.Core/Data/FacePersonOperations.cs#L894) | 894, 896, 899 | 898, 901 | – | – |
| [`FacePersonOperations.cs.DeleteEmptyUnknown`](../src/PCasa.Core/Data/FacePersonOperations.cs#L929) | 929 | 933 | – | – |
| [`FaceRegrouping.cs.RequestFollowUp`](../src/PCasa.Core/Data/FaceRegrouping.cs#L20) | 22 | 23 | 20 | – |
| [`FaceRegrouping.cs.TryCompleteFollowUp`](../src/PCasa.Core/Data/FaceRegrouping.cs#L38) | 45 | 46 | 38 | – |
| [`FaceRegrouping.cs.InvalidateSuggestions`](../src/PCasa.Core/Data/FaceRegrouping.cs#L58) | 58 | 61 | – | – |
| [`FaceRegrouping.cs.SuggestBatch`](../src/PCasa.Core/Data/FaceRegrouping.cs#L82) | 97, 140, 147, 197, 212, 259, 265, 274 | 99, 144, 149, 208, 215, 261, 268, 279 | 82 | – |
| [`FaceRegrouping.cs.ReplayCore`](../src/PCasa.Core/Data/FaceRegrouping.cs#L317) | 355, 364, 377, 389 | 361, 372, 383 | 317 | – |
| [`FaceVectorGrouping.cs.Index`](../src/PCasa.Core/Data/FaceVectorGrouping.cs#L62) | 62 | 69 | – | – |
| [`FaceVectorGrouping.cs.InitializeRevision`](../src/PCasa.Core/Data/FaceVectorGrouping.cs#L88) | 88, 97 | 93, 102 | – | – |
| [`FaceVectorGrouping.cs.MaterializeChoice`](../src/PCasa.Core/Data/FaceVectorGrouping.cs#L131) | 131 | – | – | – |
| [`FavoriteRepository.cs.ClearFolder`](../src/PCasa.Core/Data/FavoriteRepository.cs#L54) | 57 | 59 | 54 | – |
| [`FavoriteRepository.cs.Set`](../src/PCasa.Core/Data/FavoriteRepository.cs#L64) | 72, 73 | 76 | 64 | – |
| [`FavoriteRepository.cs.CreateFolder`](../src/PCasa.Core/Data/FavoriteRepository.cs#L159) | 162 | 171 | 159 | – |
| [`FavoriteRepository.cs.Write`](../src/PCasa.Core/Data/FavoriteRepository.cs#L180) | – | 186 | 180 | – |
| [`FavoriteRepository.cs.SynchronizePhysical`](../src/PCasa.Core/Data/FavoriteRepository.cs#L276) | 276, 314, 345, 352 | 353 | 350 | – |
| [`FavoriteRepository.cs.RemoveVirtualFolder`](../src/PCasa.Core/Data/FavoriteRepository.cs#L176) | 176 | – | – | – |
| [`GpsCatalogOperations.cs.Apply`](../src/PCasa.Core/Data/GpsCatalogOperations.cs#L152) | – | – | 152 | – |
| [`GpsCatalogOperations.cs.ApplyRawGpsToCatalog`](../src/PCasa.Core/Data/GpsCatalogOperations.cs#L213) | 218, 233 | 228, 240 | 213 | – |
| [`MediaDerivationRepository.cs.Initialize`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L19) | 19, 63, 68, 72, 87, 99, 106, 111 | 41, 64, 69, 84, 92, 110, 116 | – | – |
| [`MediaDerivationRepository.cs.RebindImportedMove`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L171) | 171 | 185 | – | – |
| [`MediaDerivationRepository.cs.ObservePortable`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L206) | 210, 225, 232, 249, 276, 297, 302 | 206 | – | – |
| [`MediaDerivationRepository.cs.PlanDevelopedFolders`](../src/PCasa.Core/Data/MediaDerivationRepository.cs#L315) | 343 | – | 315 | – |
| [`PersonContactStore.cs.Write`](../src/PCasa.Core/Data/PersonContactStore.cs#L43) | 60 | 68 | 43 | – |
| [`PersonRegister.cs.SetLink`](../src/PCasa.Core/Data/PersonRegister.cs#L66) | 87 | 92 | 66 | – |
| [`PersonRegister.cs.RemoveLink`](../src/PCasa.Core/Data/PersonRegister.cs#L98) | 101 | 104 | 98 | – |
| [`PersonRegister.cs.SetPortrait`](../src/PCasa.Core/Data/PersonRegister.cs#L196) | 200 | 205 | 196 | – |
| [`PersonTagOperations.cs.Set`](../src/PCasa.Core/Data/PersonTagOperations.cs#L25) | 47, 56 | 61 | 25 | – |
| [`PixelHashCatalog.cs.Record`](../src/PCasa.Core/Data/PixelHashCatalog.cs#L22) | 22 | 24 | – | – |
| [`PixelHashCatalog.cs.RetainMetadataRevision`](../src/PCasa.Core/Data/PixelHashCatalog.cs#L30) | 30 | 35 | – | – |
| [`TagCatalogOperations.cs.PublishImportedTags`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L68) | 68, 88, 147 | 79, 100, 156 | – | – |
| [`TagCatalogOperations.cs.ChangeKeywordsLocked`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L385) | 394 | 403 | 385 | – |
| [`TagCatalogOperations.cs.QueueTagEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L431) | 486, 491, 492, 508, 525, 537, 562 | 489, 493, 518, 534, 555, 567 | 431 | – |
| [`TagCatalogOperations.cs.ApplyPendingImageEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L794) | 798, 825, 857, 873 | 800, 836, 865, 883 | 794, 818 | – |
| [`TagCatalogOperations.cs.DiscardPendingImageEdits`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L953) | 993, 1008 | 1003, 1010 | 953 | – |
| [`TagCatalogOperations.cs.IndexMissing`](../src/PCasa.Core/Data/TagCatalogOperations.cs#L1247) | – | – | 1247 | – |
| [`VirtualFolderRepository.cs.Move`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L56) | 65 | 66 | 56 | – |
| [`VirtualFolderRepository.cs.Copy`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L72) | 93, 96, 98 | 95, 97, 99 | 72 | – |
| [`VirtualFolderRepository.cs.ChangeMembership`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L183) | 188, 189 | 192 | 183 | – |
| [`VirtualFolderRepository.cs.DeleteIfUnchanged`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L236) | 241 | 242 | 236 | – |
| [`VirtualFolderRepository.cs.Import`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L318) | 343, 356 | 346, 370 | 318 | – |
| [`VirtualFolderRepository.cs.ResolvePending`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L391) | – | – | 391 | – |
| [`VirtualFolderRepository.cs.ResolvePendingPaths`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L421) | 421 | 428 | – | – |
| [`VirtualFolderRepository.cs.ResolvePendingCore`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L439) | 439 | 451 | – | – |
| [`VirtualFolderRepository.cs.Write`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L456) | – | 461 | 456 | – |
| [`VirtualFolderRepository.cs.Create`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L44) | 44 | – | – | – |
| [`VirtualFolderRepository.cs.Rename`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L51) | 51 | – | – | – |
| [`VirtualFolderRepository.cs.Delete`](../src/PCasa.Core/Data/VirtualFolderRepository.cs#L105) | 105 | – | – | – |
| [`ContentHashService.cs.RecordVerifiedHash`](../src/PCasa.Core/Services/ContentHashService.cs#L72) | 72, 83, 104 | 77, 93, 105 | – | – |
| [`FaceAnalysisScheduler.cs.EnqueueAsync`](../src/PCasa.Core/Services/FaceAnalysisScheduler.cs#L65) | – | – | – | 65 |
| [`FaceAnalysisScheduler.cs.EnqueueSelectedAsync`](../src/PCasa.Core/Services/FaceAnalysisScheduler.cs#L98) | – | – | – | 98 |
| [`FaceDecisionCommitter.cs.CommitCoreAsync`](../src/PCasa.Core/Services/FaceDecisionCommitter.cs#L60) | – | – | – | 60 |
| [`MetadataCatalogRevision.cs.TryAdvanceStamp`](../src/PCasa.Core/Services/MetadataCatalogRevision.cs#L33) | 33, 46, 58, 61 | 44, 54, 65 | – | – |
| [`MetadataCatalogRevision.cs.PublishExifCore`](../src/PCasa.Core/Services/MetadataCatalogRevision.cs#L87) | 87 | 111 | – | – |
