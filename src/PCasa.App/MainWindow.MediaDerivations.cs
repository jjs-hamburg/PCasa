using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private RawOutputOptions _rawOutputOptions = RawOutputOptions.Load();

    private async void RawOutputOptions_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            string? example = null;
            if (_selectedImageIds.Count==1)
            {
                var paths=await SelectedGalleryPathsAsync(_selectedImageIds.ToArray());
                example=paths.FirstOrDefault();
            }
            var selectedId=(SelectedGalleryNavigationTree?.SelectedItem as TreeViewItem)?.Tag is FolderTreeTag tag
                ?tag.PhotoFolderId??_activePhotoFolderId:_activePhotoFolderId;
            var sourceFolder=CaptureTransferDefaultSource(_photoFolders,selectedId);
            var dialog=new RawOutputWindow(RawOutputOptions.Load(),settings:true,exampleSource:example,
                linkDevelopedFolders:LinkDevelopedFolders,linkSourceFolder:sourceFolder)
                {Owner=this};
            if(dialog.ShowDialog()!=true || dialog.Selection is not { } options)return;
            options.Save();
            _rawOutputOptions=options;
            BrowseSurface.SetDerivationIconOptions(options.ShowDeveloped,options.ShowPanoramaSources);
            foreach(var entry in _gpsFilmstripEntries)
                if(_gpsFilmstripIndexes.TryGetValue(entry.Id,out var index))
                    entry.UpdateStatus(index,options.ShowDeveloped,options.ShowPanoramaSources);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private async void LinkDevelopedFolders(string raw, string output)
    {
        const string label="Bildentwicklungen verknüpfen …";
        var key="raw:link:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperationForDirectory(key,UiLanguage.T(label),0,output);
        try
        {
            var result=await _scheduler.RunAsync(key,SchedulerPriority.ManualAction,token=>
            {
                var plan=new MediaDerivationRepository(_database).PlanDevelopedFolders(raw,output,
                    RawImageSource.IsRawPath,EditableImageFormats.SupportsExternalResult,
                    null,token);
                int done=0,added=0,existing=0,failed=0,ambiguous=plan.Ambiguous;
                foreach(var pair in plan.Pairs)
                {
                    token.ThrowIfCancellationRequested();
                    switch(PersistManualPortablePair(pair.Source,pair.Output,token))
                    {
                        case PortableLinkOutcome.Added: added++;break;
                        case PortableLinkOutcome.Existing: existing++;break;
                        case PortableLinkOutcome.Conflict: ambiguous++;break;
                        default: failed++;break;
                    }
                    _scheduler.ReportProgress(key,UiLanguage.T(label),++done,plan.Pairs.Count);
                }
                return (Added:added,Existing:existing,Unmatched:plan.Unmatched,Ambiguous:ambiguous,Failed:failed);
            },workKind:SchedulerWorkKind.Catalog);
            if(!_shutdownStarted)
            {
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
                StatusText.Text=UiLanguage.Format(
                    "{0:N0} neu verknüpft, {1:N0} bereits verknüpft, {2:N0} ohne Original, {3:N0} mehrdeutig.",
                    result.Added,result.Existing,result.Unmatched,result.Ambiguous);
                if(result.Failed>0)
                    StatusText.Text+=" "+UiLanguage.Format("{0:N0} konnten nicht verknüpft werden.",result.Failed);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally{EndVisibleManualOperation(key);}
    }

    private void AddDerivationContextMenu(ContextMenu menu,long imageId)
    {
        var item=new MenuItem{Header=UiLanguage.T("Verknüpfte Bilder"),Visibility=Visibility.Collapsed};
        item.Click+=(_,_)=>_=NavigateToRelatedImagesAsync(imageId);
        menu.Items.Add(item);
        _=UpdateDerivationContextAsync(item,imageId);
    }

    private Task<IReadOnlyList<RelatedMedia>> ReadRelatedImagesAsync(long imageId)
        => _galleryCatalogReader.ReadAsync(token=>
        {
            token.ThrowIfCancellationRequested();
            return new MediaDerivationRepository(_database).Related(imageId);
        });

    private async Task UpdateDerivationContextAsync(MenuItem item,long imageId)
    {
        try
        {
            var related=await ReadRelatedImagesAsync(imageId);
            if(!_shutdownStarted)
                item.Visibility=related.Count>0?Visibility.Visible:Visibility.Collapsed;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.RelatedMedia",ex);}
    }

    private async Task NavigateToRelatedImagesAsync(long imageId)
    {
        try
        {
            if(_shutdownStarted || _viewerOpen || _manualFaceReviewImages is not null)return;
            var navigationVersion=_explicitGalleryNavigationVersion;
            var related=await ReadRelatedImagesAsync(imageId);
            if(_shutdownStarted || _viewerOpen || navigationVersion!=_explicitGalleryNavigationVersion)return;
            var ids=related.Select(x=>x.ImageId).ToHashSet();
            if(ids.Count==0)return;
            if(_peopleWorkspace)await SwitchWorkspaceAsync(false);
            if(_displayedBrowseIndex.Count(x=>ids.Contains(x.ImageId))!=ids.Count)
            {
                TagSearchBox.Clear();
                // This explicit action owns filter publication; the delayed
                // text-change search must not restore a previous viewport.
                _tagSearchCancellation?.Cancel();
                _gpsAreaFilterIds=null;
                await ChangeGalleryAttributeFilterAsync("None",false);
                _scanGalleryPublicationDeferred=false;
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
            }
            var targets=_displayedBrowseIndex.Where(x=>ids.Contains(x.ImageId)).ToArray();
            if(targets.Length==0)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            var hiddenTargets=targets.Select(x=>x.PhotoFolderId)
                .Where(BrowseSurface.HiddenFolderIds.Contains).Distinct().ToArray();
            if(hiddenTargets.Length>0)
            {
                if(_appearance.FlatFolderView)
                {
                    // Retain every target folder of this jump, not only
                    // the folder of the first highlighted image.
                    _flatExplicitRevealIds.UnionWith(targets.Select(x=>x.PhotoFolderId));
                }
                else
                {
                    _bulkFolderExpansion=true;
                    try
                    {
                        foreach(var folderId in hiddenTargets)
                            if(GetCatalogTreeFolder(folderId) is { } tree)
                                for(var parent=ItemsControl.ItemsControlFromItemContainer(tree) as TreeViewItem;
                                    parent is not null;parent=ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem)
                                    parent.IsExpanded=true;
                    }
                    finally{_bulkFolderExpansion=false;}
                    SaveFolderTreeState();
                }
                UpdateGalleryFolderVisibility(preserveGalleryAnchor:false);
            }
            var visible=targets.Where(x=>!BrowseSurface.HiddenFolderIds.Contains(x.PhotoFolderId)).ToArray();
            if(visible.Length==0)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            var first=visible[0];
            MarkExplicitGalleryNavigation();
            _gallerySelection.SelectAll(visible,_selectedImageIds,followScope:false);
            ApplyGallerySelection();
            BrowseScrollViewer.UpdateLayout();
            if(BrowseSurface.GetImageAnchorOffset(first.ImageId,0) is double offset)
                ScrollToExplicitGalleryFolder(first.PhotoFolderId,offset);
            _activePhotoFolderId=first.PhotoFolderId;
            UpdateActiveFolderDisplay(first.PhotoFolderId,updateTreeSelection:true);
            System.Windows.Input.Keyboard.Focus(BrowseSurface);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }
}

