using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private HashSet<long> _favoriteIds=new();
    private bool _favoriteWriteInProgress;
    private bool _favoriteWriteActive { get=>_workspaceHost._favoriteWriteInProgress; set=>_workspaceHost._favoriteWriteInProgress=value; }

    private void ReloadFavorites()
    {
        _favoriteIds=new FavoriteRepository(_database).ReadIds();
        BrowseSurface.SetFavoriteIds(_favoriteIds);
        _favoriteFolders=new FavoriteRepository(_database).ReadFolders();
        SyncFavoriteToggle();
    }

    // The viewer targets its own sequence identity, not a gallery
    // selection that may have changed while an original is loading.
    private long? ViewerFavoriteImageId()
        =>_viewerOpen&&!_comparisonActive&&_viewerSequence is { } sequence&&
          _viewerCurrentIndex>=0&&_viewerCurrentIndex<sequence.Count
            ?sequence.At(_viewerCurrentIndex).ImageId:null;

    private void SyncFavoriteToggle()
    {
        if(GalleryFavoriteToggle is null||ViewerFavoriteToggle is null)return;
        var count=_selectedImageIds.Count;
        bool enabled=!_favoriteWriteActive&&_manualFaceReviewImages is null&&count>0;
        bool selected=count>0&&_selectedImageIds.All(_favoriteIds.Contains);
        GalleryFavoriteToggle.IsEnabled=enabled;
        GalleryFavoriteToggle.IsChecked=selected;
        GalleryFavoriteStar.Fill=selected?Brushes.Gold:Brushes.Transparent;
        var viewerId=ViewerFavoriteImageId();
        bool viewerSelected=viewerId is long id&&_favoriteIds.Contains(id);
        ViewerFavoriteToggle.IsEnabled=!_favoriteWriteActive&&viewerId.HasValue;
        ViewerFavoriteToggle.IsChecked=viewerSelected;
        ViewerFavoriteStar.Fill=viewerSelected?Brushes.Gold:Brushes.Transparent;
    }

    private async void GalleryFavorite_Click(object sender,RoutedEventArgs e)
    {
        if(_favoriteWriteActive||_manualFaceReviewImages is not null||_selectedImageIds.Count==0)return;
        await ToggleFavoritesAsync(_selectedImageIds.ToArray());
    }

    private void GalleryFavoriteMenu_Opened(object sender,RoutedEventArgs e)
    {
        if(sender is not ContextMenu menu||menu.Items.OfType<MenuItem>().FirstOrDefault() is not { } item)return;
        // Anchor to the folder displayed in the gallery when the menu opens,
        // not to a selection (which can span folders) or a gallery filter.
        var folder=_virtualFavoriteFolder??_activePhotoFolderId;
        item.Tag=folder;
        item.IsEnabled=folder.HasValue&&!_favoriteWriteActive&&
            !_peopleWorkspace&&_manualFaceReviewImages is null&&_favoriteIds.Count>0;
    }

    private async void ClearFolderFavorites_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:long folder}||_peopleWorkspace||_manualFaceReviewImages is not null)return;
        await ApplyFavoriteMutationAsync(store=>store.ClearFolder(folder));
    }

    private async void ViewerFavorite_Click(object sender,RoutedEventArgs e)
        =>await ToggleViewerFavoriteAsync();

    private Task ToggleViewerFavoriteAsync()
    {
        if(ViewerFavoriteImageId() is long id)return ToggleFavoritesAsync(new[]{id});
        SyncFavoriteToggle();
        return Task.CompletedTask;
    }

    private bool TryViewerFavoriteShortcut(Key key,ModifierKeys modifiers,bool repeat)
    {
        if(key!=Key.Space||modifiers!=ModifierKeys.None||ViewerFavoriteImageId() is null)return false;
        // Hold one press for exactly one toggle, including in fullscreen.
        // Consume repeats so a focused toolbar button cannot also activate.
        if(!repeat&&!_favoriteWriteActive)_=ToggleViewerFavoriteAsync();
        return true;
    }

    private Task ToggleFavoritesAsync(long[] ids)=>SetFavoritesAsync(ids,!ids.All(_favoriteIds.Contains));

    private Task SetFavoritesAsync(long[] ids,bool favorite)
        =>ids.Length==0?Task.CompletedTask:ApplyFavoriteMutationAsync(store=>store.Set(ids,favorite));

    private async Task ApplyFavoriteMutationAsync(Action<FavoriteRepository> mutate)
    {
        if(_favoriteWriteActive)return;
        _favoriteWriteActive=true;
        foreach(var window in WorkspaceWindows)window.SyncFavoriteToggle();
        try
        {
            var result=await Task.Run(()=>
            {
                var store=new FavoriteRepository(_database);
                mutate(store);
                return store.ReadIds();
            });
            foreach(var window in WorkspaceWindows.ToArray())
            {
                window._favoriteIds=result;
                window.BrowseSurface.SetFavoriteIds(result);
                _=window.RefreshVirtualCountsAsync();
                if(window._virtualFavoriteFolder is not null||(window._appearance.VirtualFoldersEnabled&&window._favoriteFolders.Values.Any(f=>f.Mode=="Virtual")))
                {
                    if(window._virtualFavoriteFolder is not null)window._selectedImageIds.IntersectWith(result);
                    await window.ApplyTagFilterAsync(scrollToTop:false);
                    window.ApplyGallerySelection();
                }
            }
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.Favorite",ex);
            PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        finally{_favoriteWriteActive=false;foreach(var window in WorkspaceWindows)window.SyncFavoriteToggle();}
    }
}
