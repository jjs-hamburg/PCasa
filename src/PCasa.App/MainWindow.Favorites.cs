using System.Windows;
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
        SyncFavoriteToggle();
    }

    private void SyncFavoriteToggle()
    {
        if(GalleryFavoriteToggle is null)return;
        var count=_selectedImageIds.Count;
        bool enabled=!_favoriteWriteActive&&_manualFaceReviewImages is null&&count>0;
        bool selected=count>0&&_selectedImageIds.All(_favoriteIds.Contains);
        GalleryFavoriteToggle.IsEnabled=enabled;
        GalleryFavoriteToggle.IsChecked=selected;
        GalleryFavoriteStar.Fill=selected?Brushes.Gold:Brushes.Transparent;
    }

    private async void GalleryFavorite_Click(object sender,RoutedEventArgs e)
    {
        if(_favoriteWriteActive||_manualFaceReviewImages is not null||_selectedImageIds.Count==0)return;
        var ids=_selectedImageIds.ToArray();
        bool favorite=!ids.All(_favoriteIds.Contains);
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
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.Favorite",ex);
            PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        finally{_favoriteWriteActive=false;SyncFavoriteToggle();}
    }
}
