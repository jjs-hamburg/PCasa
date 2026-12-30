using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private SlideshowWindow? _slideshowWindow;

    private void SlideshowOptions_Click(object sender, RoutedEventArgs e)
    {
        var settingsWindow = new SlideshowSettingsWindow(SlideshowSettings.Load())
        {
            Owner = this
        };
        settingsWindow.ShowDialog();
    }

    private void SlideshowStart_Click(object sender, RoutedEventArgs e)
    {
        if (_slideshowWindow is { IsVisible: true })
        {
            _slideshowWindow.Activate();
            return;
        }
        if (!_browseInitialized || _displayedBrowseIndex.Count == 0)
            return;

        // A displayed image may occur in multiple sections. Preserve the
        // viewer occurrence or active virtual section before resolving a seed.
        var viewed=_viewerOpen&&_viewerSequence is { } current&&
            _viewerCurrentIndex>=0&&_viewerCurrentIndex<current.Count?current.At(_viewerCurrentIndex):null;
        var section=viewed is not null?viewed.VirtualSectionId:IntegratedVirtualGallery?CurrentVirtualGallerySection:null;
        var virtualRoot=viewed is null&&IntegratedVirtualGallery&&VirtualCollectionActive&&section is null;
        var (sequence,startIndex)=PhotoSequence.CreateSlideshow(_displayedBrowseIndex,
            BrowseSurface.HiddenFolderIds,viewed?.ImageId??_gallerySelection.FocusedId,
            section,virtualRoot,_viewerSettings.SequenceScope,BrowseSurface.GetVisibleIndexRanges());
        if(startIndex<0||sequence.Count==0)
        {
            PcasaDialog.Show(this,UiLanguage.T("Keine Fotos für die Slideshow."),
                UiLanguage.T("Slideshow"),MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }

        // The gallery may be reindexed while the slideshow is open.
        // An ordinal from this immutable sequence must never be reused
        // against a different, later page-cache index.
        var gallerySnapshot = _displayedBrowseIndex;
        _slideshowWindow = new SlideshowWindow(this, sequence, startIndex,
            _database, BrowseScrollViewer.Background,
            SlideshowSettings.Load(),
            index => ReferenceEquals(_displayedBrowseIndex, gallerySnapshot) &&
                _browsePageCache is { } pages &&
                pages.TryGet(index, out var bitmap) ? bitmap : null);
        _slideshowWindow.Closed += (_, _) =>
        {
            _slideshowWindow = null;
            if (!Dispatcher.HasShutdownStarted && !_shutdownStarted && !_viewerOpen)
                Keyboard.Focus(BrowseSurface);
        };
        _slideshowWindow.Show();
    }
}
