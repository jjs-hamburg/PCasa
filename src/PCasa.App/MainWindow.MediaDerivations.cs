using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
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
            var dialog=new RawOutputWindow(RawOutputOptions.Load(),settings:true,exampleSource:example)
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

    private void AddDerivationContextMenu(ContextMenu menu,long imageId)
    {
        var item=new MenuItem{Header=UiLanguage.T("Verknüpfte Bilder"),Visibility=Visibility.Collapsed};
        menu.Items.Add(item);
        _=PopulateDerivationContextAsync(item,imageId);
    }

    private async Task PopulateDerivationContextAsync(MenuItem item,long imageId)
    {
        try
        {
            var related=await _scheduler.RunAsync("derivation:read:"+Guid.NewGuid().ToString("N"),
                SchedulerPriority.Interactive,
                token=>{token.ThrowIfCancellationRequested();return new MediaDerivationRepository(_database).Related(imageId);},
                workKind:SchedulerWorkKind.CatalogRead);
            if(_shutdownStarted)return;
            foreach(var group in related.GroupBy(r=>(r.Kind,r.IsSource)))
            {
                var title=group.Key.Kind==MediaDerivationKind.Raw
                    ? group.Key.IsSource?"RAW-Original":"Entwicklungsergebnisse"
                    : group.Key.IsSource?"Panorama-Ausgangsbilder":"Panoramen";
                var category=new MenuItem{Header=UiLanguage.T(title)};
                foreach(var target in group)
                {
                    var link=new MenuItem{Header=target.FileName};
                    link.Click+=(_,_)=>_=NavigateToRelatedImageAsync(target.ImageId);
                    category.Items.Add(link);
                }
                item.Items.Add(category);
            }
            item.Visibility=item.Items.Count>0?Visibility.Visible:Visibility.Collapsed;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.RelatedMedia",ex);}
    }

    private async Task NavigateToRelatedImageAsync(long id)
    {
        try
        {
            if(_shutdownStarted || _viewerOpen || _manualFaceReviewImages is not null)return;
            if(_peopleWorkspace)await SwitchWorkspaceAsync(false);
            if(!_displayedBrowseIndex.Any(x=>x.ImageId==id))
            {
                // A deliberate cross-relationship jump must also work from
                // the RAW-only filter. Reuse the normal filter publication.
                TagSearchBox.Clear();
                _gpsAreaFilterIds=null;
                await ChangeGalleryAttributeFilterAsync("None",false);
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
            }
            var target=_displayedBrowseIndex.FirstOrDefault(x=>x.ImageId==id);
            if(target is null)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            if(BrowseSurface.HiddenFolderIds.Contains(target.PhotoFolderId))
            {
                if(_appearance.FlatFolderView)_flatExplicitRevealId=target.PhotoFolderId;
                else if(GetCatalogTreeFolder(target.PhotoFolderId) is { } tree)
                    for(var parent=ItemsControl.ItemsControlFromItemContainer(tree) as TreeViewItem;
                        parent is not null;parent=ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem)
                        parent.IsExpanded=true;
                UpdateGalleryFolderVisibility(preserveGalleryAnchor:false);
            }
            if(BrowseSurface.GetImageAnchorOffset(id,0) is not double offset)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            MarkExplicitGalleryNavigation(target.PhotoFolderId);
            _gallerySelection.ClickKnown(target,System.Windows.Input.ModifierKeys.None,
                _displayedBrowseIndex,_selectedImageIds,BrowseSurface.HiddenFolderIds);
            ApplyGallerySelection();
            ScrollToExplicitGalleryFolder(target.PhotoFolderId,offset);
            UpdateActiveFolderDisplay(target.PhotoFolderId,updateTreeSelection:true);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }
}
