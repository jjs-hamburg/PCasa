using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private IReadOnlyList<BrowseThumbnailIndexEntry> _displayedBrowseIndex =
        Array.Empty<BrowseThumbnailIndexEntry>();
    private CancellationTokenSource? _tagSearchCancellation;
    private CancellationTokenSource? _tagBackfillCancellation;
    private int _tagSearchVersion;
    private string _lastAppliedTagQuery = string.Empty;
    private bool _lastAppliedGpsAreaFilter;
    private bool _searchWithinTree;
    private bool _searchCurrentFolderOnly;
    private bool _searchFileNames;
    internal static string NormalizeGallerySearch(string text,bool fileNames)
    {
        if(!fileNames)return text.Trim();
        // Windows filenames cannot contain quotation marks. Accept a quoted
        // literal as well as direct text, preserving every inner space.
        return text.Length>=2&&text[0]=='"'&&text[^1]=='"'&&BooleanTextSearch.TryCompile(text,out var expression)&&expression is null?text[1..^1]:text;
    }
    private string CurrentGallerySearch=>NormalizeGallerySearch(TagSearchBox?.Text??string.Empty,_searchFileNames);
    private bool _invertFilterResults;
    private string? _searchRootPath;
    private string? _searchVirtualFolderId;
    private long? _searchVirtualFavoriteId;

    private void StartTagBackfill()
    {
        if (!IsWorkspaceHost) { _workspaceHost.StartTagBackfill(); return; }
        if (_tagBackfillCancellation is not null) return;
        _tagBackfillCancellation = new CancellationTokenSource();
        var cancellation = _tagBackfillCancellation.Token;
        var repository = new ImageTagRepository(_database);
        _ = RunTagBackfillAsync(repository, cancellation);

        async Task RunTagBackfillAsync(ImageTagRepository tagRepository, CancellationToken token)
        {
            try
            {
                await _scheduler.EnqueueAsync("tags:backfill", SchedulerPriority.Background,
                    schedulerToken =>
                    {
                        tagRepository.IndexMissing(schedulerToken, count =>
                {
                        if (count % 512 != 0 || Dispatcher.HasShutdownStarted) return;
                        _ = Dispatcher.BeginInvoke(() =>
                            TagSearchBox.ToolTip = UiLanguage.Format("Tags suchen – {0:N0} bestehende Bilder geprüft", count));
                    });
                        return Task.CompletedTask;
                    }, cancellationToken: token);
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(async () =>
                    {
                        TagSearchBox.ToolTip = UiLanguage.T("Tags suchen (SQLite-Index)");
                        // An already visible search must pick up keywords indexed
                        // after its first query; do not wait for another keystroke.
                        if (!_browseInitialized || _browsePageCache is null ||
                            CurrentGallerySearch.Length==0) return;
                        try { await ApplyBackgroundTagFilterAsync(); }
                        catch (Exception ex) { PCasaDiagnostics.Write("Tags.BackfillRefresh", ex); }
                    }));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PCasaDiagnostics.Write("Tags.Backfill", ex); }
        }
    }

    private async void TagSearchScope_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchTreeScope is null || SearchAllScope is null ||
            SearchCurrentScope is null) return;
        _searchWithinTree = SearchTreeScope.IsChecked == true ||
            SearchCurrentScope.IsChecked == true;
        _searchCurrentFolderOnly = SearchCurrentScope.IsChecked == true;
        if(_switchingWorkspaceMode)return;
        if (_searchWithinTree)
            CaptureTagSearchRoot();
        if (TagSearchBox is null || _browsePageCache is null)
            return;
        try
        {
            await ApplyTagFilterAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // A temporary database error must not escape an async void WPF
            // event and terminate the entire application.
            PCasaDiagnostics.Write("Tags.SearchScope", ex);
            StatusText.Text = UiLanguage.T("Tag-Suche fehlgeschlagen");
        }
    }

    private async void SearchMode_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchFileNameMode is null || TagSearchBox is null) return;
        _searchFileNames = SearchFileNameMode.IsChecked == true;
        TagSearchBox.ToolTip = _searchFileNames ? UiLanguage.T("Dateinamen suchen") : UiLanguage.T("Tags suchen");
        if (_switchingWorkspaceMode||_browsePageCache is null) return;
        try { await ApplyTagFilterAsync(true); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Search.Mode", ex); }
    }

    private async void FilterResultsInversion_Changed(object sender, RoutedEventArgs e)
    {
        if (InvertFilterToggle is null) return;
        _invertFilterResults = InvertFilterToggle.IsChecked == true;
        if(_switchingWorkspaceMode)return;
        if (_browsePageCache is null || CurrentGallerySearch.Length==0) return;
        try { await ApplyTagFilterAsync(true); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Search.InvertResults", ex); }
    }

    private async void GalleryViewFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (GalleryViewFilterToggle is null) return;
        _appearance.SearchGalleryViewOnly = GalleryViewFilterToggle.IsChecked == true;
        if(_switchingWorkspaceMode)return;
        SaveAppearance();
        if (_browsePageCache is null || TagSearchBox is null ||
            CurrentGallerySearch.Length==0) return;
        try { await ApplyTagFilterAsync(true); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Search.GalleryView", ex); }
    }

    private void ClearTagSearch_Click(object sender, RoutedEventArgs e)
    {
        TagSearchBox.Clear();
        TagSearchBox.Focus();
    }

    private void SearchSyntax_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {Tag:string syntax})return;
        var text=TagSearchBox.Text;
        int start=TagSearchBox.SelectionStart,length=TagSearchBox.SelectionLength;
        string insert;int caret;
        if(syntax is "()" or "quotes")
        {
            var pair=syntax=="()"?("(",")"):("\"","\"");
            insert=pair.Item1+text.Substring(start,length)+pair.Item2;
            caret=start+(length==0?1:insert.Length);
        }
        else
        {
            var before=start>0&&!char.IsWhiteSpace(text[start-1])&&text[start-1]!='('? " ":"";
            var end=start+length;
            var after=end<text.Length&&char.IsWhiteSpace(text[end])?"":" ";
            insert=before+syntax+after;
            caret=start+insert.Length;
            if(after.Length==0)caret++;
        }
        TagSearchBox.Text=text.Remove(start,length).Insert(start,insert);
        TagSearchBox.Focus();TagSearchBox.CaretIndex=Math.Min(caret,TagSearchBox.Text.Length);
    }

    private Window? _searchSyntaxHelp;
    private void SearchSyntaxHelp_Click(object sender,RoutedEventArgs e)
    {
        if(_searchSyntaxHelp is {IsVisible:true}){_searchSyntaxHelp.Activate();return;}
        var help=new Window{Owner=this,Title=UiLanguage.T("Suchsyntax"),Width=420,SizeToContent=SizeToContent.Height,
            ShowInTaskbar=false,Topmost=true,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new TextBlock{Margin=new Thickness(18),TextWrapping=TextWrapping.Wrap,
                Text=UiLanguage.T("AND: beide Begriffe. OR: mindestens einer. NOT: ohne den folgenden Begriff. Klammern gruppieren. Anführungszeichen fassen Begriffe zusammen. Reihenfolge: NOT, AND, OR. Beispiel: Portugal AND (Strand OR Meer) AND NOT Winter.")}};
        help.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        help.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        _searchSyntaxHelp=help;help.Closed+=(_,_)=>_searchSyntaxHelp=null;help.Show();
    }

    private async void TagSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if(!string.Equals(CurrentGallerySearch,_registryExactTagQuery,StringComparison.Ordinal))
            _registryExactTagQuery=null;
        // NOT is a persistent filter mode, not an action. Clearing a query
        // makes all images visible but must not silently uncheck the toggle.
        if(SearchSyntaxTools is not null) SearchSyntaxTools.Visibility=string.IsNullOrWhiteSpace(TagSearchBox.Text)?Visibility.Collapsed:Visibility.Visible;
        if(ClearTagSearchButton is null)return;
        ClearTagSearchButton.Visibility = string.IsNullOrEmpty(TagSearchBox.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        if (_switchingWorkspaceMode||!_browseInitialized || _browsePageCache is null)
            return;
        CancelGalleryFilterProjection();
        _tagSearchCancellation?.Cancel();
        _tagSearchCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _tagSearchCancellation = cancellation;
        try
        {
            // Clearing must not inherit the typing debounce or await an
            // old projection. The existing catalog remains the source.
            if (CurrentGallerySearch.Length>0) await Task.Delay(180,cancellation.Token);
            await ApplyTagFilterAsync(true,cancellation.Token);

        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.Search", ex);
            StatusText.Text = UiLanguage.T("Tag-Suche fehlgeschlagen");
        }
    }

    // One foreground request owns the visible filter until publication.
    // Technical catalog refreshes cannot cancel it or join its completion.
    private readonly GalleryCatalogReader _filterCatalogReader;
    private CancellationTokenSource? _galleryProjectionCancellation;
    private bool _foregroundFilterRunning;
    private bool _backgroundFilterDeferred;
    private bool _backgroundFilterQueued;
    private bool _duplicateResultPublished;
    private int? _duplicateFileUnverified;
    private int _duplicateUnverified;

    private void CancelGalleryFilterProjection() => _galleryProjectionCancellation?.Cancel();

    private Task<bool> ApplyTagFilterAsync(bool scrollToTop = false,
        CancellationToken cancellationToken = default,
        bool preserveFaceAnchor = false,double? fixedReviewOffset=null)
        => RunGalleryFilterProjectionAsync(true,scrollToTop,cancellationToken,preserveFaceAnchor,fixedReviewOffset);

    private Task<bool> ApplyBackgroundTagFilterAsync(bool preserveFaceAnchor=false)
        => RunGalleryFilterProjectionAsync(false,false,default,preserveFaceAnchor,null);

    private async Task<bool> RunGalleryFilterProjectionAsync(bool foreground,bool scrollToTop,
        CancellationToken cancellationToken,bool preserveFaceAnchor,double? fixedReviewOffset)
    {
        if (_shutdownStarted || Dispatcher.HasShutdownStarted || _browsePageCache is null) return false;
        if(!foreground && (CaptureTransferActive||_foregroundFilterRunning || _filterNavigationPublications>0 ||
            IsDuplicateAttribute(CurrentAttributeFilter)&&!_duplicateResultPublished))
        {
            _backgroundFilterDeferred=true;
            return false;
        }
        // Keep the genuine startup read single-flight. If its data is not
        // available yet, the first publication uses the current filter intent.
        if(_activeBrowseTier is null && !_startupGalleryPublished && _browseIndex.Count==0)
            return false;
        using var request=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous=_galleryProjectionCancellation;
        _galleryProjectionCancellation=request;
        _foregroundFilterRunning=foreground;
        previous?.Cancel();
        if(foreground) _filterNavigationPublications++;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if(foreground && IsDuplicateAttribute(CurrentAttributeFilter))
            {
                _duplicateResultPublished=false;
                PublishPassiveStatus(UiLanguage.T("Duplikate werden geprüft …"));
            }
            return await ApplyTagFilterCoreAsync(scrollToTop,request.Token,preserveFaceAnchor,
                fixedReviewOffset,null,foreground:foreground);
        }
        catch(OperationCanceledException) when(request.IsCancellationRequested) { return false; }
        finally
        {
            if(foreground)
            {
                _filterNavigationPublications--;
                PCasaDiagnostics.WriteMessage("Gallery.FilterTiming",$"ElapsedMs={clock.ElapsedMilliseconds}; Canceled={request.IsCancellationRequested}");
            }
            if(ReferenceEquals(_galleryProjectionCancellation,request))
            {
                _galleryProjectionCancellation=null;
                _foregroundFilterRunning=false;
                QueueDeferredFilterProjection();
            }
        }
    }

    private void QueueDeferredFilterProjection()
    {
        if(!_backgroundFilterDeferred || _backgroundFilterQueued || _shutdownStarted ||
            Dispatcher.HasShutdownStarted || CaptureTransferActive||_foregroundFilterRunning ||
            IsDuplicateAttribute(CurrentAttributeFilter)&&!_duplicateResultPublished)return;
        _backgroundFilterQueued=true;
        _=Dispatcher.BeginInvoke(new Action(async () =>
        {
            _backgroundFilterQueued=false;
            if(_shutdownStarted||CaptureTransferActive||_foregroundFilterRunning||_filterNavigationPublications>0||
                IsDuplicateAttribute(CurrentAttributeFilter)&&!_duplicateResultPublished)return;
            _backgroundFilterDeferred=false;
            try
            {
                if(await ApplyBackgroundTagFilterAsync())
                    RestorePendingGalleryAnchor();
            }
            catch(OperationCanceledException) { }
            catch(Exception ex){PCasaDiagnostics.Write("Gallery.DeferredFilterProjection",ex);}
        }),System.Windows.Threading.DispatcherPriority.Background);
    }

    // The count-only consumer uses exactly the normal filter pipeline, but
    // projects only changed folders and never mutates the visible gallery.
    private async Task<bool> ApplyTagFilterCoreAsync(bool scrollToTop,CancellationToken cancellationToken,
        bool preserveFaceAnchor,double? fixedReviewOffset,LiveGalleryCountRequest? countOnly,
        ScanFolderPublication? scan=null,bool foreground=false)
    {
        if (_browsePageCache is null||_faceCorrectionDepth>0) return false;
        if(countOnly is not null && (countOnly.FilterVersion!=_tagSearchVersion ||
            !ReferenceEquals(countOnly.Baseline,_displayedBrowseIndex) ||
            _filterNavigationPublications>0 || _switchingWorkspaceMode ||
            !string.Equals(CurrentGallerySearch,_lastAppliedTagQuery,StringComparison.Ordinal)))return false;
        if(countOnly is not null&&(CaptureTransferActive||IsDuplicateAttribute(CurrentAttributeFilter)))return false;
        if(scan is not null&&CaptureTransferActive)return false;
        if(scan is not null && (_foregroundFilterRunning || _filterNavigationPublications>0))
            return false;
        var filterReader=foreground?_filterCatalogReader:_galleryCatalogReader;
        var version = countOnly?.FilterVersion ?? (scan is null?++_tagSearchVersion:_tagSearchVersion);
        if(countOnly is null)Volatile.Write(ref _observedFaceFilterPeople,_personFilterIds.ToArray());
        var transferRows=CaptureTransferRows();
        var query = CurrentGallerySearch;
        BooleanTextSearch? booleanSearch=null;
        if(!(!_searchFileNames&&string.Equals(query,_registryExactTagQuery,StringComparison.Ordinal))&&
            !BooleanTextSearch.TryCompile(TagSearchBox?.Text??string.Empty,out booleanSearch))
            return false; // keep the existing publication while typing an incomplete expression
        var manualReview=_manualFaceReviewImages;
        if(manualReview is not null)ClearVirtualFavoriteScope();
        var manualRemaining=manualReview is null?null:_manualFaceRows.Select(r=>r.Face.ImageId).ToHashSet();
        var faceAttribute=CurrentAttributeFilter;
        var facesActive=!_peopleWorkspace&&IsFaceAttribute(faceAttribute);
        if(countOnly is null)Volatile.Write(ref _observedFacesAttribute,facesActive?1:0);
        HashSet<long>? imagesWithFaces=manualReview is null&&facesActive
            ?await filterReader.ReadAsync(t=>new FacePersonFilter(_database).ImagesWithFaces(t,faceAttribute),
                ()=>version==_tagSearchVersion,cancellationToken):null;
        HashSet<long>? imageIds = null;
        if (transferRows is null&&manualReview is null&&query.Length > 0 && !_searchFileNames)
        {
            var exactPersonTag = string.Equals(query,_registryExactTagQuery,StringComparison.Ordinal)
                ? _registryExactTagQuery : null;
            imageIds = await filterReader.ReadAsync(
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    return exactPersonTag is not null
                        ? new PersonRegister(_database).TaggedImageIds(exactPersonTag,token)
                        : new ImageTagRepository(_database).SearchImageIdsCancelable(query,token);
                }, () => version == _tagSearchVersion,
                cancellationToken: cancellationToken);
        }
        HashSet<long>? recognizedImageIds = null;
        IReadOnlyDictionary<long,string> personNames=new Dictionary<long,string>();
        IReadOnlyList<FacePersonFilter.Tile> folderPeople=Array.Empty<FacePersonFilter.Tile>();
        IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> reviewBounds=new Dictionary<long,FacePersonFilter.Bounds[]>();
        if (manualReview is not null)
        {
            reviewBounds=ManualReviewBounds();
        }
        else if (transferRows is null&&(_peopleWorkspace || _personFilterIds.Count > 0))
        {
            var people = _personFilterIds.ToArray();
            var reviewTab=_peopleWorkspace?_peopleRegister?.RegistryTab??0:0;
            bool review=FaceReviewActive;
            // The review bounds already identify exactly the qualifying
            // photos for the ordinary unknown/pending review tabs. Avoid a
            // second catalog query and the invisible name/tile projections.
            var listPeople=_peopleWorkspace&&_peopleRegister is not null?_peopleRegister.NamedSelection.ToArray():people;
            bool needNames=!_peopleWorkspace;
            bool registryDirectory=_peopleWorkspace&&!review;
            bool needFolderPeople=_peopleWorkspace&&!PeopleRegisterVisible;
            bool byFamily=_peopleRegister?.ByFamilyName==true;
            var result=await filterReader.ReadAsync(token=>
            {
                var filter=new FacePersonFilter(_database);
                var bounds=review?filter.ReviewBounds(people,token):new Dictionary<long,FacePersonFilter.Bounds[]>();
                var ids=review&&reviewTab!=2?bounds.Keys.ToHashSet():
                    review||reviewTab!=0?filter.ImageIds(people,token,pendingOnly:reviewTab==1,ignoredPeopleOnly:reviewTab==2,includePersonTags:false,reviewOnly:review,registryDirectory:registryDirectory):
                    filter.TaggedImages(people,token);
                var names=needNames?filter.Names(listPeople,token):new Dictionary<long,string>();
                var tiles=needFolderPeople?filter.SelectedTiles(people,byFamily,reviewTab,review,token):Array.Empty<FacePersonFilter.Tile>();
                return (ids,bounds,names,tiles);
            },()=>version==_tagSearchVersion,cancellationToken:cancellationToken);
            recognizedImageIds=result.ids;reviewBounds=result.bounds;personNames=result.names;folderPeople=result.tiles;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (version != _tagSearchVersion ||
            !string.Equals(query, CurrentGallerySearch, StringComparison.Ordinal))
            return false;

        if (countOnly is null && _searchWithinTree && ((_searchRootPath is null&&_searchVirtualFolderId is null&&_searchVirtualFavoriteId is null) ||
            (_lastAppliedTagQuery.Length == 0 && query.Length > 0)))
            CaptureTagSearchRoot();

        // Store the normal-gallery anchor once, before entering search mode.
        // Do not overwrite it as the user changes or scrolls search results.
        // Property toggles are in-place view refinements, NOT a search session
        // that restores an old position when cleared.
        var wasFiltered = _lastAppliedTagQuery.Length > 0 || _lastAppliedGpsAreaFilter;
        var nowFiltered = query.Length > 0 || _gpsAreaFilterIds is not null;
        var enteringSearch = !wasFiltered && nowFiltered;
        var leavingSearch = wasFiltered && !nowFiltered;
        bool explicitFilterNavigation=transferRows is null&&countOnly is null&&manualReview is null&&!_peopleWorkspace&&!_switchingWorkspaceMode&&
            (scrollToTop||enteringSearch||leavingSearch||!string.Equals(query,_lastAppliedTagQuery,StringComparison.Ordinal));
        var filterNavigation=explicitFilterNavigation?CaptureFilterNavigation():default;
        var selectedNavigationImage=explicitFilterNavigation?SelectedGalleryNavigationImage():null;
        var navigationVersion=_explicitGalleryNavigationVersion;
        if (countOnly is null&&enteringSearch&&!_switchingWorkspaceMode)
            _tagSearchNavigation.Begin(CaptureFilterNavigation());

        // Capture every WPF-dependent option before entering the worker.
        // Filtering, inversion and equality comparison are pure projection
        // work over immutable catalog data, not Dispatcher work.
        var publishedIndex=_browseIndex;
        var indexSnapshot=countOnly?.Entries??scan?.Index??publishedIndex;
        var oldProjection=_displayedBrowseIndex;
        var folderSnapshot=countOnly?.Folders??scan?.Folders??_photoFolders;
        var withinTree=_searchWithinTree;
        var onlyCurrentFolder=_searchCurrentFolderOnly;
        var rootPath=_searchRootPath;
        var scopedVirtualFolder=query.Length>0&&withinTree?_searchVirtualFolderId:null;
        var scopedVirtualFavorite=query.Length>0&&withinTree?_searchVirtualFavoriteId:null;
        var invertAttribute=_appearance.GalleryAttributeFilterInverted;
        var invertPeople=!_peopleWorkspace&&invertAttribute;
        var dateActive=DateFilterActive;
        var dateField=_galleryDateField;
        var dateFrom=_galleryDateFrom;
        var dateUntil=_galleryDateUntil;
        var attribute=CurrentAttributeFilter;
        var duplicateActive=manualReview is null&&!_peopleWorkspace&&IsDuplicateAttribute(attribute);
        var duplicateFolder=_duplicateScopePath;
        DuplicateGallery.Result? duplicateResult=null;
        bool duplicateFiles=_appearance.DuplicateFiles,duplicatePixels=_appearance.DuplicatePixels,duplicateNames=_appearance.DuplicateNames&&_appearance.DuplicateScope!="Folder";
        string duplicateScope=_appearance.DuplicateScope;
        var duplicateComparison=_duplicateComparison;
        var projectionToken=cancellationToken;
        bool reuseDuplicates=duplicateActive&&!foreground&&_duplicateResultPublished;
        int previousUnverified=_duplicateUnverified;
        int? previousFileUnverified=_duplicateFileUnverified;
        var gpsArea=_gpsAreaFilterIds;
        var searchNames=_searchFileNames;
        var peopleWorkspace=_peopleWorkspace;
        var copySources=_galleryCopySources.ToDictionary(pair=>pair.Key,pair=>pair.Value);
        var invertSearch=_invertFilterResults;
        var virtualId=manualReview is null&&!_peopleWorkspace?_virtualFavoriteFolder:null;
        var generalId=manualReview is null&&!_peopleWorkspace?_virtualFolderId:null;
        var favorites=_favoriteIds;
        bool integratedVirtual=IntegratedVirtualGallery&&transferRows is null;
        var displayMode=_appearance.VirtualFolderDisplayMode;
        var virtualPosition=_appearance.VirtualFolderPosition;
        var virtualAnchor=_appearance.VirtualFolderAnchorPath;
        var virtualPlacement=_appearance.VirtualFolderAnchorPlacement;
        var albumPlacements=new Dictionary<string,VirtualAlbumPlacement>(_appearance.VirtualAlbumPlacements,StringComparer.Ordinal);
        bool hasVirtualFolders=_virtualHasFolders;
        var virtualFavorites=integratedVirtual?_favoriteFolders.Values.Where(f=>f.Mode=="Virtual").ToArray():[];

        var hiddenGalleryFolders=(query.Length>0||attribute=="People")&&GalleryViewFilterToggle.IsChecked==true
            ?GetGalleryHiddenFolderIds():null;
        // Manual review is a small explicit membership projection. Publish it
        // on the dispatcher in the same turn as a committed face decision,
        // rather than racing an asynchronous full-gallery filter snapshot.
        (IReadOnlyList<BrowseThumbnailIndexEntry> desired,bool changed,bool sameGeometry) ComputeProjection()
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<BrowseThumbnailIndexEntry> scope=indexSnapshot;
            HashSet<long>? comparisonSource=null,comparisonTarget=null;
            HashSet<long>? scopedPhysicalFolders=null;
            if(duplicateActive&&duplicateScope=="Compare"&&duplicateComparison is { } comparison)
            {
                HashSet<long> FolderIds(string path)=>folderSnapshot.Where(f=>comparison.Recursive
                    ?IsPathWithinTagSearchRoot(f.LocalPath,path)||IsPathWithinTagSearchRoot(f.CanonicalPath,path)
                    :string.Equals(FolderExclusionRules.Normalize(f.LocalPath),FolderExclusionRules.Normalize(path),StringComparison.OrdinalIgnoreCase)||
                     string.Equals(FolderExclusionRules.Normalize(f.CanonicalPath),FolderExclusionRules.Normalize(path),StringComparison.OrdinalIgnoreCase))
                    .Select(f=>f.Id).ToHashSet();
                comparisonSource=FolderIds(comparison.Source);comparisonTarget=FolderIds(comparison.Target);
                // Ambiguous aliases must not create matches within the same folder.
                var overlap=comparisonSource.Intersect(comparisonTarget).ToArray();
                comparisonSource.ExceptWith(overlap);comparisonTarget.ExceptWith(overlap);
                scope=scope.Where(e=>comparisonSource.Contains(e.PhotoFolderId)||comparisonTarget.Contains(e.PhotoFolderId)).ToArray();
            }
            if(transferRows is null&&manualReview is null)
            {
            if(duplicateActive&&(duplicateScope is "Root" or "Tree" or "Folder"))
            {
                var folders=duplicateFolder is null?new HashSet<long>():folderSnapshot
                    .Where(f=>duplicateScope=="Folder"
                        ?string.Equals(FolderExclusionRules.Normalize(f.LocalPath),FolderExclusionRules.Normalize(duplicateFolder),StringComparison.OrdinalIgnoreCase)||
                         string.Equals(FolderExclusionRules.Normalize(f.CanonicalPath),FolderExclusionRules.Normalize(duplicateFolder),StringComparison.OrdinalIgnoreCase)
                        :IsPathWithinTagSearchRoot(f.LocalPath,duplicateFolder)||IsPathWithinTagSearchRoot(f.CanonicalPath,duplicateFolder))
                    .Select(f=>f.Id).ToHashSet();
                scope=scope.Where(image=>folders.Contains(image.PhotoFolderId)).ToArray();
            }
            if(scopedVirtualFolder is not null)
            {
                var repository=new VirtualFolderRepository(_database);
                var members=onlyCurrentFolder?repository.ReadDirectIds(scopedVirtualFolder):repository.ReadIds(scopedVirtualFolder);
                scope=scope.Where(image=>members.Contains(image.ImageId)).ToArray();
            }
            if(scopedVirtualFavorite is long vf)
                scope=scope.Where(image=>image.PhotoFolderId==vf&&favorites.Contains(image.ImageId)).ToArray();
            if(query.Length>0&&withinTree&&scopedVirtualFolder is null&&scopedVirtualFavorite is null)
            {
                if(rootPath is not null)
                {
                    var included=folderSnapshot.Where(folder=>onlyCurrentFolder
                        ?string.Equals(FolderExclusionRules.Normalize(folder.LocalPath),
                            FolderExclusionRules.Normalize(rootPath),StringComparison.OrdinalIgnoreCase)
                        :IsPathWithinTagSearchRoot(folder.CanonicalPath,rootPath)||
                            IsPathWithinTagSearchRoot(folder.LocalPath,rootPath))
                        .Select(folder=>folder.Id).ToHashSet();
                    scopedPhysicalFolders=included;
                    if(!integratedVirtual||countOnly is not null)scope=scope.Where(image=>included.Contains(image.PhotoFolderId)).ToArray();
                }
                else {scopedPhysicalFolders=[];scope=Array.Empty<BrowseThumbnailIndexEntry>();}
            }
            if(recognizedImageIds is not null)
                scope=recognizedImageIds.Count==0&&!invertPeople
                    ?Array.Empty<BrowseThumbnailIndexEntry>()
                    :scope.Where(image=>recognizedImageIds.Contains(image.ImageId)!=invertPeople).ToArray();
            if(dateActive&&dateFrom.HasValue)
                scope=GalleryFolderOrdering.FilterDateRange(scope,dateField,dateFrom.Value,dateUntil,invertAttribute);
            else if(IsFaceAttribute(attribute)&&imagesWithFaces is not null)
                scope=scope.Where(image=>imagesWithFaces.Contains(image.ImageId)!=invertAttribute).ToArray();
            else if(attribute is not ("None" or "People")&&!IsFaceAttribute(attribute)&&!duplicateActive)
                scope=scope.Where(image=>AttributeFilterMatches(image,attribute,invertAttribute)).ToArray();
            if(gpsArea is not null)scope=scope.Where(image=>gpsArea.Contains(image.ImageId)).ToArray();
            if((!integratedVirtual||countOnly is not null)&&hiddenGalleryFolders is {Count:>0})
                scope=scope.Where(image=>!hiddenGalleryFolders.Contains(image.PhotoFolderId)).ToArray();
            }
            IReadOnlyList<BrowseThumbnailIndexEntry> desired=transferRows??(manualReview is not null?indexSnapshot.Where(image=>manualRemaining!.Contains(image.ImageId)).ToArray():query.Length==0?scope:
                searchNames?scope.Where(image=>booleanSearch is null
                    ?image.FileName.Contains(query,StringComparison.OrdinalIgnoreCase)
                    :booleanSearch.Matches((term,_)=>image.FileName.Contains(term,StringComparison.OrdinalIgnoreCase))).ToArray():
                scope.Where(image=>imageIds!.Contains(image.ImageId)).ToArray());
            if(transferRows is null&&manualReview is null&&query.Length>0&&invertSearch)
            {
                var matching=desired.Select(image=>image.ImageId).ToHashSet();
                desired=scope.Where(image=>!matching.Contains(image.ImageId)).ToArray();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if(duplicateActive)
            {
                if(reuseDuplicates)
                    duplicateResult=DuplicateGallery.RetainVerifiedResults(oldProjection,desired,
                        previousUnverified,previousFileUnverified,projectionToken);
                else duplicateResult=_duplicateGallery.Project(_database,desired,duplicateFiles,duplicatePixels,duplicateNames,
                    _scheduler.SourceAvailability,projectionToken,
                    (pixelPhase,done,total,groups,copies,unverified)=>Dispatcher.BeginInvoke(new Action(()=>
                    {
                        if(version==_tagSearchVersion&&IsDuplicateAttribute(CurrentAttributeFilter)&&
                            !projectionToken.IsCancellationRequested&&
                            _visibleManualWindow is not { IsManualPresentationActive:true })
                            PublishPassiveStatus(UiLanguage.Format("{0}: {1:N0} / {2:N0} geprüft · {3:N0} Gruppen · {4:N0} Kopien · {5:N0} ungeprüft",
                                UiLanguage.T(pixelPhase?"Identische Bilder":"Identische Dateien"),done,total,groups,copies,unverified));
                    })));
                if(comparisonSource is not null&&comparisonTarget is not null)
                    duplicateResult=DuplicateGallery.CrossDirectories(duplicateResult,comparisonSource,comparisonTarget);
                desired=duplicateResult.Entries;
            }
            if(!duplicateActive&&transferRows is null&&manualReview is null&&!peopleWorkspace&&countOnly is null)
                desired=GalleryFolderOrdering.PlaceCopiesBesideSources(desired,copySources);
            if(integratedVirtual&&countOnly is null)
                desired=ProjectVirtualGallery(desired,folderSnapshot,hasVirtualFolders,virtualFavorites,favorites,
                    displayMode,virtualPosition,virtualAnchor,virtualPlacement,albumPlacements,projectionToken);
            if(integratedVirtual&&countOnly is null)
            {
                if(scopedVirtualFolder is not null)
                {
                    var folders=new VirtualFolderRepository(_database).ReadFolders();
                    var allowed=new HashSet<string>(StringComparer.Ordinal){scopedVirtualFolder};
                    if(!onlyCurrentFolder)
                    {bool added;do{added=false;foreach(var folder in folders)if(allowed.Contains(folder.ParentId??"")&&allowed.Add(folder.Id))added=true;}while(added);}
                    var sections=allowed.Where(id=>id.Length>0).Select(id=>VirtualGalleryId("folder:"+id)).ToHashSet();
                    desired=desired.Where(e=>e.VirtualSectionId is long id&&sections.Contains(id)).ToArray();
                }
                else if(scopedVirtualFavorite is long favorite)
                    desired=desired.Where(e=>e.VirtualSectionId==VirtualGalleryId("favorite:"+favorite)).ToArray();
                else if(scopedPhysicalFolders is not null)
                {
                    var virtualSections=new HashSet<long>();
                    if(!onlyCurrentFolder&&rootPath is not null)
                    {
                        var paths=folderSnapshot.ToDictionary(f=>f.Id,f=>f.LocalPath);
                        var albums=new VirtualFolderRepository(_database).ReadFolders().ToLookup(f=>f.ParentId??"");
                        void Include(string parent)
                        {
                            virtualSections.Add(VirtualGalleryId("folder:"+parent));
                            foreach(var sub in albums[parent])Include(sub.Id);
                        }
                        foreach(var album in albums[""].Where(_=>displayMode is not ("Top" or "Bottom")))
                        {
                            if(!albumPlacements.TryGetValue(album.Id,out var pos)||pos.Kind=="Legacy")continue;
                            var path=pos.ResolvePath(paths);
                            if(path is null)continue;
                            var parent=pos.Kind=="Child"?path:System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(path));
                            if(parent is not null&&IsPathWithinTagSearchRoot(parent,rootPath))Include(album.Id);
                        }
                        foreach(var definition in virtualFavorites)
                        {
                            var pos=albumPlacements.GetValueOrDefault("favorite:"+definition.SourceId);
                            var actual=pos?.ResolvePath(paths);
                            var path=pos is not null&&actual is not null?(pos.Kind=="Child"?actual:System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(actual))):
                                definition.TargetPath is null?null:System.IO.Path.GetDirectoryName(definition.TargetPath);
                            if(path is not null&&IsPathWithinTagSearchRoot(path,rootPath))virtualSections.Add(VirtualGalleryId("favorite:"+definition.SourceId));
                        }
                    }
                    desired=desired.Where(e=>e.VirtualSectionId is long section?virtualSections.Contains(section):scopedPhysicalFolders.Contains(e.PhotoFolderId)).ToArray();
                }
                if(hiddenGalleryFolders is {Count:>0})desired=desired.Where(e=>!hiddenGalleryFolders.Contains(e.GallerySectionId)).ToArray();
            }
            if(countOnly is not null)return (desired,false,false);
            bool changed=!ReferenceEquals(oldProjection,desired)&&
                (oldProjection.Count!=desired.Count||!oldProjection.SequenceEqual(desired));
            bool sameGeometry=oldProjection.Count==desired.Count;
            if(changed&&sameGeometry)
                for(int i=0;i<desired.Count;i++)
                {
                    var a=oldProjection[i];var b=desired[i];
                    if(a.ImageId!=b.ImageId||a.GallerySectionId!=b.GallerySectionId||a.VirtualSectionTitle!=b.VirtualSectionTitle||
                        a.PixelWidth!=b.PixelWidth||a.PixelHeight!=b.PixelHeight||a.DuplicateGroupId!=b.DuplicateGroupId||a.DuplicateShowVersions!=b.DuplicateShowVersions)
                    {sameGeometry=false;break;}
                }
            return (desired,changed,sameGeometry);
        }
        (IReadOnlyList<BrowseThumbnailIndexEntry> desired,bool changed,bool sameGeometry) computed;
        computed=transferRows is not null||manualReview is not null?ComputeProjection():await Task.Run(ComputeProjection,projectionToken);
        cancellationToken.ThrowIfCancellationRequested();
        if(_faceCorrectionDepth>0||version!=_tagSearchVersion||
            (!foreground&&!ReferenceEquals(publishedIndex,_browseIndex))||
            ((virtualId.HasValue||integratedVirtual&&virtualFavorites.Length>0)&&!ReferenceEquals(favorites,_favoriteIds))||
            (!foreground&&!ReferenceEquals(oldProjection,_displayedBrowseIndex)))return false;
        // A catalog commit during an explicit search must not restart it.
        // The next incremental publication will reconcile its snapshot.
        if(foreground&&(!ReferenceEquals(publishedIndex,_browseIndex)||
            !ReferenceEquals(oldProjection,_displayedBrowseIndex)))
        {
            _backgroundFilterDeferred=true;
            computed=(computed.desired,true,false);
        }
        var desired=computed.desired;
        if(countOnly is not null)
            return await PublishLiveGalleryCountsAsync(countOnly,desired,cancellationToken);
        // Keep the scanner snapshot private through all asynchronous
        // filtering. Recheck the changed folder's own edge on Dispatcher
        // immediately before publishing either the index or the surface.
        var liveEdge=scan is null?null:CurrentGalleryLiveEdge(scan.FolderId);
        var insertedFolderAnchor=scan is not null&&liveEdge is null
            ? CaptureGalleryAnchor():null;
        if(scan is not null)
        {
            if(scan.NavigationVersion!=_explicitGalleryNavigationVersion||
               DeferScanGalleryPublication(scan.FolderId)||
               scan.Sort!=CurrentGallerySort||
               !ReferenceEquals(scan.Baseline,publishedIndex))return false;
            _browseRefreshRequests.Invalidate();
            _browseIndex=scan.Index;_photoFolders=scan.Folders;
            _publishedGallerySort=scan.Sort;
            RebuildDragPublishedIndex();
            _dragPublishedFolders=scan.Folders.ToDictionary(folder=>folder.Id,folder=>folder.LocalPath);
            _dragSelectionPathCache.Clear();
        }
        // Rebase the lightweight count projection if a normal filter or
        // actual gallery index was republished while imports were deferred.
        RequestLiveGalleryCountRefresh();
        bool projectionChanged=computed.changed;
        RenderPersonSelection(personNames);
        RenderPeopleFolderSelection(folderPeople);
        BrowseSurface.SetFaceReviewBounds(reviewBounds);
        BrowseSurface.SetEmptyNavigationFolder(null);
        BrowseSurface.SetVirtualFavoritePresentation(null,false);
        BrowseSurface.SetFilteredCounts(!integratedVirtual&&(generalId is not null||virtualId.HasValue)||manualReview is not null||_peopleWorkspace||query.Length>0||AttributeFilterActive||DateFilterActive||_gpsAreaFilterIds is not null);
        EmptyFolderManagerLink.Visibility = _lastCatalogImageCount == 0
            ? Visibility.Visible : Visibility.Collapsed;
        if(preserveFaceAnchor&&!projectionChanged)
        {
            UpdateEmptyCatalogPanel(manualReview is null&&desired.Count==0);
            // The same image IDs can be displayed in normal filtering and
            // face review. Refresh the visibility mask even in that case.
            UpdateGalleryFolderVisibility();
            CompletePendingGalleryFolderNavigation();
            return true;
        }
        var faceAnchor=preserveFaceAnchor?CaptureGalleryAnchor():null;
        if(explicitFilterNavigation)_filterNavigationPublications++;
        try
        {
        if (projectionChanged)
        {
            _displayedBrowseIndex = desired;
            _browsePageCache.SetIndex(desired,knownDifferent:true);
        }
        BrowseSurface.SetData(_displayedBrowseIndex, _photoFolders, _browsePageCache,
            computed.sameGeometry?oldProjection:null);
        if(!duplicateActive)_duplicateResultPublished=false;
        PublishDuplicateKeep(duplicateActive, desired);
        RefreshMatchingFolderProjection();
        // Ordinary search still ignores collapsed folders. The new optional
        // Galerieansicht mode limits the scope above, using the same
        // gallery mask; it never mutates the user's folder expansion state.
        UpdateGalleryFolderVisibility(preserveGalleryAnchor: false);
        if(duplicateActive)
        {
            // A hidden selection must never turn a manual duplicate deletion
            // into a deletion of unrelated photos.
            var visible=desired.Select(x=>x.ImageId).ToHashSet();
            if(_selectedImageIds.RemoveWhere(id=>!visible.Contains(id))>0)
            {
                UpdateComparisonButtons();
                _=UpdateSidebarContentAsync();
            }
        }
        BrowseSurface.SetSelection(manualReview is not null
            ? ManualReviewPhotoHighlights():_selectedImageIds);
        SyncFavoriteToggle();
        UpdateGalleryInformation();
        UpdateEmptyCatalogPanel(manualReview is null&&desired.Count==0);
        EmptyPanelHeading.Text = transferRows is not null?UiLanguage.T("Keine offenen Bildpaare"):duplicateActive?UiLanguage.T("Keine bestätigten Duplikate gefunden"):virtualId.HasValue?UiLanguage.T("Keine Favoriten in diesem Ordner") : query.Length == 0 && !AttributeFilterActive && !DateFilterActive
            ? UiLanguage.T("Noch keine Bilder im Katalog") :
                query.Length == 0 ? UiLanguage.T("Keine Bilder mit diesen Eigenschaften gefunden") :
                _invertFilterResults ? UiLanguage.T("Keine übrigen Bilder gefunden") :
                _searchFileNames ? UiLanguage.T("Keine passenden Dateinamen gefunden") : UiLanguage.T("Keine passenden Tags gefunden");
        EmptyPanelDescription.Text = transferRows is not null?string.Empty:duplicateResult is { Unverified: >0 } incomplete
            ? UiLanguage.Format("{0:N0} Dateien konnten nicht geprüft werden.",incomplete.Unverified)
            : _personFilterIds.Count > 0 && query.Length == 0
            ? string.Empty
            : query.Length == 0
            ? string.Empty
            : _searchFileNames ? UiLanguage.T("Gesucht wird in den katalogisierten Dateinamen.")
                : UiLanguage.T("Gesucht wird im lokalen Tag-Index. Bei der ersten Nutzung werden Tags noch im Hintergrund erfasst.");
        EmptyPanelDescription.Visibility = EmptyPanelDescription.Text.Length == 0
            ? Visibility.Collapsed : Visibility.Visible;
        var searchStatus = transferRows is not null?UiLanguage.Format("{0:N0} Bildpaare",desired.Count/2):manualReview is not null?UiLanguage.Format("{0:N0} Bilder",desired.Count):query.Length > 0
            ? UiLanguage.Format("{0:N0} Bilder {1} {2}: {3}", desired.Count, _invertFilterResults ? UiLanguage.T("ohne") : UiLanguage.T("mit"), _searchFileNames ? UiLanguage.T("Dateiname") : UiLanguage.T("Tags"), query)
            : virtualId.HasValue || _peopleWorkspace || AttributeFilterActive || DateFilterActive ? UiLanguage.Format("{0:N0} Bilder", desired.Count)
            : UiLanguage.Format("{0:N0} Bilder", _lastCatalogImageCount);
        // A search refresh is still allowed while Tag files are being
        // written. The manual progress presenter owns the status bar for the
        // duration of that work, so a late debounced search update must not
        // silently replace its live overall count with "24 Bilder".
        if(duplicateResult is { } duplicates)
        {
            _duplicateResultPublished=true;
            _duplicateUnverified=duplicates.Unverified;
            _duplicateFileUnverified=duplicates.FileUnverified;
            searchStatus=UiLanguage.Format("{0:N0} Gruppen · {1:N0} Dateien · {2:N0} überzählige Kopien · {3} einsparbar · {4:N0} ungeprüft",
                duplicates.Groups,duplicates.Entries.Count,duplicates.Entries.Count-duplicates.Groups,
                GalleryInformationSize(duplicates.ReclaimableBytes),duplicates.Unverified);
            if(duplicateNames)
                searchStatus=UiLanguage.Format("{0:N0} Gruppen · {1:N0} Dateien · gleiche Namen sind kein Identitätsnachweis",
                    duplicates.Groups,duplicates.Entries.Count);
            if(duplicates.FileUnverified is int missing)
                searchStatus+=UiLanguage.Format(" · {0:N0} Dateien ohne bestätigte Prüfsumme",missing);
        }
        StatusText.Text = _visibleManualWindow is { IsManualPresentationActive: true } manual
            ? manual.ProgressStatusText : searchStatus;
        _lastAppliedTagQuery = query;
        _lastAppliedGpsAreaFilter = _gpsAreaFilterIds is not null;
        BrowseScrollViewer.UpdateLayout();
        if(transferRows is not null)
        { if(scrollToTop)BrowseScrollViewer.ScrollToTop(); }
        else if (leavingSearch&&!_switchingWorkspaceMode)
        {
            var original=_tagSearchNavigation.End();
            if(!CompletePendingGalleryFolderNavigation()&&
               !RestoreSelectedGalleryNavigationImage(selectedNavigationImage,navigationVersion)&&
               original is { } saved)RestoreTagSearchNavigation(saved);
        }
        else if (CompletePendingGalleryFolderNavigation())
        { /* the latest pending explicit click owns the viewport */ }
        else if(explicitFilterNavigation&&RestoreSelectedGalleryNavigationImage(selectedNavigationImage,navigationVersion))
        { /* the selected photo takes precedence over the old folder/row */ }
        else if (explicitFilterNavigation&&navigationVersion==_explicitGalleryNavigationVersion&&
            RestoreSelectedFilterFolder(filterNavigation))
        { /* selection owns the destination */ }
        else if (scrollToTop && nowFiltered&&filterNavigation.SelectedTreePath is null&&
            navigationVersion==_explicitGalleryNavigationVersion)
            BrowseScrollViewer.ScrollToTop();
        else if(fixedReviewOffset is double fixedOffset)
        {
            _pendingGalleryAnchor=null;_restoringGalleryLayoutAnchor=false;
            BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(fixedOffset,0,BrowseScrollViewer.ScrollableHeight));
        }
        else if(faceAnchor is { } anchor &&
            BrowseSurface.GetImageAnchorOffset(anchor.ImageId, anchor.RelativeY, anchor.SectionId) is double top)
            BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(top,0,BrowseScrollViewer.ScrollableHeight));
        if(scan is not null&&liveEdge is { } edge&&
           scan.NavigationVersion==_explicitGalleryNavigationVersion)
        {
            _pendingGalleryAnchor=null;_restoringGalleryLayoutAnchor=false;_galleryLayoutRestoreRevision++;
            FollowGalleryFolderEdge(scan.FolderId,edge.AtStart,
                edge.AtStart?edge.StartScreenY:edge.EndScreenY);
        }
        else
        {
            // New sections can be inserted before the current viewport.
            // Keep the existing image stationary instead of following the
            // unrelated new section or restoring a stale queued anchor.
            if(scan is not null)
            {
                _pendingGalleryAnchor=null;_restoringGalleryLayoutAnchor=false;_galleryLayoutRestoreRevision++;
                if(insertedFolderAnchor is { } insertedAnchor&&
                   BrowseSurface.GetImageAnchorOffset(insertedAnchor.ImageId, insertedAnchor.RelativeY, insertedAnchor.SectionId) is double insertedTop)
                    BrowseScrollViewer.ScrollToVerticalOffset(Math.Clamp(insertedTop,0,BrowseScrollViewer.ScrollableHeight));
            }
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                Math.Max(1, BrowseScrollViewer.ViewportHeight));
        }
        return true;
        }
        finally{if(explicitFilterNavigation)_filterNavigationPublications--;}
    }

    private static bool IsPathWithinTagSearchRoot(string candidate, string root)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate))
            return false;
        var cleanRoot = root.Replace('/', '\\').TrimEnd('\\');
        var cleanCandidate = candidate.Replace('/', '\\').TrimEnd('\\');
        return cleanCandidate.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase) ||
            cleanCandidate.StartsWith(cleanRoot + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private void CaptureTagSearchRoot()
    {
        _searchVirtualFolderId=null;_searchVirtualFavoriteId=null;
        if(SelectedGalleryNavigationTree?.SelectedItem is TreeViewItem selected)
        {
            if(selected.Tag is VirtualFolderTag virtualFolder){_searchVirtualFolderId=virtualFolder.Id;_searchRootPath=null;return;}
            if(selected.Tag is VirtualFavoriteTag favorite){_searchVirtualFavoriteId=favorite.SourceId;_searchRootPath=null;return;}
        }
        if(VirtualCollectionActive){_searchVirtualFolderId=_virtualFolderId;_searchVirtualFavoriteId=_virtualFavoriteFolder;_searchRootPath=null;return;}
        if (SelectedGalleryNavigationTree?.SelectedItem is TreeViewItem item &&
            item.Tag is PCasa.App.Models.FolderTreeTag folder)
            _searchRootPath = folder.FullPath;
        else if (_activePhotoFolderId is long id)
            _searchRootPath = _photoFolders.FirstOrDefault(folder => folder.Id == id)?.CanonicalPath;
        else
            _searchRootPath = null;
    }

    private int _tagSidebarRefreshVersion;
    private CancellationTokenSource? _tagSidebarReadCancellation;
    // The tag editor edits the photos highlighted in the active workspace.
    // Never populate the normal file-operation selection from face crops.
    private long[] TagTargetImageIds()
        => (_manualFaceReviewImages is not null
            ? ManualReviewPhotoHighlights():_selectedImageIds).OrderBy(id=>id).ToArray();

    private long[]? _tagSidebarRequestedIds;
    private void InvalidateTagSidebarSelection()
    {
        ++_tagSidebarRefreshVersion;
        _tagSidebarReadCancellation?.Cancel();
        _tagSidebarRequestedIds=null;
        _tagSidebarCountImageIds=Array.Empty<long>();
        _tagSidebarOriginalTags.Clear();
        _faceAssignedTagKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ++_tagSuggestionVersion;
        _tagSuggestionCancellation?.Cancel();
        if(TagSuggestionsPopup is not null)TagSuggestionsPopup.IsOpen=false;
        if(TagSuggestionsList is not null)TagSuggestionsList.ItemsSource=null;
    }

    private void RefreshReviewTagSelection()
    {
        if(_sidebarMode!="Tags"||_shutdownStarted)return;
        var ids=TagTargetImageIds();
        if(_tagSidebarRequestedIds is not null&&_tagSidebarRequestedIds.SequenceEqual(ids))return;
        InvalidateTagSidebarSelection();
        _=RefreshTagSidebarAsync();
    }

    private long[] _tagSidebarCountImageIds = Array.Empty<long>();
    private Dictionary<long, HashSet<string>> _tagSidebarOriginalTags = new();

    private async Task RefreshTagSidebarAsync()
    {
        var selected = TagTargetImageIds();
        if(_tagSidebarRequestedIds is not null&&!_tagSidebarRequestedIds.SequenceEqual(selected))
            InvalidateTagSidebarSelection();
        var revision = ++_tagSidebarRefreshVersion;
        _tagSidebarReadCancellation?.Cancel();
        _tagSidebarRequestedIds=selected;
        // Selection only changes the editor's projection; uncommitted edits
        // for other photos (and other folders) remain in the ONE draft.
        TagSelectionCaption.Text = UiLanguage.Format("Tags der Auswahl ({0} Bilder)", selected.Length);
        RefreshTagDraftControls();
        TagRowsPanel.Children.Clear();
        if (selected.Length == 0)
        {
            TagRowsPanel.Children.Add(new TextBlock { Text = UiLanguage.T("Bitte Bilder auswählen."),
                Margin = new Thickness(5), TextWrapping = TextWrapping.Wrap });
            return;
        }
        using var readCancellation=new CancellationTokenSource();
        _tagSidebarReadCancellation=readCancellation;
        try
        {
            var counts = await _galleryCatalogReader.ReadAsync(
                token =>
            {
                token.ThrowIfCancellationRequested();
                var repository = new ImageTagRepository(_database);
                var original=repository.GetKeywordsForSelection(selected,token);
                return (Original: original, PersonTags: new PersonTagOperations(_database).ReadTags(),
                    FaceTags: repository.GetFaceAssignedTagsForSelection(selected,token));
            }, () => revision == _tagSidebarRefreshVersion,
                cancellationToken:readCancellation.Token);
            if (revision != _tagSidebarRefreshVersion || _sidebarMode != "Tags" ||
                !selected.SequenceEqual(TagTargetImageIds())) return;
            _tagSidebarCountImageIds = selected.OrderBy(id => id).ToArray();
            _tagSidebarOriginalTags = counts.Original;
            _personTagKeys = counts.PersonTags;
            _faceAssignedTagKeys = counts.FaceTags;
            if(IsPersonTag(TagEntryBox.Text.Trim()))TagPersonCheckBox.IsChecked=true;
            RenderTagRows();
        }
        catch (OperationCanceledException) { /* Superseded selection/read. */ }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.Sidebar", ex);
            if (revision == _tagSidebarRefreshVersion)
                TagRowsPanel.Children.Add(new TextBlock { Text = UiLanguage.T("Tags konnten nicht gelesen werden.") });
        }
        finally
        {
            if(ReferenceEquals(_tagSidebarReadCancellation,readCancellation))
                _tagSidebarReadCancellation=null;
        }
    }

    private void RenderTagRows()
    {
        if (TagRowsPanel is null) return;
        var selected = TagTargetImageIds();
        if (!_tagSidebarCountImageIds.SequenceEqual(selected)) return;
        var projected = _tagDraft.ProjectCounts(selected, _tagSidebarOriginalTags);
        TagRowsPanel.Children.Clear();
        var allOnly = TagLogicAnd.IsChecked == true;
        var filtered = projected
            .Where(pair => !allOnly || pair.Value == selected.Length)
            .OrderBy(pair => pair.Key, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        // The person/tag glyph keeps its original bare content template.
        // Removal uses the shared clear style; one template serves all person buttons.
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentProperty,
            new System.Windows.TemplateBindingExtension(ContentControl.ContentProperty));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;
        foreach (var pair in filtered)
        {
            var row = new DockPanel { Margin = new Thickness(3, 5, 3, 5) };
            var remove = new Button
            {
                ToolTip = UiLanguage.T("Tag aus allen ausgewählten Bildern entfernen"),
                Width = 22, Height = 22,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            remove.SetResourceReference(FrameworkElement.StyleProperty,"PcasaSearchClearButtonStyle");
            remove.Click += (_, _) => StageTagChange(pair.Key, remove: true);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var personGlyph = new Button
            {
                Tag = "person-tag",
                Content = _faceAssignedTagKeys.Contains(pair.Key)||IsPersonTag(pair.Key)
                    ? new TextBlock
                    {
                        Text = _faceAssignedTagKeys.Contains(pair.Key) ? "☻" : "👤",
                        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Symbol"),
                        FontSize = 14
                    }
                    : CreateOrdinaryTagGlyph(),
                Width = 22, Height = 22,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Template = template,
                Cursor = System.Windows.Input.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_personTagMutation
            };
            personGlyph.Click += async (_, _) =>
            {
                if(FaceReviewActive&&!_viewerOpen&&IsPersonTag(pair.Key))
                    await AssignReviewSelectionAsync(pair.Key);
                else await TogglePersonTagAsync(pair.Key);
            };
            DockPanel.SetDock(personGlyph, Dock.Left);
            row.Children.Add(personGlyph);
            var label=new TextBlock {
                Text = $"{pair.Key}  [{pair.Value}]",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = pair.Key
            };
            if(_viewerOpen&&(_faceAssignedTagKeys.Contains(pair.Key)||IsPersonTag(pair.Key)))
            {
                label.Cursor=System.Windows.Input.Cursors.Hand;
                label.MouseLeftButtonUp+=async (_,e)=>{e.Handled=true;await ToggleViewerPersonFocusAsync(pair.Key);};
            }
            else if(FaceReviewActive&&!_viewerOpen&&IsPersonTag(pair.Key))
            {
                label.Cursor=System.Windows.Input.Cursors.Hand;
                label.MouseLeftButtonUp+=async (_,e)=>{e.Handled=true;await AssignReviewSelectionAsync(pair.Key);};
            }
            row.Children.Add(label);
            TagRowsPanel.Children.Add(row);
        }
    }

    private Viewbox CreateOrdinaryTagGlyph()
    {
        // Match the exact footer TagSidebarButton geometry, including the hole.
        var canvas=new Canvas{Width=24,Height=24};
        var shape=new System.Windows.Shapes.Path{
            Data=System.Windows.Media.Geometry.Parse("M 2,3 L 12,3 L 22,13 L 13,22 L 2,11 Z"),
            Fill=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4D,0x9E,0xDB)),
            StrokeThickness=1};
        shape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"PcasaTextBrush");
        canvas.Children.Add(shape);
        var hole=new System.Windows.Shapes.Ellipse{Width=3.2,Height=3.2};
        hole.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"PcasaPanelBrush");
        Canvas.SetLeft(hole,5);Canvas.SetTop(hole,6);canvas.Children.Add(hole);
        return new Viewbox{Width=14,Height=14,Child=canvas};
    }

    private async void TagLogic_Changed(object sender, RoutedEventArgs e)
    {
        if (TagRowsPanel is not null && _sidebarMode == "Tags")
            await RefreshTagSidebarAsync();
    }

    private bool _tagWriteActive;

    private bool _tagRecoveryQueued;
    // V1 remains registered for durable packages written by older PCasa versions.
    // New recoveries use a SINGLE replayable step, with pending_tag_edits as truth.
    private const string TagRecoveryType = "tag-recovery-v2";

    // An immutable ordered image-ID snapshot is the package recipe. The
    // pending_tag_edits table remains the ONLY durable user-intent queue.
    // Replaying a step reads CURRENT revisions, so new tag intents always win.
    private SchedulerTaskPackage BuildTagRecoveryPackage(string key, string payload)
    {
        var ids = System.Text.Json.JsonSerializer.Deserialize<long[]>(payload)
            ?? throw new InvalidDataException("Ungültiger Wiederherstellungsauftrag.");
        var package = new SchedulerTaskPackage(key);
        for (var i = 0; i < ids.Length; i++)
        {
            var imageId = ids[i];
            var completed = i + 1;
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                var repo = new ImageTagRepository(_database);
                var edits = repo.PendingEditsForImage(imageId);
                if (edits.Count > 0)
                {
                    TryWriteOriginal(OriginalWriteFailureRepository.Tags,
                        key, imageId, GetOriginalImagePath(imageId), token, () =>
                    {
                        using var writerLease = MetadataWriteScope.RentWriter();
                        var writer = writerLease.Value;
                        repo.ApplyPendingImageEdits(imageId, edits, writer, token,
                            path => _scheduler.ReportProgress(key,
                                "Tags in Originaldateien schreiben",
                                completed - 1, ids.Length, path));
                    });
                }
                _scheduler.ReportProgress(key, "Tags schreiben",
                    completed, ids.Length);
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        _ = RefreshPendingTagDotsAsync()));
                return Task.CompletedTask;
            });
        }
        return package;
    }

    // One immutable scheduler step, not one cursor step per image: every
    // successful file write removes only its confirmed revisions from
    // pending_tag_edits. If a NAS image is unavailable, a later replay starts
    // from that authoritative backlog without revisiting confirmed writes.
    // A failed image never becomes a completed scheduler step.
    private SchedulerTaskPackage BuildTagRecoveryPackageV2(string key,string payload)
        =>BuildPendingTagWritePackage(key,payload,null);

    private SchedulerTaskPackage BuildManualFaceTagWritePackage(string key,string payload)
    {
        if(!key.StartsWith(FaceDecisionCommitter.TagWriteKeyPrefix,StringComparison.Ordinal))
            throw new InvalidDataException("Ungültiger Personen-Tag-Auftrag.");
        return BuildPendingTagWritePackage(key,payload,key);
    }

    // One writer, two admission scopes: manual face intents have their own
    // immutable P0 receipt; automatic recovery never reserves those jobs.
    private SchedulerTaskPackage BuildPendingTagWritePackage(string key,string payload,string? ownerKey)
    {
        if (payload != "{}")
            throw new InvalidDataException("Ungültiger Tag-Wiederherstellungsauftrag.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            var repo = new ImageTagRepository(_database);
            // Failed originals are parked for deliberate review. They stay
            // pending in SQLite, but must never spin through P0 recovery.
            var errorStore = _originalWriteFailures;
            errorStore.ParkUnsupportedPendingTags();
            var parked = errorStore.Unresolved()
                .Where(error => error.Kind == OriginalWriteFailureRepository.Tags)
                .Select(error => error.ImageId).ToHashSet();
            var images = repo.PendingImagePaths(ownerKey,excludeActiveFaceWrites:ownerKey is null)
                .Where(image => !parked.Contains(image.ImageId)).ToArray();
            var failures = new List<string>();
            var unreachableRoots = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
            var confirmed = 0;
            _scheduler.ReportProgress(key, "Tags in Originaldateien schreiben",
                0, images.Length);
            foreach (var (imageId, originalPath) in images)
            {
                // This legacy single-step recovery has a per-image SQLite
                // acknowledgment. Finish the last original before yielding.
                if (_scheduler.GracefulShutdownRequested)
                    throw new OperationCanceledException(
                        "Tag-Wiederherstellung nach letztem Original geparkt.");
                token.ThrowIfCancellationRequested();
                var root = Path.GetPathRoot(originalPath) ?? originalPath;
                // A single offline mapped NAS/share must not prevent the
                // remaining reachable originals (notably C:) from writing.
                // This is only a per-attempt shortcut: the scheduler alone
                // owns the durable retry and unchanged P0 priority.
                if (unreachableRoots.Contains(root))
                    continue;
                if (!_scheduler.SourceAvailability.CanAccess(originalPath, token))
                {
                    if (unreachableRoots.Add(root))
                        failures.Add("Quelle nicht erreichbar: " + root);
                    continue;
                }
                try
                {
                    var edits = repo.PendingEditsForImage(imageId);
                    if (edits.Count > 0)
                    {
                        bool wrote=TryWriteOriginal(OriginalWriteFailureRepository.Tags,
                            key, imageId, originalPath, token, () =>
                        {
                            using var writerLease = MetadataWriteScope.RentWriter();
                        var writer = writerLease.Value;
                            repo.ApplyPendingImageEdits(imageId, edits, writer, token,
                                path => _scheduler.ReportProgress(key,
                                    "Tags in Originaldateien schreiben",
                                    confirmed, images.Length, path));
                        });
                        if(!wrote)failures.Add(imageId+": "+originalPath);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // Never retire the durable job as Completed after an
                    // unsuccessful original write. Keep its original P0
                    // priority and pending DB intents for the next recovery.
                    failures.Add(imageId + ": " + ex.Message);
                    PCasaDiagnostics.Write("Tags.RecoveryWrite", ex);
                    if (ex is IOException or UnauthorizedAccessException &&
                        !_scheduler.SourceAvailability.CheckAfterSourceError(
                            originalPath, token) && unreachableRoots.Add(root))
                        PCasaDiagnostics.WriteMessage("Tags.RecoveryOfflineRoot",
                            $"Source={root}; remaining originals on this source " +
                            "skipped until the common scheduler gate retries.");
                }
                // Count only originals whose pending revisions have been
                // confirmed and removed from SQLite, not attempted writes.
                // An unreachable NAS file must never make the global counter
                // appear complete while its red pending marker remains.
                if (repo.PendingEditsForImage(imageId).Count == 0)
                    confirmed++;
                _scheduler.ReportProgress(key, "Tags schreiben",
                    confirmed, images.Length);
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        _ = RefreshPendingTagDotsAsync()));
            }
            var parkedAfter = errorStore.Unresolved()
                .Where(error => error.Kind == OriginalWriteFailureRepository.Tags)
                .Select(error => error.ImageId).ToHashSet();
            var remaining = repo.PendingImagePaths(ownerKey,excludeActiveFaceWrites:ownerKey is null)
                .Any(pending => !parkedAfter.Contains(pending.ImageId));
            if (remaining)
            {
                _scheduler.ReportProgress(key,
                    "Tag-Schreibfehler – Aufträge bleiben vorgemerkt",
                    confirmed, images.Length);
                throw new DurablePackageRetryException(
                    "Tag-Schreibaufträge weiterhin offen (" +
                    failures.Count + " Fehler). " +
                    string.Join("; ", failures.Take(3)));
            }
            return Task.CompletedTask;
        });
        return package;
    }

    // The scheduler journal provides identity/order. This is ONLY a WPF
    // projection of recovered user work, registered before the workers start
    // restored packages. The presenter does not own or execute the jobs.
    private readonly HashSet<string> _recoveredTagPresentationKeys =
        new(StringComparer.Ordinal);

    private void RestoreVisiblePendingTagPackages()
        => RestoreVisiblePendingTagPackagesCore(null);

    private void RestoreVisiblePendingTagPackage(string key)
        => RestoreVisiblePendingTagPackagesCore(key);

    private void RestoreVisiblePendingTagPackagesCore(string? onlyKey)
    {
        var pending = new DurablePackageJournal(_database).Pending()
            .Where(p => p.State != "deferred" &&
                (p.Type is "tag-edit-v1" or "tag-edit-v2" or
                    "tag-recovery-v1" or "tag-recovery-v2" or FaceDecisionCommitter.TagWriteRecipeType) &&
                (onlyKey is null || p.Key == onlyKey))
            .ToArray();
        if (pending.Length == 0) return;
        // The OLD UI multiplied the entire database backlog by the number
        // of recovered packages (e.g. 1,000 pending photos * 50 packages =
        // "50,000 writes"). A package's immutable recipe, NOT the global
        // pending table, defines that package's file-write steps.
        // Two genuinely separate packages for one image count twice.
        var repo=new ImageTagRepository(_database);
        var pendingImageCount=repo.PendingImagePaths(excludeActiveFaceWrites:true).Count;
        foreach (var record in pending)
        {
            int total;
            int confirmed;
            try
            {
                if (record.Type is "tag-edit-v1" or "tag-edit-v2")
                {
                    var recipe = System.Text.Json.JsonSerializer
                        .Deserialize<DurableTagEdit>(record.Payload)
                        ?? throw new InvalidDataException("Ungültiges Tag-Paket.");
                    total = recipe.ImageIds.Length;
                    // First persisted step commits SQLite, not a file write.
                    confirmed = Math.Clamp(record.CompletedSteps - 1, 0, total);
                }
                else if (record.Type == "tag-recovery-v1")
                {
                    total = System.Text.Json.JsonSerializer
                        .Deserialize<long[]>(record.Payload)?.Length
                        ?? throw new InvalidDataException("Ungültiges altes Tag-Paket.");
                    confirmed = Math.Clamp(record.CompletedSteps, 0, total);
                }
                else
                {
                    total = record.Type==FaceDecisionCommitter.TagWriteRecipeType
                        ?repo.PendingImagePaths(record.Key).Count:pendingImageCount;
                    confirmed = 0;
                }
            }
            catch (Exception ex)
            {
                // An unreadable recipe must remain in the durable scheduler
                // journal, but cannot justify an invented progress number.
                PCasaDiagnostics.Write("Tags.ProgressRecipe", ex);
                total = 0;
                confirmed = 0;
            }
            _recoveredTagPresentationKeys.Add(record.Key);
            BeginVisibleManualOperation(record.Key,
                "Tags in Originaldateien schreiben", total);
            SeedVisibleTagSeriesCheckpoint(record.Key, confirmed);
        }
    }

    private async Task ObserveRecoveredTagOperationAsync(Task completion, string key)
    {
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (DurablePackageRetryException ex)
        {
            PCasaDiagnostics.Write("Tags.RecoveredDeferred", ex);
            // File-write failures are listed only under Extras > Schreibfehler.
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.RecoveredWrite", ex);
            // File-write failures are listed only under Extras > Schreibfehler.
        }
        finally
        {
            _recoveredTagPresentationKeys.Remove(key);
            if (!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                _ = RefreshPendingTagDotsAsync();
                if(!_shutdownStarted)ScheduleCatalogGalleryPublication();
                // Old V1/edited packages may have left file writes pending.
                // Reuse the one durable v2 recipe; never create a second worker.
                StartPendingTagDrain();
            }
        }
    }

    // A failed V2 recovery can remain queued in the durable ledger even
    // after a DIFFERENT later manual package has written its last pending
    // original. Since the V2 recipe is precisely "drain pending_tag_edits",
    // an empty authoritative backlog means that orphaned recipe is satisfied.
    // Never retire an actively scheduled recovery or any real user edit.
    private async Task ReconcileSatisfiedTagRecoveryAsync()
    {
        var completed=await Task.Run(()=>
        {
            var journal=DurablePackageJournal.OpenExisting(_database);
            var keys=new List<string>();
            foreach(var record in journal.Pending().Where(p=>p.Type==TagRecoveryType&&p.Payload=="{}"))
            {
                if(_scheduler.HasLiveExecution(record.Key))continue;
                journal.SetState(record.Key,"completed",completed:1);
                keys.Add(record.Key);
            }
            return keys;
        });
        if(_shutdownStarted)return;
        foreach(var key in completed)
        {
            _recoveredTagPresentationKeys.Remove(key);
            EndVisibleManualOperation(key);
            PCasaDiagnostics.WriteMessage("Tags.RecoverySatisfied",
                "Offener Wiederherstellungsauftrag durch bestätigte SQLite-Originaldateiänderungen erledigt: "+key);
        }
    }

    private bool _tagRecoveryAdmissionReading;
    private bool _tagRecoveryAdmissionDirty;
    private bool CanStartPendingTagDrain()
        => !_shutdownStarted&&!Dispatcher.HasShutdownStarted&&!FaceAnalysisInProgress&&
            !_scheduler.Snapshot().Any(job=>job.Key.StartsWith("direct:tags:",StringComparison.Ordinal)&&
                job.State is SchedulerJobState.Queued or SchedulerJobState.Running or SchedulerJobState.YieldRequested);

    private async void StartPendingTagDrain()
    {
        if (!IsWorkspaceHost) { _workspaceHost.StartPendingTagDrain(); return; }
        if(!CanStartPendingTagDrain())return;
        if(_tagRecoveryAdmissionReading){_tagRecoveryAdmissionDirty=true;return;}
        _tagRecoveryAdmissionReading=true;
        try
        {
            do
            {
                _tagRecoveryAdmissionDirty=false;
                var imageIds=await Task.Run(()=>
                {
                    var parked=_originalWriteFailures.Unresolved()
                        .Where(error=>error.Kind==OriginalWriteFailureRepository.Tags)
                        .Select(error=>error.ImageId).ToHashSet();
                    return new ImageTagRepository(_database).PendingImagePaths(excludeActiveFaceWrites:true)
                        .Select(edit=>edit.ImageId).Where(id=>!parked.Contains(id)).ToArray();
                });
                if(!CanStartPendingTagDrain())return;
                if(imageIds.Length==0)
                {
                    await ReconcileSatisfiedTagRecoveryAsync();
                    continue;
                }
                if(_tagRecoveryQueued||
                   _scheduler.HasActiveDurablePackageType(TagRecoveryType)||
                   _scheduler.HasActiveDurablePackageType("tag-recovery-v1")||
                   _scheduler.HasActiveDurablePackageType("tag-edit-v1")||
                   _scheduler.HasActiveDurablePackageType("tag-edit-v2"))return;
                _tagRecoveryQueued=true;
                var key="tags:recover:"+Guid.NewGuid().ToString("N");
                try
                {
                    const string payload="{}";
                    var package=BuildTagRecoveryPackageV2(key,payload);
                    BeginVisibleManualOperation(key,"Tags in Originaldateien schreiben",imageIds.Length);
                    var task=await _scheduler.AdmitDurablePackageAsync(package,
                        TagRecoveryType,payload,SchedulerPriority.ManualAction);
                    _=ObserveTagRecoveryAsync(task,key);
                    _=RefreshPendingTagDotsAsync();
                }
                catch(Exception ex)
                {
                    _tagRecoveryQueued=false;
                    EndVisibleManualOperation(key);
                    PCasaDiagnostics.Write("Tags.RecoveryQueue",ex);
                }
            }while(_tagRecoveryAdmissionDirty&&CanStartPendingTagDrain());
        }
        catch(Exception ex){PCasaDiagnostics.Write("Tags.RecoveryAdmission",ex);}
        finally{_tagRecoveryAdmissionReading=false;}
    }

    private async Task ObserveTagRecoveryAsync(Task completion, string key)
    {
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (DurablePackageRetryException ex)
        {
            PCasaDiagnostics.Write("Tags.RecoveryDeferred", ex);
            // File-write failures are listed only under Extras > Schreibfehler.
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.Recovery", ex);
            // File-write failures are listed only under Extras > Schreibfehler.
        }
        finally
        {
            _tagRecoveryQueued = false;
            if (!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                _ = RefreshPendingTagDotsAsync();
                if(!_shutdownStarted)ScheduleCatalogGalleryPublication();
            }
        }
    }

    private readonly TagEditDraft _tagDraft = new();
    private IReadOnlySet<string> _personTagKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> _faceAssignedTagKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _draftPersonTags = new(StringComparer.OrdinalIgnoreCase);
    private bool _personTagMutation;

    private bool IsPersonTag(string tag)
        => _draftPersonTags.Contains(tag) || _personTagKeys.Contains(tag);

    private void StageTagAddition(string value, bool fromSuggestion = false)
    {
        var tag = value.Trim();
        if (tag.Length == 0 || _tagWriteActive || TagTargetImageIds().Length == 0)
        {
            StageTagChange(value, remove: false);
            return;
        }
        if (TagPersonCheckBox.IsChecked == true || (fromSuggestion && IsPersonTag(tag)))
            _draftPersonTags.Add(tag);
        StageTagChange(tag, remove: false);
    }

    private async Task TogglePersonTagAsync(string tag)
    {
        if (_personTagMutation || _shutdownStarted) return;
        // A newly staged tag has no committed keyword yet. Its person mark
        // belongs to the same draft and Cancel discards it.
        bool persisted = _tagSidebarOriginalTags.Values.Any(set => set.Contains(tag));
        if (_draftPersonTags.Remove(tag) && !_personTagKeys.Contains(tag))
        {
            RenderTagRows();
            return;
        }
        if (!persisted && !_personTagKeys.Contains(tag))
        {
            _draftPersonTags.Add(tag);
            RenderTagRows();
            return;
        }
        var enable = !_personTagKeys.Contains(tag);
        _personTagMutation = true;
        RenderTagRows();
        try
        {
            var completion=await _scheduler.AdmitSessionWriteAsync("face:person-tag:" + Guid.NewGuid().ToString("N"),
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    new PersonTagOperations(_database).Set(tag, enable);
                    return Task.CompletedTask;
                });
            await completion;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Tags.PersonClassification", ex); }
        finally
        {
            _personTagMutation = false;
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
                await RefreshTagSidebarAsync();
        }
    }

    // Draft changes never mutate SQLite or the originals. One OK is one package.
    private void StageTagChange(string tag, bool remove)
    {
        tag = tag.Trim();
        if (tag.Length == 0 || _tagWriteActive) return;
        var ids = TagTargetImageIds();
        if (ids.Length == 0)
        {
            StatusText.Text = UiLanguage.T("Zuerst Bilder auswählen.");
            return;
        }
        _tagDraft.Stage(ids, tag, remove);
        if (!remove) TagEntryBox.Clear();
        RefreshTagDraftControls();
    }

    private void RefreshTagDraftControls()
    {
        // A single draft owns ALL selections. The current Tag list remains
        // the projection for the selected photos, not a second draft list.
        TagDraftOkButton.IsEnabled = _tagDraft.HasChanges && !_tagWriteActive;
        TagDraftCancelButton.IsEnabled = _tagDraft.HasChanges && !_tagWriteActive;
        TagDraftSummaryText.Text = _tagDraft.HasChanges
            ? UiLanguage.Format("{0:N0} Bilder · {1:N0} Änderungen vorgemerkt",
                _tagDraft.ImageCount, _tagDraft.ChangeCount)
            : string.Empty;
        TagDraftSummaryText.Visibility = _tagDraft.HasChanges
            ? Visibility.Visible : Visibility.Collapsed;
        RenderTagRows();
    }

    private async void TagDraftCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_tagWriteActive) return;
        _tagDraft.Clear();
        _draftPersonTags.Clear();
        TagEntryBox.Clear();
        RefreshTagDraftControls();
        // Discard the entire draft and reload the unchanged, authoritative
        // tag list for the selected images. No SQLite or file mutation.
        await RefreshTagSidebarAsync();
    }

    private sealed record DurableTagChange(string Tag, bool Remove);
    private sealed record DurableTagImageEdit(long ImageId, DurableTagChange[] Changes);
    // Optional ImageEdits leaves old tag-edit-v1 recipes readable without
    // migrations. Newly submitted tag-edit-v2 recipes express per-image changes.
    private sealed record DurableTagEdit(long[] ImageIds, DurableTagChange[] Changes,
        DurableTagImageEdit[]? ImageEdits = null, string[]? PersonTags = null);

    // Exactly reproducible steps: one local commit, then one step per image.
    // A restart never needs an in-memory closure to reconstruct this package.
    private SchedulerTaskPackage BuildTagEditPackage(string key, string payload)
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<DurableTagEdit>(payload)
            ?? throw new InvalidDataException("Ungültiger Tag-Auftrag.");
        var perImage = request.ImageEdits is { Length: > 0 }
            ? request.ImageEdits.Select(entry =>
                (ImageId: entry.ImageId, Edits: (IReadOnlyList<(string Tag, bool Remove)>)
                    entry.Changes.Select(edit => (edit.Tag, edit.Remove)).ToArray()))
                .ToArray()
            : request.ImageIds.Select(id =>
                (ImageId: id, Edits: (IReadOnlyList<(string Tag, bool Remove)>)
                    request.Changes.Select(edit => (edit.Tag, edit.Remove)).ToArray()))
                .ToArray();
        if (perImage.Length != request.ImageIds.Length ||
            !perImage.Select(entry => entry.ImageId).SequenceEqual(request.ImageIds) ||
            perImage.Any(entry => entry.Item2.Count == 0) ||
            perImage.Select(entry => entry.ImageId).Distinct().Count() != perImage.Length)
            throw new InvalidDataException("Ungültige bildbezogene Tag-Aufträge.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            // ONE atomic SQLite intent/projection commit for the entire
            // multi-selection draft. Only then begin per-original write steps.
            var repository=new ImageTagRepository(_database);
            var count=repository.QueueTagEdits(perImage,ownerKey:key,personTags:request.PersonTags,recordFaceRegions:true);
            FaceDecisionCommitter.ActivateRegionWrites(_scheduler,repository.RegionWrites);
            _scheduler.ReportProgress(key, "Tags lokal gesichert", 0,
                request.ImageIds.Length);
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(() =>
                    _ = PublishTagCommitAsync(key, count)));
            return Task.CompletedTask;
        });
        for (var i = 0; i < request.ImageIds.Length; i++)
        {
            var id = request.ImageIds[i];
            var completed = i + 1;
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                var repo = new ImageTagRepository(_database);
                var edits = repo.PendingEditsForImage(id);
                if (edits.Count > 0)
                {
                    TryWriteOriginal(OriginalWriteFailureRepository.Tags, key,
                        id, GetOriginalImagePath(id), token, () =>
                    {
                        using var writerLease = MetadataWriteScope.RentWriter();
                        var writer = writerLease.Value;
                        repo.ApplyPendingImageEdits(id, edits, writer, token,
                            path => _scheduler.ReportProgress(key,
                                "Tags in Originaldateien schreiben",
                                completed - 1, request.ImageIds.Length, path));
                    });
                }
                _scheduler.ReportProgress(key, "Originaldateien schreiben",
                    completed, request.ImageIds.Length);
                if (!Dispatcher.HasShutdownStarted)
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        _ = RefreshPendingTagDotsAsync()));
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private bool _closeAfterTagAdmission;

    private async void TagDraftOk_Click(object sender, RoutedEventArgs e)
    {
        if (_tagWriteActive || !_tagDraft.HasChanges) return;
        var snapshot = _tagDraft.Snapshot();
        var ids = snapshot.Select(entry => entry.ImageId).ToArray();
        var single = ids.Length == 1;
        var key = "tags:package:" +
            Guid.NewGuid().ToString("N");
        var payload = System.Text.Json.JsonSerializer.Serialize(new DurableTagEdit(
            ids, Array.Empty<DurableTagChange>(),
            snapshot.Select(entry => new DurableTagImageEdit(entry.ImageId,
                entry.Changes.Select(edit =>
                    new DurableTagChange(edit.Tag, edit.Remove)).ToArray())).ToArray(),
            _draftPersonTags.ToArray()));
        var package = BuildTagEditPackage(key, payload);

        _tagWriteActive = true;
        RefreshTagDraftControls();
        try
        {
            BeginVisibleManualOperation(key,
                "Tags in Originaldateien schreiben", ids.Length);
            var completion = await _scheduler.AdmitDurablePackageAsync(package,
                "tag-edit-v2", payload, SchedulerPriority.ManualAction);
            _ = ObserveTagPackageAsync(completion, key);
            // The edit is accepted. The next manual action MUST be possible
            // immediately, even if this package later waits for slow I/O.
            _tagDraft.Clear();
            _draftPersonTags.Clear();
            TagEntryBox.Clear();
            if (!single)
                StatusText.Text = UiLanguage.T("Tag-Paket P0 vorgemerkt · SQLite und Originaldateien folgen");
        }
        catch (Exception ex)
        {
            EndVisibleManualOperation(key);
            PCasaDiagnostics.Write("Tags.PackageQueue", ex);
            StatusText.Text = UiLanguage.T("Tag-Paket konnte nicht eingeplant werden");
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Tag-Änderung fehlgeschlagen"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _tagWriteActive = false;
            RefreshTagDraftControls();
            if(_closeAfterTagAdmission)
            {
                _closeAfterTagAdmission=false;
                Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }

    private async Task PublishTagCommitAsync(string key, int changes)
    {
        StatusText.Text = UiLanguage.Format("Tag-Paket: {0} Änderungen lokal gesichert · Dateien folgen", changes);
        await RefreshTagSidebarAsync();
        if (_browseInitialized && _browsePageCache is not null &&
            (_peopleWorkspace || _personFilterIds.Count>0 || CurrentGallerySearch.Length!=0))
            await ApplyBackgroundTagFilterAsync();
        if(_peopleWorkspace&&_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        _ = RefreshPendingTagDotsAsync();
    }

    private async Task ObserveTagPackageAsync(Task completion, string key)
    {
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.PackageWrite", ex);
            if (!Dispatcher.HasShutdownStarted)
            {
                StatusText.Text = UiLanguage.T("Tag-Schreibfehler – Änderungen in SQLite weiterhin offen");
                // Final reconciliation below handles both success and
                // failure after the last manual tag package has finished.
            }
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                _ = RefreshPendingTagDotsAsync();
                if(!_shutdownStarted)ScheduleCatalogGalleryPublication();
                // Earlier failures may have been held behind other active
                // tag-edit-v1 jobs. Only the LAST completion can start the
                // one durable V2 drain; never create a second writer queue.
                StartPendingTagDrain();
            }
        }
    }

    private CancellationTokenSource? _tagSuggestionCancellation;
    private int _tagSuggestionVersion;
    private bool _acceptingTagSuggestion;

    private void TagEntryClear_Click(object sender, RoutedEventArgs e)
    {
        TagEntryBox.Clear();
        TagEntryBox.Focus();
    }

    private async void TagEntry_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TagEntryClearButton is not null)
            TagEntryClearButton.Visibility =
                string.IsNullOrEmpty(TagEntryBox.Text)
                    ? Visibility.Collapsed : Visibility.Visible;
        if (TagPersonCheckBox is not null)
            TagPersonCheckBox.IsChecked = IsPersonTag(TagEntryBox.Text.Trim());
        if (_acceptingTagSuggestion || TagSuggestionsPopup is null ||
            _scheduler is null || _database is null) return;
        var query = TagEntryBox.Text.Trim();
        var version = ++_tagSuggestionVersion;
        _tagSuggestionCancellation?.Cancel();
        _tagSuggestionCancellation?.Dispose();
        _tagSuggestionCancellation = null;
        TagSuggestionsPopup.IsOpen = false;
        TagSuggestionsList.ItemsSource = null;
        var targetIds=TagTargetImageIds();
        if (query.Length == 0 || targetIds.Length == 0) return;
        var cancellation = new CancellationTokenSource();
        _tagSuggestionCancellation = cancellation;
        try
        {
            await Task.Delay(150, cancellation.Token);
            var suggestions = await _galleryCatalogReader.ReadAsync(
                token => new ImageTagRepository(_database)
                    .SuggestExistingTags(query, int.MaxValue, token),
                () => version == _tagSuggestionVersion,
                cancellationToken: cancellation.Token);
            if (cancellation.IsCancellationRequested ||
                version != _tagSuggestionVersion ||
                !targetIds.SequenceEqual(TagTargetImageIds()) ||
                !string.Equals(TagEntryBox.Text.Trim(), query,
                    StringComparison.Ordinal)) return;
            TagSuggestionsList.ItemsSource = suggestions;
            TagSuggestionsList.SelectedIndex = suggestions.Count > 0 ? 0 : -1;
            TagSuggestionsPopup.IsOpen = suggestions.Count > 0 &&
                TagEntryBox.IsKeyboardFocusWithin;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Tags.Suggestions", ex);
        }
    }

    private void AcceptTagSuggestion(string value)
    {
        _tagSuggestionVersion++;
        _tagSuggestionCancellation?.Cancel();
        _acceptingTagSuggestion = true;
        try
        {
            TagSuggestionsPopup.IsOpen = false;
            // Selection stages the tag immediately; the existing OK button
            // remains responsible for committing the edits.
            StageTagAddition(value, fromSuggestion: true);
            TagEntryBox.Focus();
        }
        finally { _acceptingTagSuggestion = false; }
    }

    private void TagSuggestion_MouseUp(object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    {
        // Clicking or dragging the scrollbar must not accept the
        // previously highlighted suggestion.
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(TagSuggestionsList,source) is ListBoxItem { DataContext: string suggestion })
        {
            AcceptTagSuggestion(suggestion);
            e.Handled = true;
        }
    }

    private void TagAdd_Click(object sender, RoutedEventArgs e)
    {
        TagSuggestionsPopup.IsOpen = false;
        StageTagAddition(TagEntryBox.Text);
    }

    private void TagEntry_KeyDown(object sender,
        System.Windows.Input.KeyEventArgs e)
    {
        if (TagSuggestionsPopup.IsOpen && TagSuggestionsList.Items.Count > 0)
        {
            if (e.Key is System.Windows.Input.Key.Down or
                System.Windows.Input.Key.Up)
            {
                var direction = e.Key == System.Windows.Input.Key.Down ? 1 : -1;
                TagSuggestionsList.SelectedIndex = Math.Clamp(
                    TagSuggestionsList.SelectedIndex + direction, 0,
                    TagSuggestionsList.Items.Count - 1);
                TagSuggestionsList.ScrollIntoView(TagSuggestionsList.SelectedItem);
                e.Handled = true;
                return;
            }
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                TagSuggestionsPopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (e.Key == System.Windows.Input.Key.Enter &&
                TagSuggestionsList.SelectedItem is string selected)
            {
                AcceptTagSuggestion(selected);
                e.Handled = true;
                return;
            }
        }
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            StageTagAddition(TagEntryBox.Text);
        }
    }

    private void StopTagWork()
    {
        CancelGalleryFilterProjection();
        _tagSearchCancellation?.Cancel();
        _tagSearchCancellation?.Dispose();
        _tagSearchCancellation = null;
        _tagBackfillCancellation?.Cancel();
        _tagSuggestionCancellation?.Cancel();
        _tagSuggestionCancellation?.Dispose();
        _tagSuggestionCancellation = null;
        // The backfill worker owns its token until it exits; avoid disposing
        // the cancellation source while WaitHandle is still in use.
    }
}



