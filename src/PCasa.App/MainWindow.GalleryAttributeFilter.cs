using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // The existing gallery index already carries GPS, tag and RAW flags.
    // No second catalog query, scan, index or projection is introduced.
    private static bool IsFaceAttribute(string filter)=>filter is "Faces" or "FacesUnknown" or "FacesPending" or "FacesIgnored";
    private readonly DuplicateGallery _duplicateGallery = new();
    private bool _duplicateSessionActive;
    private string? _duplicateScopePath;
    private (string Source,string Target,bool Recursive)? _duplicateComparison;
    private Window? _duplicateComparisonWindow;
    private async void StartPixelHashBackfill()
    {
        if (!IsWorkspaceHost) { _workspaceHost.StartPixelHashBackfill(); return; }
        const string key="pixels:backfill";
        long after=0;int done=0;
        try
        {
            await _scheduler.EnqueueAsync(key,SchedulerPriority.Idle,token=>
            {
                long started=Environment.TickCount64;
                _duplicateGallery.Backfill(_database,_scheduler.SourceAvailability,token,
                    checkedCount=>{if(checkedCount%16==0)_scheduler.ReportProgress(key,"Pixel-Hashes",checkedCount,0);},
                    ref after,ref done,()=>
                    {
                        if(done%16!=0&&Environment.TickCount64-started<2000)return;
                        _scheduler.ReportProgress(key,"Pixel-Hashes",done,0);
                        _scheduler.YieldToIdlePeer(token);
                        started=Environment.TickCount64;
                    });
                _scheduler.ReportProgress(key,"Pixel-Hashes",done,0);
                return Task.CompletedTask;
            });
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Pixels.Backfill",ex);}
    }
    private static bool IsDuplicateAttribute(string filter) =>
        filter == "Duplicates";

    private string CurrentAttributeFilter =>
        CaptureTransferActive ? "CaptureTransfer" :
        !_peopleWorkspace&&_personFilterIds.Count>0 ? "People" :
        DateFilterActive ? "Date" :
        _duplicateSessionActive && IsDuplicateAttribute(_appearance.GalleryAttributeFilter)
            ? _appearance.GalleryAttributeFilter :
        _appearance.GalleryAttributeFilter is "Gps" or "Tags" or "Raw" or "RawDeveloped" or "RawUndeveloped" or "PanoramaSource" or "PanoramaResult" or "Video" or "ImportError" or "Faces"
            ? (!FaceRecognitionEnabled&&IsFaceAttribute(_appearance.GalleryAttributeFilter)?"None":_appearance.GalleryAttributeFilter) : "None";

    private bool AttributeFilterActive => VirtualCollectionActive || _peopleWorkspace || CurrentAttributeFilter != "None";

    private static bool AttributeFilterMatches(
        BrowseThumbnailIndexEntry image, string filter, bool inverted)
    {
        if (filter is "RawDeveloped" or "RawUndeveloped")
            return image.IsRaw && (image.IsRawDeveloped == ((filter == "RawDeveloped") != inverted));
        var matches = filter switch
        {
            "Gps" => image.HasGps,
            "Tags" => image.HasTags,
            "Raw" => image.IsRaw,
            "PanoramaSource" => image.IsPanoramaSource,
            "PanoramaResult" => image.IsPanoramaResult,
            "Video" => VideoFormats.IsVideo(image.FileName),
            "ImportError" => image.HasImportError,
            _ => true
        };
        return filter == "None" || (inverted ? !matches : matches);
    }

    private void SyncGalleryAttributeFilterUi()
    {
        if (GalleryAttributeFilterLabel is null) return;
        if(FaceRecognitionRootMenu is not null)
            FaceRecognitionRootMenu.Visibility=FaceRecognitionEnabled?Visibility.Visible:Visibility.Collapsed;
        // An older saved workflow filter is not a gallery view preference.
        if(_appearance.GalleryAttributeFilter is "FacesUnknown" or "FacesPending" or "FacesIgnored")
        {
            _appearance.GalleryAttributeFilter="None";
            _appearance.GalleryAttributeFilterInverted=false;
        }
        var filter = CurrentAttributeFilter;
        var inverse = _appearance.GalleryAttributeFilterInverted;
        GalleryAttributeFilterLabel.Text = UiLanguage.T(filter switch
        {
            "Duplicates" => "Duplikate",
            "CaptureTransfer" => "Aufnahmedatum übertragen",
            "Date" => "Datum",
            "People" => "Personen",
            "Gps" => inverse ? "Ohne GPS" : "Mit GPS",
            "Tags" => inverse ? "Ohne Tags" : "Mit Tags",
            "Faces" => inverse ? "Ohne Gesichter" : "Mit Gesichtern",
            "FacesUnknown" => "Nicht zugeordnete Gesichter",
            "FacesPending" => "Zu bestätigende Gesichter",
            "FacesIgnored" => "Ignorierte Gesichter",
            "Raw" => inverse ? "Ohne RAW" : "Nur RAW",
            "RawDeveloped" => inverse ? "RAW nicht entwickelt" : "RAW entwickelt",
            "RawUndeveloped" => inverse ? "RAW entwickelt" : "RAW nicht entwickelt",
            "PanoramaSource" => inverse ? "Keine Panorama-Ausgangsbilder" : "Panorama-Ausgangsbilder",
            "PanoramaResult" => inverse ? "Keine Panoramen" : "Panoramen",
            "Video" => inverse ? "Nur Fotos" : "Nur Videos",
            "ImportError" => inverse ? "Ohne Einlesefehler" : "Einlesefehler",
            _ => "Filter"
        });
        GalleryAttributeDateMenu.IsChecked = filter == "Date";
        GalleryAttributePeopleMenu.IsChecked = filter == "People";
        GalleryAttributeGpsMenu.IsChecked = filter == "Gps";
        GalleryAttributeTagsMenu.IsChecked = filter == "Tags";
        GalleryAttributeFacesMenu.IsChecked = filter == "Faces";
        GalleryAttributeFacesMenu.Visibility=FaceRecognitionEnabled?Visibility.Visible:Visibility.Collapsed;
        GalleryAttributeRawMenu.IsChecked = filter == "Raw";
        GalleryAttributeRawDevelopedMenu.IsChecked = filter == "RawDeveloped";
        GalleryAttributeRawUndevelopedMenu.IsChecked = filter == "RawUndeveloped";
        GalleryAttributePanoramaSourceMenu.IsChecked = filter == "PanoramaSource";
        GalleryAttributePanoramaResultMenu.IsChecked = filter == "PanoramaResult";
        GalleryAttributeImportErrorMenu.IsChecked = filter == "ImportError";
        GalleryAttributeVideoMenu.IsChecked = filter == "Video" && !inverse;
        GalleryAttributePhotosMenu.IsChecked = filter == "Video" && inverse;
        GalleryAttributeAllMediaMenu.IsChecked = filter == "None";
        GalleryDuplicateMenu.IsEnabled=!_peopleWorkspace;
        GalleryAttributeFilterInvertButton.IsEnabled = filter != "None" && !IsDuplicateAttribute(filter)&&!CaptureTransferActive;
        GalleryAttributeFilterClearButton.IsEnabled = filter != "None";
        // Rotate the 24x24 CANVAS around its own center. Rotating a Path
        // with a second, absolute 12/12 center moved it outside the button.
        GalleryAttributeFilterFunnel.RenderTransform =
            new RotateTransform(inverse && filter != "None" ? 180 : 0);
        GalleryAttributeFilterInvertButton.ToolTip = UiLanguage.T(
            inverse ? "Eigenschaftsfilter normal anzeigen" : "Eigenschaftsfilter umkehren");
    }

    private void GalleryAttributeFilterSelector_Click(object sender, RoutedEventArgs e)
    {
        if (GalleryAttributeFilterSelectorButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = GalleryAttributeFilterSelectorButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void GalleryDuplicateMenu_Opened(object sender,RoutedEventArgs e)
    {
        DuplicateFilesChoice.IsChecked=_appearance.DuplicateFiles;
        DuplicatePixelsChoice.IsChecked=_appearance.DuplicatePixels;
        DuplicateNamesChoice.IsChecked=_appearance.DuplicateNames;
        DuplicateCatalogChoice.IsChecked=_appearance.DuplicateScope is not ("Root" or "Tree" or "Folder" or "Compare");
        DuplicateCompareChoice.IsChecked=_appearance.DuplicateScope=="Compare";
        DuplicateRootChoice.IsChecked=_appearance.DuplicateScope=="Root";
        DuplicateTreeChoice.IsChecked=_appearance.DuplicateScope=="Tree";
        DuplicateFolderChoice.IsChecked=_appearance.DuplicateScope=="Folder";
        GalleryDuplicateChoice_Click(sender,e);
    }

    private void GalleryDuplicateChoice_Click(object sender,RoutedEventArgs e)
    {
        DuplicateNamesChoice.IsEnabled=DuplicateFolderChoice.IsChecked!=true;
        if(!DuplicateNamesChoice.IsEnabled)DuplicateNamesChoice.IsChecked=false;
        DuplicateSearchButton.IsEnabled=DuplicateFilesChoice.IsChecked==true||DuplicatePixelsChoice.IsChecked==true||DuplicateNamesChoice.IsChecked==true;
    }

    private async void GalleryDuplicateSearch_Click(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        if(_peopleWorkspace||_manualFaceMutating||
            (DuplicateFilesChoice.IsChecked!=true&&DuplicatePixelsChoice.IsChecked!=true&&DuplicateNamesChoice.IsChecked!=true))return;
        var files=DuplicateFilesChoice.IsChecked==true;
        var pixels=DuplicatePixelsChoice.IsChecked==true;
        var names=DuplicateFolderChoice.IsChecked!=true&&DuplicateNamesChoice.IsChecked==true;
        var scope=DuplicateFolderChoice.IsChecked==true?"Folder":
            DuplicateTreeChoice.IsChecked==true?"Tree":DuplicateRootChoice.IsChecked==true?"Root":
            DuplicateCompareChoice.IsChecked==true?"Compare":"Catalog";
        if(GalleryAttributeFilterSelectorButton.ContextMenu is { } menu)menu.IsOpen=false;
        if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
        if(scope=="Compare")
        {
            var source=SelectedDevelopmentDirectory()??_photoFolders.FirstOrDefault(x=>x.Id==_activePhotoFolderId)?.LocalPath;
            if(source is not null)OpenDuplicateComparison(source,files,pixels,names);
            return;
        }
        _appearance.DuplicateFiles=files;_appearance.DuplicatePixels=pixels;_appearance.DuplicateNames=names;
        _appearance.DuplicateScope=scope;
        _duplicateComparison=null;
        await ChangeGalleryAttributeFilterAsync("Duplicates",false);
        // Keep choices, but not an expensive active search, across restart.
        SaveAppearance();
    }

    private void OpenDuplicateComparison(string source,bool files,bool pixels,bool names)
    {
        if(_duplicateComparisonWindow is { } existing){existing.Activate();return;}
        var dialog=new Window {Owner=this,Title=UiLanguage.T("Zwei Verzeichnisse vergleichen"),
            Width=530,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(16)};dialog.Content=panel;
        panel.Children.Add(new TextBlock{Text=UiLanguage.T("Quellverzeichnis")});
        panel.Children.Add(new TextBlock{Text=source,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,10)});
        panel.Children.Add(new TextBlock{Text=UiLanguage.T("Vergleichsverzeichnis")});
        var target=new TextBlock{Text=UiLanguage.T("Zielverzeichnis im Ordnerbaum auswählen."),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,10)};
        panel.Children.Add(target);
        var recursive=new CheckBox{Content=UiLanguage.T("Ordner mit Unterordnern"),Margin=new Thickness(0,0,0,10)};
        panel.Children.Add(recursive);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=new Button{Content=UiLanguage.T("Suchen"),IsEnabled=false,MinWidth=100,IsDefault=true};
        var cancel=new Button{Content=UiLanguage.T("Abbrechen"),MinWidth=100,Margin=new Thickness(8,0,0,0)};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);panel.Children.Add(buttons);
        string? destination=null;
        void Validate()
        {
            ok.IsEnabled=destination is not null&&!string.Equals(source,destination,StringComparison.OrdinalIgnoreCase)&&
                (recursive.IsChecked!=true||(!IsPathWithinTagSearchRoot(destination,source)&&!IsPathWithinTagSearchRoot(source,destination)));
            target.Text=destination??UiLanguage.T("Zielverzeichnis im Ordnerbaum auswählen.");
        }
        SubscribeWorkspaceFolderPicker(dialog,path=>{destination=path;Validate();});
        recursive.Checked+=(_,_)=>Validate();recursive.Unchecked+=(_,_)=>Validate();
        dialog.Closed+=(_,_)=>_duplicateComparisonWindow=null;
        cancel.Click+=(_,_)=>dialog.Close();
        ok.Click+=async (_,_)=>{
            if(destination is not { } output||!ok.IsEnabled)return;
            _appearance.DuplicateFiles=files;_appearance.DuplicatePixels=pixels;_appearance.DuplicateNames=names;
            _appearance.DuplicateScope="Compare";
            _duplicateComparison=(source,output,recursive.IsChecked==true);dialog.Close();
            try{await ChangeGalleryAttributeFilterAsync("Duplicates",false);SaveAppearance();}
            catch(OperationCanceledException){}
            catch(Exception ex){ShowFileActionError(ex);}
        };
        _duplicateComparisonWindow=dialog;dialog.Show();
    }

    private async void GalleryAttributeFilterOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string choice }) return;
        if(choice is "FacesUnknown" or "FacesPending" or "FacesIgnored" or "ResumeFaces")return;
        if(!FaceRecognitionEnabled&&choice=="Faces")return;
        if(IsDuplicateAttribute(choice)&&_peopleWorkspace)return;
        if (choice == "People")
        {
            if(_manualFaceMutating)return;
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            await OpenGalleryPersonFilterAsync();
            SyncGalleryAttributeFilterUi();
            return;
        }
        if (choice == "Date")
        {
            if(_manualFaceMutating)return;
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            await OpenGalleryDateFilterAsync();
            return;
        }
        if(_manualFaceMutating)return;
        if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
        await ChangeGalleryAttributeFilterAsync(
            choice == "VideoPhotos" ? "Video" : choice,
            choice == "VideoPhotos");
    }

    private async void GalleryAttributeFilterInvert_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentAttributeFilter=="None"||IsDuplicateAttribute(CurrentAttributeFilter)||CaptureTransferActive||_manualFaceMutating) return;
        if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
        await ChangeGalleryAttributeFilterAsync(
            CurrentAttributeFilter, !_appearance.GalleryAttributeFilterInverted);
    }

    private async void GalleryAttributeFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if(_manualFaceMutating)return;
        if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
        await ChangeGalleryAttributeFilterAsync("None", false);
    }

    // Keeps the photo already in sight if it survives the property filter.
    // Otherwise choose the closest still-visible image in the ORIGINAL
    // gallery order; prefer the next image at an equal distance.
    private static long? NearestPropertyFilterImage(
        IReadOnlyList<BrowseThumbnailIndexEntry> original,
        IReadOnlyList<BrowseThumbnailIndexEntry> visible,
        long? sourceImageId, long? sourceFolderId)
    {
        if (visible.Count == 0) return null;
        if(sourceImageId is long exact && visible.Any(image=>image.ImageId==exact))return exact;
        var visibleIds = visible.Select(x => x.ImageId).ToHashSet();
        var startingIndex = -1;
        if (sourceImageId is long imageId)
        {
            for (var i = 0; i < original.Count; i++)
                if (original[i].ImageId == imageId)
                {
                    startingIndex = i;
                    break;
                }
        }
        if (startingIndex < 0 && sourceFolderId is long folderId)
        {
            for (var i = 0; i < original.Count; i++)
                if (original[i].PhotoFolderId == folderId)
                {
                    startingIndex = i;
                    break;
                }
        }
        if (startingIndex < 0) return visible[0].ImageId;
        for (var distance = 0; distance < original.Count; distance++)
        {
            var after = startingIndex + distance;
            if (after < original.Count &&
                visibleIds.Contains(original[after].ImageId))
                return original[after].ImageId;
            var before = startingIndex - distance;
            if (before >= 0 && visibleIds.Contains(original[before].ImageId))
                return original[before].ImageId;
        }
        return visible[0].ImageId;
    }

    private long _attributeFilterChangeVersion;

    private async Task ChangeGalleryAttributeFilterAsync(string next, bool inverted, bool force = false)
    {
        if (next is not ("None" or "Gps" or "Tags" or "Faces" or "FacesUnknown" or "FacesPending" or "FacesIgnored" or "Raw" or "RawDeveloped" or "RawUndeveloped" or "PanoramaSource" or "PanoramaResult" or "Video" or "ImportError" or "Date" or "People") && !IsDuplicateAttribute(next)) return;
        if(CaptureTransferActive)
        {
            if(_captureTransferBusy)return;
            ClearCaptureTransfer();force=true;
        }
        if (!force && !IsDuplicateAttribute(next) && CurrentAttributeFilter == next &&
            _appearance.GalleryAttributeFilterInverted == inverted) return;

        // Capture BEFORE replacing the projection. Never use ScrollToTop()
        // for a property-filter change; the previous image's identity owns
        // the focal point even if the user has not selected it.
        var selectedNavigationImage=SelectedGalleryNavigationImage();
        var filterNavigation=CaptureFilterNavigation();
        var navigationVersion=_explicitGalleryNavigationVersion;
        var before = filterNavigation.ImageAnchor;
        var originalFolder = BrowseSurface.GetFolderIdAtOffset(
            BrowseScrollViewer.VerticalOffset + 4);
        var originalOffset = BrowseScrollViewer.VerticalOffset;
        var change = ++_attributeFilterChangeVersion;
        CancelGalleryFilterProjection();
        _tagSearchCancellation?.Cancel();
        ResetDuplicateKeep();
        _duplicateSessionActive=IsDuplicateAttribute(next);
        if(!_duplicateSessionActive)_duplicateComparison=null;
        _duplicateScopePath=null;
        if(_duplicateSessionActive)
        {
            inverted=false;
            ClearVirtualFavoriteScope();
            if(_appearance.DuplicateScope is "Root" or "Tree" or "Folder")
            {
                if(SelectedGalleryNavigationTree?.SelectedItem is TreeViewItem item &&
                    item.Tag is FolderTreeTag folder)
                    _duplicateScopePath=folder.FullPath;
                else if(_activePhotoFolderId is long folderId)
                    _duplicateScopePath=_photoFolders.FirstOrDefault(x=>x.Id==folderId)?.LocalPath;
                if(_appearance.DuplicateScope=="Root"&&_duplicateScopePath is string path)
                    _duplicateScopePath=FolderExclusionRules.FindOwner(path,_dropTargetProjection.Select(x=>x.Folder))?.LocalPath;
            }
            // New duplicate search starts with no keep marks or ordinary file selection.
            _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
        }
        if (next != "Date") _galleryDateFrom = _galleryDateUntil = null;
        if (!_peopleWorkspace && next != "People") _personFilterIds.Clear();
        _appearance.GalleryAttributeFilter = next is "Date" or "People" ? "None" : next;
        _appearance.GalleryAttributeFilterInverted = inverted;
        SyncGalleryAttributeFilterUi();
        // The costly pixel search is explicit and session-local. Do not
        // automatically start a full original-file scan at the next launch.
        if(!_duplicateSessionActive) SaveAppearance();
        if (!_browseInitialized || _browsePageCache is null) return;
        _filterNavigationPublications++;
        try
        {
            // User intent projects the already available catalog. Pending
            // scanner folders remain pending; neither activation nor clearing
            // may turn them into a global index read.
            if (!await ApplyTagFilterAsync(scrollToTop:false)) return;

            if (Dispatcher.HasShutdownStarted ||
                change != _attributeFilterChangeVersion ||
                navigationVersion!=_explicitGalleryNavigationVersion) return;

            if(!_peopleWorkspace&&_manualFaceReviewImages is null&&
                RestoreSelectedGalleryNavigationImage(selectedNavigationImage,navigationVersion))return;
            if(!_peopleWorkspace&&_manualFaceReviewImages is null&&
                filterNavigation.SelectedTreePath is not null)
            {
                RestoreSelectedFilterFolder(filterNavigation);
                return;
            }

            var targetImage = NearestPropertyFilterImage(
                _browseIndex, _displayedBrowseIndex,
                before?.ImageId, originalFolder);
            double? target = targetImage is long id
                ? BrowseSurface.GetImageAnchorOffset(
                    id, before?.RelativeY ?? -36)
                : null;
            if (target is double top)
            {
                BrowseScrollViewer.ScrollToVerticalOffset(
                    Math.Max(0, Math.Min(top, BrowseScrollViewer.ScrollableHeight)));
                BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                    Math.Max(1, BrowseScrollViewer.ViewportHeight));
            }
            else if (_displayedBrowseIndex.Count > 0)
                BrowseScrollViewer.ScrollToVerticalOffset(
                    Math.Min(originalOffset, BrowseScrollViewer.ScrollableHeight));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.AttributeFilter", ex);
            StatusText.Text = UiLanguage.T("Eigenschaftsfilter fehlgeschlagen");
        }
        finally{_filterNavigationPublications--;}
    }

    // Navigation uses ONLY the visible folder sections from the SAME
    // virtual surface; it never selects a photo or expands the tree.
    private void GalleryNavigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } ||
            !_browseInitialized) return;
        try
        {
            MarkExplicitGalleryNavigation();
            // Navigate the already-published virtual gallery immediately.
            // Pending scanner edits are never a prerequisite for a user jump.
            double? destination = IsDuplicateAttribute(CurrentAttributeFilter)
                ?BrowseSurface.DuplicateNavigation(action,BrowseScrollViewer.VerticalOffset,
                    BrowseScrollViewer.ViewportHeight):null;
            bool groupNavigation=IsDuplicateAttribute(CurrentAttributeFilter)&&
                action is "FolderStart" or "FolderEnd" or "PreviousFolder" or "NextFolder";
            if(groupNavigation)
            {
                if(destination is double groupOffset)
                {
                    BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(groupOffset,0,BrowseScrollViewer.ScrollableHeight));
                    BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,Math.Max(1,BrowseScrollViewer.ViewportHeight));
                }
                return;
            }
            var folderId = BrowseSurface.GetFolderIdAtOffset(
                BrowseScrollViewer.VerticalOffset + 4);
            switch (action)
            {
                case "GalleryStart":
                    destination = 0;
                    break;
                case "GalleryEnd":
                    destination = BrowseScrollViewer.ScrollableHeight;
                    break;
                case "FolderStart":
                    if (folderId is long first)
                        destination = BrowseSurface.GetFolderOffset(first);
                    break;
                case "FolderEnd":
                    if (folderId is long last)
                        destination = BrowseSurface.GetFolderTrailingOffset(last,
                            Math.Max(1, BrowseScrollViewer.ViewportHeight));
                    break;
                case "PreviousFolder":
                case "NextFolder":
                    var folderIds = BrowseSurface.GetVisibleFolderIds();
                    var pos = folderId is long current ? folderIds.IndexOf(current) : -1;
                    var target = pos + (action == "PreviousFolder" ? -1 : 1);
                    if (pos >= 0 && target >= 0 && target < folderIds.Count)
                        destination = BrowseSurface.GetFolderOffset(folderIds[target]);
                    break;
            }
            if (destination is not double top) return;
            var bounded = Math.Clamp(top, 0, BrowseScrollViewer.ScrollableHeight);
            // Treat a programmatic jump as explicit folder intent. A delayed
            // ScrollChanged or reflow must not steal the destination.
            if (BrowseSurface.GetFolderIdAtOffset(bounded + 4) is long targetFolder)
            {
                ScrollToExplicitGalleryFolder(targetFolder, bounded);
                UpdateActiveFolderDisplay(targetFolder, updateTreeSelection: false);
            }
            else
            {
                BrowseScrollViewer.ScrollToVerticalOffset(bounded);
                BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                    Math.Max(1, BrowseScrollViewer.ViewportHeight));
            }
            // Preserve the existing live-edge publication policy, but only
            // after the viewport has jumped; this never awaits SQLite.
            if (GalleryAtLiveEdge()) PublishDeferredScanGallery();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Gallery.Navigate", ex); }
    }
}



