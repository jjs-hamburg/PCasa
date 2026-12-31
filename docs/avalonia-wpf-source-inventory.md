# PCasa Alpha.279 – Quellindex zur Funktionsinventur

Referenz: [5f070fcc](https://github.com/jjs-hamburg/PCasa/commit/5f070fccb7883ff4996e4a8b3e567c1aafe0d0c1).
Vollständiger mechanischer Index der WPF-XAML-Ereignisbindungen, Anwendungs-C#-Dateien und Testquellen. Die semantischen Verträge stehen in der [Verhaltensinventur](avalonia-function-behavior-inventory.md). Dynamisch verdrahtete UI-Funktionen und Code-behind-Zustände müssen zusätzlich anhand der aufgelisteten Quellen abgeglichen werden. Der Index weist keine ausgeführten Tests nach.

## Deklarative WPF-Ereignisbindungen

### App.xaml

| Element | Name/Beschriftung | Ereignis | Handler |
| --- | --- | --- | --- |
| Popup | PART_Popup | Loaded | `MenuPopup_Loaded` |

### BrowseCacheProgressWindow.xaml

| Element | Name/Beschriftung | Ereignis | Handler |
| --- | --- | --- | --- |
| Grid |  | MouseLeftButtonDown | `DialogDrag_MouseLeftButtonDown` |
| Grid |  | MouseMove | `DialogDrag_MouseMove` |
| Grid |  | MouseLeftButtonUp | `DialogDrag_MouseLeftButtonUp` |
| Button | HideButton | Click | `Hide_Click` |

### FolderManagerWindow.xaml

| Element | Name/Beschriftung | Ereignis | Handler |
| --- | --- | --- | --- |
| TreeView | FolderManagerTree | SelectedItemChanged | `FolderManagerTree_SelectedItemChanged` |
| CheckBox | ServerSyncCheckBox | Click | `ServerSync_Click` |
| Button | AddFolderButton | Click | `AddFolder_Click` |
| Button | RemoveFolderButton | Click | `RemoveFolder_Click` |
| Button | CancelButton | Click | `Cancel_Click` |
| Button | OkButton | Click | `Ok_Click` |

### MainWindow.xaml

| Element | Name/Beschriftung | Ereignis | Handler |
| --- | --- | --- | --- |
| Window |  | Loaded | `BackgroundScan_WindowLoaded` |
| Window |  | Closed | `BackgroundScan_WindowClosed` |
| Window |  | PreviewKeyDown | `PhotoViewerWindow_PreviewKeyDown` |
| Button | WorkspaceNewButton | Click | `NewWorkspaceWindow_Click` |
| Button | WorkspaceTileButton | Click | `TileWorkspaceWindows_Click` |
| Button | {loc:Tr Key='Minimieren'} | Click | `WorkspaceMinimize_Click` |
| Button | WorkspaceMaximizeButton | Click | `WorkspaceMaximize_Click` |
| Button | {loc:Tr Key='Schließen'} | Click | `WorkspaceClose_Click` |
| Button | AND | Click | `SearchSyntax_Click` |
| Button | OR | Click | `SearchSyntax_Click` |
| Button | NOT | Click | `SearchSyntax_Click` |
| Button | ( ) | Click | `SearchSyntax_Click` |
| Button | " " | Click | `SearchSyntax_Click` |
| Button | i | Click | `SearchSyntaxHelp_Click` |
| Popup | PART_Popup | Loaded | `MenuPopup_Loaded` |
| MenuItem | {loc:Tr Key='Neues Fenster'} | Click | `NewWorkspaceWindow_Click` |
| MenuItem | {loc:Tr Key='Beenden'} | Click | `FileExit_Click` |
| MenuItem | {loc:Tr Key='Bearbeiten'} | SubmenuOpened | `EditMenu_SubmenuOpened` |
| MenuItem | EditRestoreMenuItem | Click | `UndoRestore_Click` |
| MenuItem | AppearanceSettingsMenuItem | Click | `AppearanceSettings_Click` |
| MenuItem | FaceRecognitionRootMenu | SubmenuOpened | `FaceRecognitionRoot_Opened` |
| MenuItem | FaceRecognizeMenuItem | Click | `FaceRecognitionRootAction_Click` |
| MenuItem | {loc:Tr Key='Alle offenen Aufträge löschen'} | Click | `FaceDiscardAllOpenRequests_Click` |
| MenuItem | {loc:Tr Key='Optionen'} | SubmenuOpened | `OptionalFeaturesMenu_Opened` |
| MenuItem | {loc:Tr Key='Ordnermanager'} | Click | `BrowseFolderManager_Click` |
| MenuItem | LanguageGermanMenu | Click | `AppearanceLanguage_Click` |
| MenuItem | LanguageEnglishMenu | Click | `AppearanceLanguage_Click` |
| MenuItem | CardDavOptionsMenuItem | Click | `CardDavOptions_Click` |
| MenuItem | GedcomOptionsMenuItem | Click | `GedcomOptions_Click` |
| MenuItem | FaceRecognitionOptionsMenuItem | Click | `FaceRecognitionOptions_Click` |
| MenuItem | ExternalEditorsOptionsMenuItem | Click | `ExternalEditorsOptions_Click` |
| MenuItem | {loc:Tr Key='KI-Bildbearbeitung'} | Click | `AiOptions_Click` |
| MenuItem | {loc:Tr Key='Prompt-Editor'} | Click | `PromptLibrary_Click` |
| MenuItem | {loc:Tr Key='Virtuelle Ordner'} | Click | `VirtualFolderOptions_Click` |
| MenuItem | {loc:Tr Key='RAW / Panorama'} | Click | `RawOutputOptions_Click` |
| MenuItem | {loc:Tr Key='Teilen'} | Click | `PhotoShareOptions_Click` |
| MenuItem | {loc:Tr Key='GPX Import'} | Click | `GpxOptions_Click` |
| MenuItem | SlideshowOptionsMenuItem | Click | `SlideshowOptions_Click` |
| MenuItem | TaskManagerMenuItem | Click | `TaskManagerMenu_Click` |
| MenuItem | DatabaseManagementMenuItem | Click | `DatabaseManagementMenu_Click` |
| MenuItem | CheckForUpdatesMenuItem | Click | `HelpCheckForUpdates_Click` |
| MenuItem | AboutPcasaMenuItem | Click | `HelpAbout_Click` |
| Button | SlideshowStartButton | Click | `SlideshowStart_Click` |
| RadioButton | NormalGalleryRadio | Checked | `WorkspaceMode_Changed` |
| RadioButton | PeopleGalleryRadio | Checked | `WorkspaceMode_Changed` |
| RadioButton | FolderTreeViewRadio | Checked | `FolderViewMode_Changed` |
| RadioButton | FolderFlatViewRadio | Checked | `FolderViewMode_Changed` |
| ToggleButton | GalleryInvertSelectionToggle | Checked | `GalleryInvertSelectionToggle_Changed` |
| ToggleButton | GalleryInvertSelectionToggle | Unchecked | `GalleryInvertSelectionToggle_Changed` |
| Button | GalleryAttributeFilterInvertButton | Click | `GalleryAttributeFilterInvert_Click` |
| Button | GalleryAttributeFilterSelectorButton | Click | `GalleryAttributeFilterSelector_Click` |
| MenuItem | GalleryAttributeAllMediaMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributePhotosMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeVideoMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeGpsMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeTagsMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeRawMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeRawDevelopedMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeRawUndevelopedMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributePanoramaSourceMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributePanoramaResultMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryDuplicateMenu | SubmenuOpened | `GalleryDuplicateMenu_Opened` |
| CheckBox | DuplicateFilesChoice | Click | `GalleryDuplicateChoice_Click` |
| CheckBox | DuplicatePixelsChoice | Click | `GalleryDuplicateChoice_Click` |
| CheckBox | DuplicateNamesChoice | Click | `GalleryDuplicateChoice_Click` |
| RadioButton | DuplicateCatalogChoice | Click | `GalleryDuplicateChoice_Click` |
| RadioButton | DuplicateRootChoice | Click | `GalleryDuplicateChoice_Click` |
| RadioButton | DuplicateTreeChoice | Click | `GalleryDuplicateChoice_Click` |
| RadioButton | DuplicateFolderChoice | Click | `GalleryDuplicateChoice_Click` |
| RadioButton | DuplicateCompareChoice | Click | `GalleryDuplicateChoice_Click` |
| Button | DuplicateSearchButton | Click | `GalleryDuplicateSearch_Click` |
| MenuItem | GalleryAttributeDateMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributePeopleMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeFacesMenu | Click | `GalleryAttributeFilterOption_Click` |
| MenuItem | GalleryAttributeImportErrorMenu | Click | `GalleryAttributeFilterOption_Click` |
| Button | GalleryAttributeFilterClearButton | Click | `GalleryAttributeFilterClear_Click` |
| Button | GallerySortSelectorButton | Click | `GallerySortSelector_Click` |
| MenuItem | GallerySortNameMenu | Click | `GallerySort_Click` |
| MenuItem | GallerySortCapturedMenu | Click | `GallerySort_Click` |
| MenuItem | GallerySortCreatedMenu | Click | `GallerySort_Click` |
| MenuItem | GallerySortModifiedMenu | Click | `GallerySort_Click` |
| MenuItem | GallerySortSizeMenu | Click | `GallerySort_Click` |
| MenuItem | GallerySortDimensionsMenu | Click | `GallerySort_Click` |
| Button | GallerySortDirectionButton | Click | `GallerySortDirection_Click` |
| RadioButton | SearchTagsMode | Checked | `SearchMode_Changed` |
| RadioButton | SearchFileNameMode | Checked | `SearchMode_Changed` |
| RadioButton | SearchAllScope | Checked | `TagSearchScope_Changed` |
| RadioButton | SearchTreeScope | Checked | `TagSearchScope_Changed` |
| RadioButton | SearchCurrentScope | Checked | `TagSearchScope_Changed` |
| ToggleButton | GalleryViewFilterToggle | Checked | `GalleryViewFilter_Changed` |
| ToggleButton | GalleryViewFilterToggle | Unchecked | `GalleryViewFilter_Changed` |
| ToggleButton | InvertFilterToggle | Checked | `FilterResultsInversion_Changed` |
| ToggleButton | InvertFilterToggle | Unchecked | `FilterResultsInversion_Changed` |
| TextBox | TagSearchBox | TextChanged | `TagSearchBox_TextChanged` |
| Button | ClearTagSearchButton | Click | `ClearTagSearch_Click` |
| Grid | ViewerToolbar | LayoutUpdated | `ViewerToolbar_LayoutUpdated` |
| Button | ViewerBackButton | Click | `PhotoViewerBack_Click` |
| Button | {loc:Tr Key='Vorheriges Bild'} | Click | `PhotoViewerPrev_Click` |
| Button | {loc:Tr Key='Nächstes Bild'} | Click | `PhotoViewerNext_Click` |
| Button | A | Click | `ViewerSingle_Click` |
| Button | A/A | Click | `ViewerAa_Click` |
| Button | {loc:Tr Key='90° nach links drehen'} | Click | `ViewerRotate_Click` |
| Button | {loc:Tr Key='90° nach rechts drehen'} | Click | `ViewerRotate_Click` |
| Button | EditCompareSingleButton | Click | `EditCompareSingle_Click` |
| Button | EditCompareSideButton | Click | `EditCompareSide_Click` |
| Button | EditCompareSplitButton | Click | `EditCompareSplit_Click` |
| ToggleButton | ViewerFavoriteToggle | Click | `ViewerFavorite_Click` |
| Button | {loc:Tr Key='An Fenster anpassen'} | Click | `PhotoViewerFit_Click` |
| Button | 100 % | Click | `PhotoViewerActualSize_Click` |
| Slider | PhotoZoomSlider | ValueChanged | `PhotoViewerZoom_ValueChanged` |
| Grid | BrowseWorkspaceGrid | SizeChanged | `BrowseWorkspace_SizeChanged` |
| Border | FolderSidebarPanel | SizeChanged | `FolderSidebarPanel_SizeChanged` |
| RadioButton | PeopleFoldersRadio | Checked | `PeopleSidebar_Changed` |
| RadioButton | PeopleRegisterRadio | Checked | `PeopleSidebar_Changed` |
| Button | VirtualDisplayTop | Click | `VirtualDisplayMode_Click` |
| Button | VirtualDisplayFree | Click | `VirtualDisplayMode_Click` |
| Button | VirtualDisplayBottom | Click | `VirtualDisplayMode_Click` |
| Button | FolderExpandAllButton | Click | `FolderExpandAll_Click` |
| Button | FolderCollapseAllButton | Click | `FolderCollapseAll_Click` |
| Button | FolderTreeToggleButton | Click | `FolderTreeToggle_Click` |
| Button | ShowAllFilesystemFoldersButton | Click | `ShowAllFilesystemFolders_Click` |
| TreeView | FoldersTree | PreviewMouseRightButtonDown | `FoldersTree_PreviewMouseRightButtonDown` |
| TreeView | FoldersTree | PreviewMouseRightButtonUp | `FolderTransfer_PreviewMouseRightButtonUp` |
| TreeView | FoldersTree | PreviewQueryContinueDrag | `FolderTransfer_QueryContinueDrag` |
| TreeView | FoldersTree | ContextMenuOpening | `FolderTransfer_ContextMenuOpening` |
| TreeView | FoldersTree | SelectedItemChanged | `BrowseFoldersTree_SelectedItemChanged` |
| TreeView | FoldersTree | PreviewMouseLeftButtonDown | `FoldersTree_PreviewMouseLeftButtonDown` |
| TreeView | FoldersTree | PreviewMouseMove | `FolderTransfer_PreviewMouseMove` |
| TreeView | FoldersTree | PreviewMouseLeftButtonUp | `FolderTransfer_PreviewMouseLeftButtonUp` |
| TreeView | FoldersTree | MouseLeave | `FolderTransfer_MouseLeave` |
| TreeView | FoldersTree | PreviewMouseWheel | `FoldersTree_PreviewMouseWheel` |
| TreeView | FoldersTree | PreviewDragOver | `FolderTreeFiles_DragOver` |
| TreeView | FoldersTree | PreviewDragLeave | `DragTarget_Leave` |
| TreeView | FoldersTree | PreviewDrop | `FolderTreeFiles_Drop` |
| TreeView | FoldersTree | TreeViewItem.Expanded | `FoldersTree_ExpansionChanged` |
| TreeView | FoldersTree | TreeViewItem.Collapsed | `FoldersTree_ExpansionChanged` |
| ContextMenu |  | Opened | `FoldersTree_ContextMenuOpened` |
| MenuItem | ContextAddToPcasaMenuItem | Click | `BrowseAddFolder_Click` |
| MenuItem | {loc:Tr Key='Aktuellen Ordner einlesen / aktualisieren'} | Click | `BrowseScanCurrentFolder_Click` |
| MenuItem | {loc:Tr Key='Ordnerinformationen'} | Click | `FolderContext_Info_Click` |
| MenuItem | ContextFavoriteFolderMenuItem | Click | `FavoriteFolderContext_Click` |
| MenuItem | ContextCreateVirtualFolderMenuItem | Click | `CreateVirtualFolderContext_Click` |
| MenuItem | ContextLinkDevelopmentsMenuItem | Click | `FolderContext_LinkDevelopments_Click` |
| MenuItem | ContextRenameFolderMenuItem | Click | `FolderContext_Rename_Click` |
| MenuItem | ContextCutFolderMenuItem | Click | `FolderTransfer_Cut_Click` |
| MenuItem | ContextCopyFolderMenuItem | Click | `FolderTransfer_Copy_Click` |
| MenuItem | ContextPasteFolderMenuItem | Click | `FolderTransfer_Paste_Click` |
| MenuItem | ContextRemoveFromPcasaMenuItem | Click | `FolderContext_Exclude_Click` |
| MenuItem | {loc:Tr Key='Neuen Unterordner anlegen …'} | Click | `FolderContext_CreateDirectory_Click` |
| MenuItem | {loc:Tr Key='In neuem Fenster öffnen'} | Click | `FolderContext_OpenWorkspace_Click` |
| MenuItem | {loc:Tr Key='In Windows Explorer öffnen'} | Click | `FolderContext_OpenExplorer_Click` |
| MenuItem | {loc:Tr Key='Ordner auf Datenträger löschen …'} | Click | `FolderContext_DeletePhysicalDirectory_Click` |
| TreeView | FlatFoldersTree | PreviewMouseRightButtonDown | `FlatFoldersTree_PreviewMouseRightButtonDown` |
| TreeView | FlatFoldersTree | SelectedItemChanged | `BrowseFoldersTree_SelectedItemChanged` |
| TreeView | FlatFoldersTree | PreviewMouseLeftButtonDown | `FoldersTree_PreviewMouseLeftButtonDown` |
| TreeView | FlatFoldersTree | PreviewMouseLeftButtonUp | `FolderTransfer_PreviewMouseLeftButtonUp` |
| TreeView | FlatFoldersTree | PreviewMouseMove | `FolderTransfer_PreviewMouseMove` |
| TreeView | FlatFoldersTree | MouseLeave | `FolderTransfer_MouseLeave` |
| TreeView | FlatFoldersTree | PreviewDragOver | `FolderTreeFiles_DragOver` |
| TreeView | FlatFoldersTree | PreviewDragLeave | `DragTarget_Leave` |
| TreeView | FlatFoldersTree | PreviewDrop | `FolderTreeFiles_Drop` |
| Border | PersonSelectionPanel | Drop | `PersonSelection_Drop` |
| Button |  | Click | `PersonSelectionClear_Click` |
| TabControl | EditorToolTabs | SelectionChanged | `EditorTabs_SelectionChanged` |
| Hyperlink |  | Click | `ExternalEditorsOptions_Click` |
| Button | ExternalSessionStopButton | Click | `ExternalSessionStop_Click` |
| GridSplitter | FolderSidebarSplitter | DragStarted | `WorkspaceSplitter_DragStarted` |
| GridSplitter | FolderSidebarSplitter | DragCompleted | `WorkspaceSplitter_DragCompleted` |
| RadioButton | PersonOverviewTab | Checked | `PersonViewTab_Changed` |
| RadioButton | PersonPhotosTab | Checked | `PersonViewTab_Changed` |
| RadioButton | PersonFamilyTab | Checked | `PersonViewTab_Changed` |
| Grid |  | SizeChanged | `BrowseGalleryViewport_SizeChanged` |
| Button | GalleryRotateLeftButton | Click | `GalleryRotateLeft_Click` |
| Button | GalleryRotateRightButton | Click | `GalleryRotateRight_Click` |
| ToggleButton | GalleryFavoriteToggle | Click | `GalleryFavorite_Click` |
| ContextMenu |  | Opened | `GalleryFavoriteMenu_Opened` |
| MenuItem | {loc:Tr Key='Favoriten in diesem Ordner löschen'} | Click | `ClearFolderFavorites_Click` |
| ToggleButton | GalleryRememberPositionToggle | Checked | `GalleryRememberPosition_Changed` |
| ToggleButton | GalleryRememberPositionToggle | Unchecked | `GalleryRememberPosition_Changed` |
| Button | GalleryReturnToRememberedButton | Click | `GalleryReturnToRemembered_Click` |
| Button | GalleryReturnToDepartureButton | Click | `GalleryReturnToDeparture_Click` |
| Button | GalleryNavigateFolderStartButton | Click | `GalleryNavigate_Click` |
| Button | GalleryNavigateFolderEndButton | Click | `GalleryNavigate_Click` |
| Button | GalleryNavigatePreviousFolderButton | Click | `GalleryNavigate_Click` |
| Button | GalleryNavigateNextFolderButton | Click | `GalleryNavigate_Click` |
| Button | GalleryNavigateGalleryStartButton | Click | `GalleryNavigate_Click` |
| Button | GalleryNavigateGalleryEndButton | Click | `GalleryNavigate_Click` |
| Button | CaptureTransferAll | Click | `CaptureTransferAll_Click` |
| Button | CaptureTransferClose | Click | `CaptureTransferClose_Click` |
| Button | DuplicateKeepPresetButton | Click | `DuplicateKeepPreset_Click` |
| MenuItem | {loc:Tr Key='Kürzesten Dateinamen behalten'} | Click | `DuplicateKeepShortest_Click` |
| MenuItem | {loc:Tr Key='Ordner behalten'} | Click | `DuplicateKeepDirectories_Click` |
| MenuItem | {loc:Tr Key='Auswahl zurücksetzen'} | Click | `DuplicateKeepReset_Click` |
| Button | DuplicateKeepDeleteButton | Click | `DuplicateKeepDelete_Click` |
| ScrollViewer | BrowseScrollViewer | PreviewMouseWheel | `BrowseScrollViewer_PreviewMouseWheel` |
| ScrollViewer | BrowseScrollViewer | ScrollChanged | `BrowseScrollViewer_ScrollChanged` |
| BrowseGallerySurface | BrowseSurface | Loaded | `BrowseSurface_Loaded` |
| BrowseGallerySurface | BrowseSurface | DragOver | `GalleryFiles_DragOver` |
| BrowseGallerySurface | BrowseSurface | DragLeave | `DragTarget_Leave` |
| BrowseGallerySurface | BrowseSurface | Drop | `GalleryFiles_Drop` |
| PicasaGalleryScrollBar | PicasaGalleryScrollBar | Loaded | `PicasaGalleryScrollBar_Loaded` |
| GridSplitter | ManualFaceSplitter | DragCompleted | `ManualFaceSplitter_DragCompleted` |
| Slider | ManualFaceSizeSlider | ValueChanged | `ManualFaceSizeSlider_ValueChanged` |
| CheckBox | ManualFaceBoundsToggle | Checked | `ManualFaceBoundsToggle_Changed` |
| CheckBox | ManualFaceBoundsToggle | Unchecked | `ManualFaceBoundsToggle_Changed` |
| CheckBox | ManualFaceGroupToggle | Checked | `ManualFaceGroupToggle_Changed` |
| CheckBox | ManualFaceGroupToggle | Unchecked | `ManualFaceGroupToggle_Changed` |
| Button | ManualFaceCloseButton | Click | `CloseManualFaceReview_Click` |
| Button | ManualFaceConfirmButton | PreviewDragOver | `ManualFaceDragOver` |
| Button | ManualFaceConfirmButton | PreviewDrop | `ManualFaceActionDrop` |
| Button | ManualFaceConfirmButton | Click | `ManualFaceConfirm_Click` |
| Button | ManualFaceAssignButton | PreviewDragOver | `ManualFaceDragOver` |
| Button | ManualFaceAssignButton | PreviewDrop | `ManualFaceActionDrop` |
| Button | ManualFaceAssignButton | Click | `ManualFaceAssign_Click` |
| Button | ManualFaceRejectButton | PreviewDragOver | `ManualFaceDragOver` |
| Button | ManualFaceRejectButton | PreviewDrop | `ManualFaceActionDrop` |
| Button | ManualFaceRejectButton | Click | `ManualFaceReject_Click` |
| Button | ManualFaceIgnoreButton | PreviewDragOver | `ManualFaceDragOver` |
| Button | ManualFaceIgnoreButton | PreviewDrop | `ManualFaceActionDrop` |
| Button | ManualFaceIgnoreButton | Click | `ManualFaceIgnore_Click` |
| Button | ManualFaceDeleteButton | PreviewDragOver | `ManualFaceDragOver` |
| Button | ManualFaceDeleteButton | PreviewDrop | `ManualFaceActionDrop` |
| Button | ManualFaceDeleteButton | Click | `ManualFaceDelete_Click` |
| Button | ManualFaceIgnoreAllButton | Click | `ManualFaceIgnoreAll_Click` |
| FaceReviewListBox | ManualFaceReviewList | PreviewDragOver | `ManualFaceDragOver` |
| FaceReviewListBox | ManualFaceReviewList | PreviewDrop | `ManualFaceGroupDrop` |
| FaceReviewListBox | ManualFaceReviewList | PreviewDragLeave | `ManualFaceDragLeave` |
| FaceReviewListBox | ManualFaceReviewList | PreviewKeyDown | `ManualFaceGroupingKeyDown` |
| FaceReviewListBox | ManualFaceReviewList | SelectionChanged | `ManualFaceReviewList_SelectionChanged` |
| FaceReviewShadowImage |  | Loaded | `ManualFacePreview_Loaded` |
| FaceReviewShadowImage |  | DataContextChanged | `ManualFacePreview_DataContextChanged` |
| FaceReviewShadowImage |  | Unloaded | `ManualFacePreview_Unloaded` |
| Grid | PhotoViewerPanel | PreviewKeyDown | `PhotoViewerPanel_PreviewKeyDown` |
| Grid | PhotoViewerPanel | PreviewMouseWheel | `PhotoViewerPanel_PreviewMouseWheel` |
| Grid | PhotoViewerPanel | ManipulationStarting | `PhotoViewer_ManipulationStarting` |
| Grid | PhotoViewerPanel | ManipulationDelta | `PhotoViewer_ManipulationDelta` |
| Grid | PhotoViewerPanel | PreviewMouseLeftButtonDown | `PhotoViewerPanel_MouseLeftButtonDown` |
| Grid | PhotoViewerPanel | PreviewMouseLeftButtonUp | `PhotoViewerPan_MouseLeftButtonUp` |
| Grid | PhotoViewerPanel | PreviewMouseMove | `PhotoViewerPan_MouseMove` |
| Grid | PhotoViewerPanel | MouseRightButtonDown | `PhotoViewerPanel_MouseRightButtonDown` |
| ScrollViewer | PhotoViewerScroller | SizeChanged | `PhotoViewerViewport_SizeChanged` |
| ScrollViewer | PhotoViewerScroller | ScrollChanged | `PhotoViewerScroller_ScrollChanged` |
| Grid | EditCompareSidePanel | SizeChanged | `EditCompareSwipe_SizeChanged` |
| Grid | EditCompareSwipePanel | SizeChanged | `EditCompareSwipe_SizeChanged` |
| Thumb | EditCompareSplitHandle | DragStarted | `EditCompareSplit_DragStarted` |
| Thumb | EditCompareSplitHandle | DragDelta | `EditCompareSplit_DragDelta` |
| Thumb | EditCompareSplitHandle | DragCompleted | `EditCompareSplit_DragCompleted` |
| Grid | ComparisonPanel | PreviewMouseLeftButtonUp | `ComparisonPanel_PreviewMouseLeftButtonUp` |
| Hyperlink |  | Click | `BrowseFolderManager_Click` |
| ScrollViewer | PersonInformationScroll | ScrollChanged | `PersonInformationScroll_ScrollChanged` |
| ScrollViewer | PersonInformationScroll | PreviewMouseWheel | `PersonInformationScroll_PreviewMouseWheel` |
| GridSplitter | InfoSidebarSplitter | DragStarted | `WorkspaceSplitter_DragStarted` |
| GridSplitter | InfoSidebarSplitter | DragCompleted | `WorkspaceSplitter_DragCompleted` |
| Button | GpsExpandButton | Click | `GpsExpand_Click` |
| Button | GpsFullscreenButton | Click | `GpsFullscreen_Click` |
| Button | PreviousSidebarButton | Click | `CycleSidebar_Click` |
| Button | NextSidebarButton | Click | `CycleSidebar_Click` |
| Button | CloseSidebarButton | Click | `CloseSidebar_Click` |
| Button | GpsCopyButton | Click | `GpsCopy_Click` |
| TextBox | GpsPlaceSearchBox | KeyDown | `GpsPlaceSearch_KeyDown` |
| TextBox | GpsPlaceSearchBox | TextChanged | `GpsPlaceSearch_TextChanged` |
| Button | GpsPlaceSearchClearButton | Click | `GpsPlaceSearchClear_Click` |
| Button | GpsPlaceSearchButton | Click | `GpsPlaceSearch_Click` |
| ListBox | GpsPlaceResults | PreviewMouseLeftButtonUp | `GpsPlaceResults_PreviewMouseLeftButtonUp` |
| ListBox | GpsPlaceResults | KeyDown | `GpsPlaceResults_KeyDown` |
| ToggleButton | GpsPickPositionToggle | Checked | `GpsPickPosition_Changed` |
| ToggleButton | GpsPickPositionToggle | Unchecked | `GpsPickPosition_Changed` |
| Button | GpsReplaceButton | Click | `GpsPaste_Click` |
| Button | GpsRemoveButton | Click | `GpsRemove_Click` |
| ToggleButton | GpsFilmstripToggle | Checked | `GpsFilmstripToggle_Changed` |
| ToggleButton | GpsFilmstripToggle | Unchecked | `GpsFilmstripToggle_Changed` |
| ToggleButton | GpsGpxToggle | Checked | `GpsGpxToggle_Changed` |
| ToggleButton | GpsGpxToggle | Unchecked | `GpsGpxToggle_Changed` |
| Button | GpsShowAreaButton | Click | `GpsShowArea_Click` |
| Button | GpsClearAreaButton | Click | `GpsClearArea_Click` |
| Button | GpsGoogleButton | Click | `GpsGoogle_Click` |
| Button | GpsProviderButton | Click | `GpsProviderButton_Click` |
| Button | GpsPhotoCloseButton | Click | `GpsPhotoClose_Click` |
| Button | {loc:Tr Key='Foto anzeigen'} | Click | `GpsPhotoOpen_Click` |
| Button | GpsProviderGetKeyButton | Click | `GpsProviderGetKey_Click` |
| Button | {loc:Tr Key='Entfernen'} | Click | `GpsProviderDelete_Click` |
| Button | {loc:Tr Key='Abbruch'} | Click | `GpsProviderCancel_Click` |
| Button | OK | Click | `GpsProviderSave_Click` |
| Button | GpsGpxToGalleryButton | Click | `GpsGpxToGallery_Click` |
| ListBox | GpsGpxList | SelectionChanged | `GpsGpx_SelectionChanged` |
| ListBox | GpsGpxList | SizeChanged | `GpsGpx_SizeChanged` |
| ToggleButton | GpsFilmstripFreezeToggle | Checked | `GpsFilmstripFreeze_Changed` |
| ToggleButton | GpsFilmstripFreezeToggle | Unchecked | `GpsFilmstripFreeze_Changed` |
| ListBox | GpsFilmstripList | PreviewKeyDown | `GpsFilmstrip_PreviewKeyDown` |
| ListBox | GpsFilmstripList | SelectionChanged | `GpsFilmstrip_SelectionChanged` |
| ListBox | GpsFilmstripList | MouseLeftButtonUp | `GpsFilmstrip_MouseLeftButtonUp` |
| ListBox | GpsFilmstripList | MouseDoubleClick | `GpsFilmstrip_MouseDoubleClick` |
| ListBox | GpsFilmstripList | PreviewMouseWheel | `GpsFilmstrip_PreviewMouseWheel` |
| ListBox | GpsFilmstripList | ScrollViewer.ScrollChanged | `GpsFilmstrip_ScrollChanged` |
| Button | GpsFilmstripToGalleryButton | Click | `GpsFilmstripToGallery_Click` |
| Button | TagAddButton | Click | `TagAdd_Click` |
| TextBox | TagEntryBox | TextChanged | `TagEntry_TextChanged` |
| TextBox | TagEntryBox | PreviewKeyDown | `TagEntry_KeyDown` |
| Button | TagEntryClearButton | Click | `TagEntryClear_Click` |
| ListBox | TagSuggestionsList | PreviewMouseLeftButtonUp | `TagSuggestion_MouseUp` |
| ListBox | TagSuggestionsList | PreviewKeyDown | `TagEntry_KeyDown` |
| RadioButton | TagLogicOr | Checked | `TagLogic_Changed` |
| RadioButton | TagLogicAnd | Checked | `TagLogic_Changed` |
| Button | TagDraftCancelButton | Click | `TagDraftCancel_Click` |
| Button | TagDraftOkButton | Click | `TagDraftOk_Click` |
| Grid | GpsFullscreenImageOverlay | MouseLeftButtonUp | `GpsFullscreenImageOverlay_Click` |
| TextBlock | StatusText | MouseLeftButtonUp | `BrowseStatus_Click` |
| Slider | ThumbnailSizeSlider | Loaded | `CompactThumbnailSlider_Loaded` |
| Slider | ThumbnailSizeSlider | ValueChanged | `BrowseThumbnailSizeSlider_ValueChanged` |
| Slider | ThumbnailSpacingSlider | Loaded | `CompactThumbnailSlider_Loaded` |
| Slider | ThumbnailSpacingSlider | ValueChanged | `ThumbnailSpacingSlider_ValueChanged` |
| Button | GedcomFitButton | Click | `GedcomFit_Click` |
| Button | CompareAbButton | Click | `CompareAb_Click` |
| Button | FolderSidebarToggleButton | Click | `FolderSidebarToggle_Click` |
| Button | TagSidebarButton | Click | `SidebarMode_Click` |
| Button | GpsSidebarButton | Click | `SidebarMode_Click` |
| Button | InfoSidebarButton | Click | `SidebarMode_Click` |

## Anwendungsquellen (alle C#-Dateien)

- `AiOptionsWindow.cs`
- `AiPromptWindow.cs`
- `App.xaml.cs`
- `AppearanceSettingsWindow.cs`
- `BrowseCacheProgressWindow.xaml.cs`
- `CardDavOptionsWindow.cs`
- `CardDavPersonWindow.cs`
- `Controls/AiBalanceButton.cs`
- `Controls/BrowseGallerySurface.Gifs.cs`
- `Controls/BrowseGallerySurface.RectangleSelection.cs`
- `Controls/BrowseGallerySurface.cs`
- `Controls/FaceReviewWrapPanel.cs`
- `Controls/PcasaCapsuleButton.cs`
- `Controls/PhotoZoomNavigator.cs`
- `Controls/PicasaGalleryScrollBar.cs`
- `Controls/StraightenGridOverlay.cs`
- `Controls/ThumbnailStatusIconOverlay.cs`
- `Data/BrowseCacheRepository.cs`
- `Data/BrowseThumbnailProfileRepository.cs`
- `Data/CatalogChanges.cs`
- `Data/FolderManagerSelection.cs`
- `Data/FolderManagerSelectionService.cs`
- `Data/FolderRepository.cs`
- `Data/GalleryProjectionStore.cs`
- `Data/GpsMetadataRepository.cs`
- `Data/GpsSourceIntegrityAudit.cs`
- `Data/ImageCatalogRepository.cs`
- `Data/ImageTagRepository.cs`
- `Data/ImageViewerRepository.cs`
- `Data/LocalDatabase.cs`
- `Data/OriginalWriteFailureRepository.cs`
- `DatabaseMaintenanceProgressWindow.cs`
- `DatabaseManagementWindow.cs`
- `DialogInteraction.cs`
- `ExternalEditorsWindow.cs`
- `ExternalVideoReviewWindow.cs`
- `FacePreviewReader.cs`
- `FaceReviewPhotoWindow.cs`
- `FolderManagerWindow.xaml.cs`
- `GalleryTexturePickerWindow.cs`
- `GedcomFamilyGraph.cs`
- `GedcomNavigationFocus.cs`
- `GedcomOptionsWindow.cs`
- `GedcomPersonWindow.cs`
- `GedcomReverseLinkWindow.cs`
- `GpxImportPreviewWindow.cs`
- `GpxOptionsWindow.cs`
- `MainWindow.AdvancedTone.cs`
- `MainWindow.Ai.cs`
- `MainWindow.AllFolders.cs`
- `MainWindow.Appearance.cs`
- `MainWindow.AutoImage.cs`
- `MainWindow.BackgroundScan.cs`
- `MainWindow.BrowseGallery.cs`
- `MainWindow.CaptureDates.cs`
- `MainWindow.CaptureTransfer.cs`
- `MainWindow.Comparison.cs`
- `MainWindow.ContactSync.cs`
- `MainWindow.Crop.cs`
- `MainWindow.Database.cs`
- `MainWindow.DuplicateKeep.cs`
- `MainWindow.DurableExternalWrites.cs`
- `MainWindow.DurableGalleryTransfer.cs`
- `MainWindow.DurableImagePublish.cs`
- `MainWindow.EditComparison.cs`
- `MainWindow.EditSession.cs`
- `MainWindow.EditorPanels.cs`
- `MainWindow.ExternalEditors.cs`
- `MainWindow.FacePreviews.cs`
- `MainWindow.FaceRecognition.cs`
- `MainWindow.FaceRegionWrites.cs`
- `MainWindow.FaceWorkMenu.cs`
- `MainWindow.FavoriteFolders.cs`
- `MainWindow.Favorites.cs`
- `MainWindow.FolderContext.cs`
- `MainWindow.FolderCounts.cs`
- `MainWindow.FolderInlineRename.cs`
- `MainWindow.FolderRemoval.cs`
- `MainWindow.FolderStatus.cs`
- `MainWindow.FolderTransfer.cs`
- `MainWindow.FolderViewModes.cs`
- `MainWindow.GalleryAppearance.cs`
- `MainWindow.GalleryAttributeFilter.cs`
- `MainWindow.GalleryBookmarks.cs`
- `MainWindow.GalleryDateFilter.cs`
- `MainWindow.GalleryDragDrop.cs`
- `MainWindow.GalleryFaceCorrection.cs`
- `MainWindow.GalleryFileOperations.cs`
- `MainWindow.GalleryHousekeeping.cs`
- `MainWindow.GalleryInformation.cs`
- `MainWindow.GalleryInput.cs`
- `MainWindow.GalleryNavigation.cs`
- `MainWindow.GalleryPersonFilter.cs`
- `MainWindow.GalleryRotation.cs`
- `MainWindow.GalleryScrollbar.cs`
- `MainWindow.GallerySorting.cs`
- `MainWindow.GedcomZoom.cs`
- `MainWindow.GifViewer.cs`
- `MainWindow.GpsClipboard.cs`
- `MainWindow.GpsEdit.cs`
- `MainWindow.GpsFilmstrip.cs`
- `MainWindow.GpsFullscreenImage.cs`
- `MainWindow.GpsMap.cs`
- `MainWindow.Gpx.cs`
- `MainWindow.Help.cs`
- `MainWindow.ImageContext.cs`
- `MainWindow.InfoBatch.cs`
- `MainWindow.InfoDates.cs`
- `MainWindow.InitialScan.cs`
- `MainWindow.LiveGalleryCommit.cs`
- `MainWindow.ManualFaceReview.cs`
- `MainWindow.ManualFolderScan.cs`
- `MainWindow.MediaDerivations.cs`
- `MainWindow.MenuPlacement.cs`
- `MainWindow.Panorama.cs`
- `MainWindow.PendingShutdown.cs`
- `MainWindow.PeopleWorkspace.cs`
- `MainWindow.PersonRegister.cs`
- `MainWindow.PersonView.cs`
- `MainWindow.PhotoViewer.cs`
- `MainWindow.PortableDerivations.cs`
- `MainWindow.RegexHelp.cs`
- `MainWindow.Rename.cs`
- `MainWindow.SaveConflicts.cs`
- `MainWindow.ScanFolderDiscovery.cs`
- `MainWindow.Slideshow.cs`
- `MainWindow.StartupViewport.cs`
- `MainWindow.Tags.cs`
- `MainWindow.TaskManager.cs`
- `MainWindow.Undo.cs`
- `MainWindow.VirtualFolders.cs`
- `MainWindow.VirtualGallery.cs`
- `MainWindow.VirtualPlacement.cs`
- `MainWindow.WorkspaceLayout.cs`
- `MainWindow.WorkspaceWindows.cs`
- `MainWindow.WriteErrors.cs`
- `MainWindow.xaml.cs`
- `Models/BrowseThumbnail.cs`
- `Models/CatalogImage.cs`
- `Models/FolderTreeNode.cs`
- `Models/MonitoredFolder.cs`
- `PanoramaProgramWindow.cs`
- `PcasaAboutWindow.cs`
- `PcasaDialog.cs`
- `PersonContactPanel.cs`
- `PersonPhotoCropWindow.cs`
- `PersonPortraitPickerWindow.cs`
- `PhotoShareWindow.cs`
- `RawOutputWindow.cs`
- `Services/AdaptiveMetadataWriteTimeout.cs`
- `Services/AiSettings.cs`
- `Services/BackgroundFolderMonitor.cs`
- `Services/BackgroundScanSettings.cs`
- `Services/BrowseCacheBuilder.cs`
- `Services/BrowseThumbnailPageCache.cs`
- `Services/CalmDialogScroll.cs`
- `Services/CardDavSettings.cs`
- `Services/CatalogInventoryCheck.cs`
- `Services/CatalogRemovalService.cs`
- `Services/CatalogRenameService.cs`
- `Services/DatabaseMaintenance.cs`
- `Services/Direct3DSlideshowHost.cs`
- `Services/Direct3DSlideshowSurface.cs`
- `Services/DuplicateGallery.cs`
- `Services/DuplicateKeepSelection.cs`
- `Services/DurableGalleryTransferJournal.cs`
- `Services/DurablePackageJournal.cs`
- `Services/EditableImageFormats.cs`
- `Services/ExifDateMetadata.cs`
- `Services/ExifOrientation.cs`
- `Services/ExifToolKeywordWriter.cs`
- `Services/ExifToolProcessRegistry.cs`
- `Services/ExternalCopyNames.cs`
- `Services/ExternalEditTransaction.cs`
- `Services/ExternalEditorIconStore.cs`
- `Services/ExternalEditorSettings.cs`
- `Services/ExternalProgramShellDrop.cs`
- `Services/ExternalResultMetadata.cs`
- `Services/FileLockDiagnostics.cs`
- `Services/FilenameCaptureDateWriter.cs`
- `Services/FolderExclusionRules.cs`
- `Services/FolderExclusionService.cs`
- `Services/FolderPathDisplay.cs`
- `Services/FolderScanStatusTracker.cs`
- `Services/FolderScanner.cs`
- `Services/FolderTreeCopyService.cs`
- `Services/FolderTreeDisplaySettings.cs`
- `Services/FolderTreeNavigation.cs`
- `Services/FolderTreeThumbnailImage.cs`
- `Services/FolderTreeThumbnailService.cs`
- `Services/ForegroundReadService.cs`
- `Services/GalleryCatalogReader.cs`
- `Services/GalleryFolderOrdering.cs`
- `Services/GallerySearchNavigationSession.cs`
- `Services/GallerySelection.cs`
- `Services/GalleryTextureLibrary.cs`
- `Services/GedcomSettings.cs`
- `Services/GifPlayback.cs`
- `Services/GpsGeographicClusterer.cs`
- `Services/GpsMapProvider.cs`
- `Services/GpxTrackReader.cs`
- `Services/ImageExifReader.cs`
- `Services/ImageViewerLoader.cs`
- `Services/JpegCropWriter.cs`
- `Services/JpegGpsPatchPrototype.cs`
- `Services/JpegMetadataOriginalWriter.cs`
- `Services/JpegMpfStagedWriter.cs`
- `Services/JpegSmbCopyChunkPrototype.cs`
- `Services/JpegTagBenchmarkRunner.cs`
- `Services/JpegTagRewritePrototype.cs`
- `Services/LargeGeometryEdit.cs`
- `Services/LargeToneEdit.cs`
- `Services/LatestViewRequest.cs`
- `Services/OriginalFileMutationReceipts.cs`
- `Services/PCasaDiagnostics.cs`
- `Services/PCasaScheduler.cs`
- `Services/PackagedExternalProgram.cs`
- `Services/PackedThumbnailReader.cs`
- `Services/PackedThumbnailStore.cs`
- `Services/PanoramaTransaction.cs`
- `Services/PathClassifier.cs`
- `Services/PcasaDataPaths.cs`
- `Services/PcasaTypography.cs`
- `Services/PersonExternalSources.cs`
- `Services/PhotoEditMasks.cs`
- `Services/PhotoEditSession.cs`
- `Services/PhotoSequence.cs`
- `Services/PhotoViewerServices.cs`
- `Services/PhotoViewerSettings.cs`
- `Services/PngTransparency.cs`
- `Services/PsdCompositePreview.cs`
- `Services/RawDevelopment.cs`
- `Services/RawImageSource.cs`
- `Services/ScanSourceSnapshot.cs`
- `Services/SchedulerTaskOrderStore.cs`
- `Services/SchedulerTaskPackage.cs`
- `Services/SchedulerTaskView.cs`
- `Services/SeededMaskSegmentation.cs`
- `Services/ServerSideFileMover.cs`
- `Services/ShellFolderDrag.cs`
- `Services/SidebarInfoRequestGate.cs`
- `Services/SkyHorizonDetector.cs`
- `Services/SlideshowSettings.cs`
- `Services/SourceAvailabilityGate.cs`
- `Services/SourceFileLocks.cs`
- `Services/SourceFilePresence.cs`
- `Services/TagEditDraft.cs`
- `Services/ThumbnailCache.cs`
- `Services/ThumbnailImageLoader.cs`
- `Services/ThumbnailRefreshProjection.cs`
- `Services/UiLanguage.cs`
- `Services/UndoHistoryService.cs`
- `Services/VideoFormats.cs`
- `Services/VideoFrameFallback.cs`
- `Services/VideoThumbnailSource.cs`
- `Services/ViewerImageGeometry.cs`
- `Services/VirtualAlbumPlacement.cs`
- `Services/WindowsShellTransfer.cs`
- `ShutdownProgressWindow.xaml.cs`
- `SlideshowSettingsWindow.cs`
- `SlideshowWindow.cs`
- `TaskManagerWindow.cs`
- `UndoCompareWindow.cs`
- `UndoOptionsWindow.cs`
- `UpdateDownloadWindow.cs`
- `VideoPlayerWindow.cs`

## Regressionsquellen (alle Testdateien)

- `tests/PCasa.CatalogTests/CopyConsolidationRegression.cs`
- `tests/PCasa.CatalogTests/DurablePauseFlow.cs`
- `tests/PCasa.CatalogTests/GpxRegressionTests.cs`
- `tests/PCasa.CatalogTests/Program.cs`
- `tests/PCasa.CatalogTests/PsdPreviewCacheRegression.cs`
- `tests/PCasa.CatalogTests/RenameFlow.cs`
- `tests/PCasa.CatalogTests/SpatialToneQualityTests.cs`
- `tests/PCasa.CoreTests/AiIntegrationTests.cs`
- `tests/PCasa.CoreTests/CardDavClientTests.cs`
- `tests/PCasa.CoreTests/CardDavVCardTests.cs`
- `tests/PCasa.CoreTests/DatabaseBackupSettingsTests.cs`
- `tests/PCasa.CoreTests/FaceFolderPolicyTests.cs`
- `tests/PCasa.CoreTests/FaceGroupingTests.cs`
- `tests/PCasa.CoreTests/FacePersonOperationsTests.cs`
- `tests/PCasa.CoreTests/FaceReanalysisTests.cs`
- `tests/PCasa.CoreTests/FaceSchedulerAdmissionTests.cs`
- `tests/PCasa.CoreTests/GedcomDocumentTests.cs`
- `tests/PCasa.CoreTests/ImageSaveFailureTests.cs`
- `tests/PCasa.CoreTests/InitialImportCheckpointTests.cs`
- `tests/PCasa.CoreTests/IntelFacePipelineTests.cs`
- `tests/PCasa.CoreTests/LargestThumbnailMigrationTests.cs`
- `tests/PCasa.CoreTests/MediaDerivationFlow.cs`
- `tests/PCasa.CoreTests/PersonCatalogUpgradeTests.cs`
- `tests/PCasa.CoreTests/PhotoShareSettingsTests.cs`
- `tests/PCasa.CoreTests/PixelHashMigrationTests.cs`
- `tests/PCasa.CoreTests/PortableNativeImagingRegression.cs`
- `tests/PCasa.CoreTests/PortablePsdRegression.cs`
- `tests/PCasa.CoreTests/Program.cs`
- `tests/PCasa.CoreTests/VirtualFolderTests.cs`
- `tests/PCasa.CoreTests/XmpFaceRegionTests.cs`
- `tests/PCasa.SchemaUpgradeProbe/Program.cs`
- `tests/PCasa.WindowSmokeTests/AiDialogFlow.cs`
- `tests/PCasa.WindowSmokeTests/Alpha266GalleryFlow.cs`
- `tests/PCasa.WindowSmokeTests/Alpha58DurableFlow.cs`
- `tests/PCasa.WindowSmokeTests/Alpha58WindowSmoke.cs`
- `tests/PCasa.WindowSmokeTests/BackupRestoreOptionsFlow.cs`
- `tests/PCasa.WindowSmokeTests/CardDavSettingsFlow.cs`
- `tests/PCasa.WindowSmokeTests/ChromiumCreditsFlow.cs`
- `tests/PCasa.WindowSmokeTests/CropFlow.cs`
- `tests/PCasa.WindowSmokeTests/ExternalEditSmokeFlow.cs`
- `tests/PCasa.WindowSmokeTests/ExternalEditorConfigurationFlow.cs`
- `tests/PCasa.WindowSmokeTests/FolderAddFlow.cs`
- `tests/PCasa.WindowSmokeTests/FolderPathDisplayFlow.cs`
- `tests/PCasa.WindowSmokeTests/FolderRemovalFlow.cs`
- `tests/PCasa.WindowSmokeTests/GalleryFileOperationFlow.cs`
- `tests/PCasa.WindowSmokeTests/GlobalTaskOrderFlow.cs`
- `tests/PCasa.WindowSmokeTests/LocalizationFlow.cs`
- `tests/PCasa.WindowSmokeTests/ManualFaceReviewFlow.cs`
- `tests/PCasa.WindowSmokeTests/PersonRegisterFlow.cs`
- `tests/PCasa.WindowSmokeTests/Program.cs`
- `tests/PCasa.WindowSmokeTests/ProgressPlacementContract.cs`
- `tests/PCasa.WindowSmokeTests/PsdCompositeSmokeFlow.cs`
- `tests/PCasa.WindowSmokeTests/TagFlow.cs`
- `tests/PCasa.WindowSmokeTests/TaskManagerFlow.cs`
- `tests/PCasa.WindowSmokeTests/TypographyContract.cs`
- `tests/gps-map-overlay.test.cjs`
