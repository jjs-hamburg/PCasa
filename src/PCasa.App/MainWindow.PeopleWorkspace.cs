using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _peopleWorkspace,_switchingWorkspaceMode;
    private PersonRegisterPanel? _peopleRegister;
    private bool PeopleRegisterVisible=>_peopleWorkspace&&PeopleRegisterRadio?.IsChecked==true;
    private WorkspaceNavigation? _normalWorkspaceNavigation,_peopleWorkspaceNavigation;
    private Dictionary<long,int>? _matchingFolderCounts;
    private Dictionary<string,int>? _matchingPathCounts;

    private sealed record WorkspaceNavigation(string Query,string? ExactTag,bool FileNames,
        bool InvertSearch,bool CurrentFolder,bool TreeScope,bool GalleryScope,string? SearchRoot,
        string Attribute,bool InvertAttribute,DateTime? From,DateTime? Until,
        GalleryDateParts Start,GalleryDateParts? End,GallerySortField DateField,HashSet<long>? Gps,
        GallerySearchNavigationSession SearchSession,long[] Selection,long[] PersonSelection,
        (long ImageId,double RelativeY)? Anchor,long? Folder,double Scroll);

    private WorkspaceNavigation CaptureWorkspaceNavigation()=>new(TagSearchBox.Text,_registryExactTagQuery,
        _searchFileNames,_invertFilterResults,_searchCurrentFolderOnly,_searchWithinTree,
        GalleryViewFilterToggle.IsChecked==true,_searchRootPath,_appearance.GalleryAttributeFilter,
        _appearance.GalleryAttributeFilterInverted,_galleryDateFrom,_galleryDateUntil,
        _galleryDateStartParts,_galleryDateEndParts,_galleryDateField,_gpsAreaFilterIds,
        _tagSearchNavigation,_selectedImageIds.ToArray(),_personFilterIds.ToArray(),CaptureGalleryAnchor(),_activePhotoFolderId,
        BrowseScrollViewer.VerticalOffset);

    private void RestoreWorkspaceFilters(WorkspaceNavigation? state)
    {
        _tagSearchCancellation?.Cancel();
        _tagSearchVersion++;
        _tagSearchNavigation=state?.SearchSession??new GallerySearchNavigationSession();
        SearchFileNameMode.IsChecked=state?.FileNames==true;SearchTagsMode.IsChecked=state?.FileNames!=true;
        SearchCurrentScope.IsChecked=state?.CurrentFolder==true;
        SearchTreeScope.IsChecked=state?.TreeScope==true&&state?.CurrentFolder!=true;
        SearchAllScope.IsChecked=state?.TreeScope!=true;
        InvertFilterToggle.IsChecked=state?.InvertSearch==true;
        GalleryViewFilterToggle.IsChecked=state?.GalleryScope==true;
        _searchFileNames=state?.FileNames??false;
        _invertFilterResults=state?.InvertSearch??false;
        _searchCurrentFolderOnly=state?.CurrentFolder??false;
        _searchWithinTree=state?.TreeScope??false;
        _searchRootPath=state?.SearchRoot;
        _appearance.SearchGalleryViewOnly=GalleryViewFilterToggle.IsChecked==true;
        _appearance.GalleryAttributeFilter=state?.Attribute??"None";
        _appearance.GalleryAttributeFilterInverted=state?.InvertAttribute??false;
        _galleryDateFrom=state?.From;_galleryDateUntil=state?.Until;
        _galleryDateStartParts=state?.Start??new GalleryDateParts(DateTime.Today.Year);
        _galleryDateEndParts=state?.End;_galleryDateField=state?.DateField??GallerySortField.Captured;
        _gpsAreaFilterIds=state?.Gps;
        TagSearchBox.Text=state?.Query??string.Empty;
        _registryExactTagQuery=state?.ExactTag;
        _lastAppliedTagQuery=TagSearchBox.Text.Trim();
        _lastAppliedGpsAreaFilter=_gpsAreaFilterIds is not null;
        _activePhotoFolderId=state?.Folder;
        _selectedImageIds.Clear();_gallerySelection.Reset();
        _pendingGalleryAnchor=null;
        SyncGalleryAttributeFilterUi();
    }

    private async void WorkspaceMode_Changed(object sender,RoutedEventArgs e)
    {
        if(!_browseInitialized||_switchingWorkspaceMode||PeopleGalleryRadio is null||
            NormalGalleryRadio is null||_shutdownStarted)return;
        await SwitchWorkspaceAsync(PeopleGalleryRadio.IsChecked==true);
    }

    private async Task OpenPeopleWorkspaceAsync()
    {
        if(_shutdownStarted||!_browseInitialized)return;
        await SwitchWorkspaceAsync(true);
        PeopleRegisterRadio.IsChecked=true;
        ApplyFolderViewVisibility();
        if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
    }

    private void EnsurePeopleRegister()
    {
        if(_peopleRegister is not null)return;
        _peopleRegister=new PersonRegisterPanel(_database,Array.Empty<long>(),_appearance.PersonIndexByFamilyName,
            this,groupWrite:RunPersonGroupMutationAsync,registryOnly:true,embedded:true);
        _peopleRegister.FaceFunctionsEnabled=FaceRecognitionEnabled;
        _peopleRegister.RequestFacePreviews=RequestVisibleFacePreviews;
        _peopleRegister.SetReviewSort(_appearance.FaceReviewSort,_appearance.FaceReviewDescending);
        _peopleRegister.ReviewSortChanged+=(sort,descending)=>{
            _appearance.FaceReviewSort=sort;_appearance.FaceReviewDescending=descending;SaveAppearance();
        };
        _peopleRegister.SelectionChanged+=()=>_peopleSelectionTask=PublishPeopleSelectionAsync();
        _peopleRegister.NameReviewRequested+=NameReviewSelectionAsync;
        _peopleRegister.ConfirmReviewRequested+=ConfirmReviewSelectionAsync;
        _peopleRegister.PersonRenameRequested+=async id=>await RenameRegisteredPersonAsync(id);
        _peopleRegister.PersonDetailsRequested+=async id=>
        {
            await OpenPersonDetailsAsync(id);
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
            _=RefreshPersonViewAsync();
        };
        _peopleRegister.ReviewRequested+=async id=>
        {
            await CorrectGalleryFacesAsync(Array.Empty<long>(),new[]{id},
                pendingOnly:_peopleRegister.PendingOnly,allImages:true);
        };
        _peopleRegister.ConfirmedReviewRequested+=async id=>await ReviewConfirmedPersonFacesAsync(id);
        _peopleRegister.IgnoredFacesRequested+=async ()=>await CorrectGalleryFacesAsync(
            Array.Empty<long>(),Array.Empty<long>(),ignoredOnly:true,allImages:true);
        PeopleRegisterHost.Content=_peopleRegister;
        Closed+=(_,_)=>_peopleRegister.ClosePanel();
    }

    private async Task SwitchWorkspaceAsync(bool people)
    {
        if(_switchingWorkspaceMode||_peopleWorkspace==people||_shutdownStarted)return;
        _switchingWorkspaceMode=true;
        BrowseSurface.ResetFileGesture();
        try
        {
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            if(_peopleWorkspace)_peopleWorkspaceNavigation=CaptureWorkspaceNavigation();
            else _normalWorkspaceNavigation=CaptureWorkspaceNavigation();
            _peopleWorkspace=people;
            if(people)
            {
                EnsurePeopleRegister();
                if(_peopleWorkspaceNavigation is null)PeopleRegisterRadio.IsChecked=true;
            }
            NormalGalleryRadio.IsChecked=!people;PeopleGalleryRadio.IsChecked=people;
            PeopleSidebarChoices.Visibility=people?Visibility.Visible:Visibility.Collapsed;
            _personFilterIds.Clear();
            if(people&&_peopleRegister is not null)_personFilterIds.UnionWith(_peopleRegister.Selection);
            var state=people?_peopleWorkspaceNavigation:_normalWorkspaceNavigation;
            if(!people&&state is not null)_personFilterIds.UnionWith(state.PersonSelection);
            RestoreWorkspaceFilters(state);
            if(!people){_matchingFolderCounts=null;_matchingPathCounts=null;ApplyMatchingFolderProjection();}
            ApplyFolderViewVisibility();UpdateSearchFolderToolbarWidth();
            if(PeopleRegisterVisible&&_peopleRegister is not null)await _peopleRegister.RefreshAsync();
            await ApplyTagFilterAsync();
            if(state is not null)
            {
                var valid=_displayedBrowseIndex.Select(i=>i.ImageId).ToHashSet();
                _selectedImageIds.UnionWith(state.Selection.Where(valid.Contains));
                if(state.Folder is long folder&&_displayedBrowseIndex.Any(x=>x.PhotoFolderId==folder))
                    UpdateActiveFolderDisplay(folder,updateTreeSelection:true);
                BrowseScrollViewer.UpdateLayout();
                if(state.Anchor is { } anchor&&BrowseSurface.GetImageAnchorOffset(anchor.ImageId,anchor.RelativeY) is double top)
                    BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
                else BrowseScrollViewer.ScrollToVerticalOffset(Math.Min(state.Scroll,BrowseScrollViewer.ScrollableHeight));
            }
            else BrowseScrollViewer.ScrollToTop();
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,Math.Max(1,BrowseScrollViewer.ViewportHeight));
            ApplyGallerySelection();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.PeopleWorkspace",ex);}
        finally
        {
            _switchingWorkspaceMode=false;
            NormalGalleryRadio.IsChecked=!_peopleWorkspace;PeopleGalleryRadio.IsChecked=_peopleWorkspace;
            _=RefreshPersonViewAsync();
        }
    }

    private bool FaceReviewActive=>FaceRecognitionEnabled&&_peopleWorkspace&&_peopleRegister?.ReviewActive==true;
    private bool EmptyFaceReview=>FaceRecognitionEnabled&&_peopleWorkspace&&_peopleRegister?.EmptyReview==true;
    private bool ReviewGalleryReadOnly=>FaceReviewActive||EmptyFaceReview||
        (_peopleWorkspace&&PeopleRegisterVisible&&_peopleRegister?.ActiveLetter=="?"&&_peopleRegister.RegistryTab!=2);
    // A visual face review is NOT the ordinary file gallery. Keep the
    // policy independent of the selected face/person, including transitions.
    private bool FaceFileOperationsBlocked => ReviewGalleryReadOnly ||
        (_peopleWorkspace&&PeopleRegisterVisible&&_peopleRegister?.ActiveLetter=="?") ||
        (_viewerOpen&&_viewerFaceReviewBounds is not null) ||
        _manualFaceReviewImages is not null || _manualReviewLayoutActive ||
        _openingManualFaceReview || _closingManualFaceReview ||
        _faceCorrectionDepth > 0 || _switchingWorkspaceMode;

    private string FaceFileOperationContext() =>
        $"People={_peopleWorkspace}; Review={FaceReviewActive}; Manual={_manualFaceReviewImages is not null}; " +
        $"Layout={_manualReviewLayoutActive}; Opening={_openingManualFaceReview}; Closing={_closingManualFaceReview}; " +
        $"Correction={_faceCorrectionDepth}; Switching={_switchingWorkspaceMode}; Viewer={_viewerOpen}; " +
        $"SelectedFiles={_selectedImageIds.Count}; Modifiers={System.Windows.Input.Keyboard.Modifiers}; " +
        $"MouseLeft={System.Windows.Input.Mouse.LeftButton}; MouseRight={System.Windows.Input.Mouse.RightButton}";

    private bool RejectFaceFileOperation(string action, string? detail = null)
    {
        if (!FaceFileOperationsBlocked) return false;
        PCasaDiagnostics.WriteMessage("FileOperation.Blocked",
            $"Action={action}; {FaceFileOperationContext()}; Detail={detail ?? "(none)"}; " +
            $"Caller={new System.Diagnostics.StackTrace(1, false)}");
        return true;
    }

    private bool _removingReviewFaces;
    private async Task RemoveReviewPhotosAsync(long[] images,long[]? capturedPeople=null)
    {
        if(_removingReviewFaces||_assigningReview||!FaceReviewActive||images.Length==0||_peopleRegister is null)return;
        var sources=capturedPeople??_peopleRegister.ReviewSelection.ToArray();
        _removingReviewFaces=true;
        try
        {
            var reviewOffset=_viewerOpen?_viewerOpeningScrollOffset:BrowseScrollViewer.VerticalOffset;
            if(!_viewerOpen&&!await AwaitReviewProjectionAsync(sources))return;
            if(!_peopleRegister.ReviewSelection.ToHashSet().SetEquals(sources))return;
            var selected=images.Distinct().ToArray();
            var clock=System.Diagnostics.Stopwatch.StartNew();
            await CommitFaceCorrectionAsync((ops,t)=>ops.RemoveReviewMembership(sources,selected,t));
            long commitMs=clock.ElapsedMilliseconds;
            if(await _peopleRegister.FinishReviewAsync(sources))
            {
                if(_viewerOpen&&_viewerSequence is { } sequence)
                {
                    var removed=selected.ToHashSet();
                    int oldPosition=_viewerCurrentIndex;
                    long? current=oldPosition>=0&&oldPosition<sequence.Count?sequence.At(oldPosition).ImageId:null;
                    var next=sequence.Without(removed);
                    if(_viewerFaceReviewBounds is not null)
                        _viewerFaceReviewBounds=_viewerFaceReviewBounds.Where(pair=>!removed.Contains(pair.Key)).ToDictionary(pair=>pair.Key,pair=>pair.Value);
                    _peopleSelectionBeforeViewer=_peopleSelectionBeforeViewer?.Where(id=>!removed.Contains(id)).ToArray();
                    _viewerOpeningGalleryAnchor=null; // numeric review return offset, not a removed photo
                    _viewerOpeningFocusedImageId=null;
                    if(next.Count==0||!FaceReviewActive)
                    {
                        ClosePhotoViewer();
                    }
                    else
                    {
                        int position=current is long id?next.IndexOfImage(id):-1;
                        _viewerSequence=next;
                        _viewerCurrentIndex=position>=0?position:Math.Clamp(oldPosition,0,next.Count-1);
                        if(position<0)
                        {
                            SelectViewerImage(next.At(_viewerCurrentIndex).ImageId);
                            ShowViewerImage();
                        }
                        else UpdateViewerSequenceTitle();
                    }
                }
                else
                {
                    _peopleSelectionTask=PublishPeopleSelectionAsync(preserveSelection:true,previousSelection:_selectedImageIds.Except(selected).ToHashSet(),fixedReviewOffset:reviewOffset);
                    await _peopleSelectionTask;
                }
            }
            PCasaDiagnostics.WriteMessage("Face.ReviewRemoveTiming",$"Photos={selected.Length}; schedulerCommitMs={commitMs}; publicationMs={clock.ElapsedMilliseconds-commitMs}.");
            // Review removal does not write or remove a confirmed person tag.
            // Avoid an unrelated tag-sidebar scan or original metadata write.
            // Admission occurs after the removal fence is released below.
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.RemoveReviewMembership",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally
        {
            _removingReviewFaces=false;
            if(!_viewerOpen)_=AdmitFaceRegroupAsync();
        }
    }
    private long _peopleSelectionVersion;
    private long _publishedPeopleSelectionVersion;
    private CancellationTokenSource? _peopleSelectionCancellation;
    private Task _peopleSelectionTask=Task.CompletedTask;
    private async Task NameReviewSelectionAsync(FacePersonFilter.Tile person,bool useRegister)
    {
        try
        {
            if(_peopleRegister is null||!_peopleRegister.ReviewSelection.Contains(person.PersonId)||_shutdownStarted)return;
            var sources=_peopleRegister.ReviewSelection.ToArray();
            if(!await AwaitReviewProjectionAsync(sources))return;
            var images=await Task.Run(()=>new FacePersonFilter(_database).ReviewBounds(sources).Keys.ToArray());
            if(images.Length==0)
            {
                PcasaDialog.Show(this,UiLanguage.T("Keine Bilder ausgewählt."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Information);
                return;
            }
            var dialog=new FaceGroupNameWindow(_database,sources.Length==1?person.Tag:null,allowIgnoreOthers:true){Owner=this};
            if(dialog.ShowDialog()!=true)return;
            await AssignReviewSelectionAsync(dialog.TagName,dialog.GivenName,dialog.FamilyName,dialog.IgnoreOthers,
                sourceOverride:sources,imageOverride:images);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.NameSelection",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }

    // Only retry a selection that never reached the gallery. Deliberately
    // deselected images must never be selected again by the naming command.
    private async Task<bool> AwaitReviewProjectionAsync(long[] sources)
    {
        while(true)
        {
            var pending=_peopleSelectionTask;await pending;
            if(ReferenceEquals(pending,_peopleSelectionTask))break;
        }
        if(_peopleRegister is null||!_peopleRegister.ReviewSelection.ToHashSet().SetEquals(sources))return false;
        if(_publishedPeopleSelectionVersion!=_peopleSelectionVersion)
        {
            _peopleSelectionTask=PublishPeopleSelectionAsync();
            await _peopleSelectionTask;
        }
        if(_publishedPeopleSelectionVersion==_peopleSelectionVersion&&
            _peopleRegister.ReviewSelection.ToHashSet().SetEquals(sources))return true;
        if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T("Die Gesichtsauswahl wurde geändert. Bitte erneut versuchen."),
            "PCasa",MessageBoxButton.OK,MessageBoxImage.Information);
        return false;
    }

    private bool _assigningReview;
    private async Task ConfirmReviewSelectionAsync(FacePersonFilter.Tile person)
    {
        if(person.Tag is null||_peopleRegister is null)return;
        if(!await AwaitReviewProjectionAsync(_peopleRegister.ReviewSelection.ToArray()))return;
        // A checkmark confirms this proposed identity only, even when
        // multiple groups are selected. No dialog and no other identities.
        await AssignReviewSelectionAsync(person.Tag,sourceOverride:new[]{person.PersonId});
    }

    private async Task AssignReviewSelectionAsync(string tag,string? given=null,string? family=null,bool ignore=false,
        long[]? sourceOverride=null,long[]? imageOverride=null)
    {
        if(_assigningReview||_removingReviewFaces)return;
        _assigningReview=true;
        try
        {
            await _peopleSelectionTask;
            if(_shutdownStarted||_viewerOpen||_peopleRegister is null||!FaceReviewActive)return;
            var sources=sourceOverride??_peopleRegister.ReviewSelection.ToArray();
            var images=imageOverride??await Task.Run(()=>new FacePersonFilter(_database).ReviewBounds(sources).Keys.ToArray());
            if(sources.Length==0||images.Length==0)return;
            var selectedBefore=_selectedImageIds.ToHashSet();
            var allSources=_peopleRegister.ReviewSelection.ToArray();
            await RunPersonGroupMutationAsync((ops,token)=>ops.NameSelected(sources,images,tag,given,family,token,ignore));
            if(await _peopleRegister.FinishReviewAsync(allSources))
            {
                _peopleSelectionTask=PublishPeopleSelectionAsync(preserveSelection:true,previousSelection:selectedBefore);
                await _peopleSelectionTask;
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.NameSelection",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_assigningReview=false;}
    }

    private async Task RemovePersonSelectionAsync(long id)
    {
        if(_peopleWorkspace&&_peopleRegister is not null)
        {
            await _peopleRegister.RemoveSelectedAsync(id);
            return;
        }
        _personFilterIds.Remove(id);
        await ChangeGalleryAttributeFilterAsync(_personFilterIds.Count==0?"None":"People",
            _personFilterIds.Count>0&&_appearance.GalleryAttributeFilterInverted,force:true);
    }

    private async void PersonSelectionClear_Click(object sender,RoutedEventArgs e)
    {
        if(_peopleWorkspace&&_peopleRegister is not null)await _peopleRegister.ClearSelectionAsync();
        else
        {
            _personFilterIds.Clear();
            await ChangeGalleryAttributeFilterAsync("None",false,force:true);
        }
    }

    private async void PersonSelection_Drop(object sender,DragEventArgs e)
    {
        if(!_peopleWorkspace||_peopleRegister is null||
            !e.Data.GetDataPresent(PersonRegisterPanel.PersonDragFormat))return;
        if(e.Data.GetData(PersonRegisterPanel.PersonDragFormat) is string values)
        {
            var ids=values.Split(',').Select(s=>long.TryParse(s,out var id)?id:0).Where(id=>id>0).ToArray();
            if(ids.Length>0)await _peopleRegister.AddNamedSelectionsAsync(ids);
        }
        e.Handled=true;
    }

    private void RenderPersonSelection(IReadOnlyDictionary<long,string> names)
    {
        if(PersonSelectionPanel is null)return;
        PersonSelectionPanel.Visibility=!_peopleWorkspace&&names.Count>0?Visibility.Visible:Visibility.Collapsed;
        if(_peopleWorkspace)return;
        PersonSelectionRows.Children.Clear();
        foreach(var pair in names.OrderBy(x=>x.Value,StringComparer.CurrentCultureIgnoreCase))
        {
            var id=pair.Key;
            var row=new DockPanel{Margin=new Thickness(0,1,0,1)};
            var remove=new Button{Content="×",Width=22,Height=22,Padding=new Thickness(0)};
            remove.Click+=async (_,_)=>await RemovePersonSelectionAsync(id);
            DockPanel.SetDock(remove,Dock.Right);row.Children.Add(remove);
            row.Children.Add(new TextBlock{Text=pair.Value,TextTrimming=TextTrimming.CharacterEllipsis,
                VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(2,0,4,0)});
            PersonSelectionRows.Children.Add(row);
        }
    }

    private async Task PublishPeopleSelectionAsync(bool preserveSelection=false,HashSet<long>? previousSelection=null,double? fixedReviewOffset=null)
    {
        if(!_peopleWorkspace||_switchingWorkspaceMode||_peopleRegister is null||_shutdownStarted||_viewerOpen||_faceCorrectionDepth>0)return;
        try
        {
            var version=++_peopleSelectionVersion;
            _peopleSelectionCancellation?.Cancel();_peopleSelectionCancellation?.Dispose();
            var selectionToken=(_peopleSelectionCancellation=new CancellationTokenSource()).Token;
            _appearance.PersonIndexByFamilyName=_peopleRegister.ByFamilyName;
            _personFilterIds.Clear();_personFilterIds.UnionWith(_peopleRegister.Selection);
            _=RefreshPersonViewAsync();
            if(!preserveSelection){_selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();}
            if(_scanGalleryPublicationDeferred&&fixedReviewOffset is null)
            {
                _scanGalleryPublicationDeferred=false;
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
            }
            // A background catalog publication can invalidate the filter
            // computation without an exception. Retry only this same request.
            bool projected=false;
            for(int attempt=0;attempt<3&&version==_peopleSelectionVersion&&!selectionToken.IsCancellationRequested;attempt++)
            {
                try{projected=await ApplyTagFilterAsync(preserveFaceAnchor:true,cancellationToken:selectionToken,fixedReviewOffset:fixedReviewOffset);}
                catch(OperationCanceledException)when(!selectionToken.IsCancellationRequested){projected=false;}
                if(projected)break;
            }
            if(!projected||selectionToken.IsCancellationRequested||version!=_peopleSelectionVersion||!_peopleWorkspace)return;
            // A new review selection can replace the cache index without a
            // scroll change. Explicitly schedule its actual visible pages.
            BrowseScrollViewer.UpdateLayout();
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                Math.Max(1,BrowseScrollViewer.ViewportHeight));
            if(FaceReviewActive)
            {
                _selectedImageIds.Clear();
                var available=_displayedBrowseIndex.Select(x=>x.ImageId);
                _selectedImageIds.UnionWith(preserveSelection&&previousSelection is not null
                    ?available.Where(previousSelection.Contains):available);
                ApplyGallerySelection();
                if(fixedReviewOffset is double offset)
                {
                    _pendingGalleryAnchor=null;_restoringGalleryLayoutAnchor=false;
                    BrowseScrollViewer.UpdateLayout();
                    BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(offset,0,BrowseScrollViewer.ScrollableHeight));
                    BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,Math.Max(1,BrowseScrollViewer.ViewportHeight));
                }
                else if(!preserveSelection)BrowseScrollViewer.ScrollToTop();
            }
            _publishedPeopleSelectionVersion=version;
            if(_sidebarMode=="Tags")await RefreshTagSidebarAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.PeopleSelection",ex);}
    }

    private async void PeopleSidebar_Changed(object sender,RoutedEventArgs e)
    {
        if(!_browseInitialized||_switchingWorkspaceMode||!_peopleWorkspace)return;
        ApplyFolderViewVisibility();UpdateSearchFolderToolbarWidth();
        _=RefreshPersonViewAsync();
        if(PeopleRegisterVisible&&_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        else await ApplyTagFilterAsync(preserveFaceAnchor:true);
        if(PersonSelectionPanel is not null)
            PersonSelectionPanel.Visibility=Visibility.Collapsed;
    }

    private void RenderPeopleFolderSelection(IReadOnlyList<FacePersonFilter.Tile> people)
    {
        if(PeopleFolderSelectionRows is null)return;
        PeopleFolderSelectionRows.Children.Clear();
        foreach(var person in people.Where(p=>p.Tag is not null))
        {
            var tile=PersonRegisterPanel.CreateNameTile(person,true);
            // A read-only mirror of the register selection, using precisely
            // the same selected visual without introducing a second selection.
            tile.IsHitTestVisible=false;tile.Focusable=false;
            PeopleFolderSelectionRows.Children.Add(tile);
        }
    }

    private void RefreshMatchingFolderProjection()
    {
        bool filtered=_peopleWorkspace||CurrentAttributeFilter=="People"||IsFaceAttribute(CurrentAttributeFilter)||_manualFaceReviewImages is not null;
        if(filtered)
        {
            _matchingFolderCounts=new();
            foreach(var image in _displayedBrowseIndex)
                _matchingFolderCounts[image.PhotoFolderId]=_matchingFolderCounts.GetValueOrDefault(image.PhotoFolderId)+1;
            _matchingPathCounts=new(StringComparer.OrdinalIgnoreCase);
            foreach(var folder in _photoFolders)
                if(_matchingFolderCounts.TryGetValue(folder.Id,out var count))
                    foreach(var part in GetFolderPathHierarchy(folder.LocalPath))
                        _matchingPathCounts[part.FullPath]=_matchingPathCounts.GetValueOrDefault(part.FullPath)+count;
        }
        else
        {
            if(_matchingFolderCounts is null)return;
            _matchingFolderCounts=null;_matchingPathCounts=null;
        }
        ApplyMatchingFolderProjection();
    }

    private void ApplyMatchingTreeItem(TreeViewItem item,string path,string label)
    {
        int count=_matchingPathCounts is null?_folderCountTotals.GetValueOrDefault(path):_matchingPathCounts.GetValueOrDefault(path);
        if(_matchingPathCounts is not null)
        {
            item.Header=count>0?$"{label} ({count:N0})":label;
            item.Visibility=_peopleWorkspace&&count==0?Visibility.Collapsed:Visibility.Visible;
        }
        else
        {
            item.Visibility=Visibility.Visible;
            item.Header=count>0?$"{label} ({count:N0})":label;
        }
    }

    private void ApplyMatchingFolderProjection()
    {
        if(FoldersTree is null||FlatFoldersTree is null)return;
        foreach(var (path,item) in _folderCountItems)
            ApplyMatchingTreeItem(item,path,_folderCountLabels.GetValueOrDefault(path)??GetFolderPathHierarchy(path)[^1].DisplayName);
        var catalog=_photoFolders.ToDictionary(f=>f.Id);
        foreach(var item in FlatFoldersTree.Items.OfType<TreeViewItem>())
        {
            if(item.Tag is not FolderTreeTag{PhotoFolderId:long id} tag)continue;
            int count=_matchingFolderCounts is null?(_liveFolderCountSummaries.GetValueOrDefault(id)??catalog.GetValueOrDefault(id))?.ImageCount??0:
                _matchingFolderCounts.GetValueOrDefault(id);
            item.Visibility=_matchingFolderCounts is not null&&_peopleWorkspace&&count==0?Visibility.Collapsed:Visibility.Visible;
            if(_flatFolderDisplayNames.TryGetValue(tag.FullPath,out var name))item.Header=$"{name} ({count:N0})";
        }
        UpdateFolderImageTotal();
    }
}
