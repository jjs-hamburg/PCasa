using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private HashSet<long> _favoriteIds=new();
    private bool _favoriteWriteActive;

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

    private async Task SetFavoritesAsync(long[] ids,bool favorite)
    {
        if(_favoriteWriteActive||ids.Length==0)return;
        _favoriteWriteActive=true;
        SyncFavoriteToggle();
        try
        {
            var result=await Task.Run(()=>
            {
                var store=new FavoriteRepository(_database);
                store.Set(ids,favorite);
                return store.ReadIds();
            });
            _favoriteIds=result;
            BrowseSurface.SetFavoriteIds(result);
            if(_virtualFavoriteFolder is not null)
            {
                _selectedImageIds.IntersectWith(result);
                await ApplyTagFilterAsync();
                ApplyGallerySelection();
            }
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.Favorite",ex);
            PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        finally{_favoriteWriteActive=false;SyncFavoriteToggle();}
    }
}
