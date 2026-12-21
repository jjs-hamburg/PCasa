using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private long _gallerySortRequestVersion;
    // Describes the ordering of the CURRENT published index. It is not a
    // second user preference; it protects against a sort-menu change while
    // an older manual transfer is concurrently publishing image steps.
    private GallerySortOptions _publishedGallerySort = GallerySortOptions.Default;

    private GallerySortOptions CurrentGallerySort
    {
        get
        {
            var sortField = Enum.TryParse<GallerySortField>(_appearance.GallerySortBy,
                ignoreCase: true, out var parsedSortField) &&
                Enum.IsDefined(parsedSortField)
                ? parsedSortField : GallerySortField.Name;
            return new GallerySortOptions(sortField, _appearance.GallerySortDescending);
        }
    }

    private void SyncGallerySortMenu()
    {
        var option = CurrentGallerySort;
        GallerySortNameMenu.IsChecked = option.Field == GallerySortField.Name;
        GallerySortCapturedMenu.IsChecked = option.Field == GallerySortField.Captured;
        GallerySortCreatedMenu.IsChecked = option.Field == GallerySortField.Created;
        GallerySortModifiedMenu.IsChecked = option.Field == GallerySortField.Modified;
        GallerySortSizeMenu.IsChecked = option.Field == GallerySortField.Size;
        GallerySortDimensionsMenu.IsChecked = option.Field == GallerySortField.Dimensions;
        // The three horizontal bars indicate the selected SORT CRITERION.
        // Sort DIRECTION is owned exclusively by the independent toggle.
        GallerySortDirectionToggleIcon.Data = Geometry.Parse(option.Descending
            ? "M 12,20 L 12,2 M 6,8 L 12,2 L 18,8"
            : "M 12,2 L 12,20 M 6,14 L 12,20 L 18,14");
        GallerySortDirectionButton.ToolTip = UiLanguage.T(option.Descending
            ? "Absteigend" : "Aufsteigend");
        // Sort field names are runtime values, not fixed XAML strings.
        // Use the ONE translation service for the selected label and tooltip.
        GallerySortSelectedFieldLabel.Text = UiLanguage.T(option.Field switch
        {
            GallerySortField.Captured => "Aufnahmedatum",
            GallerySortField.Created => "Erstellungsdatum",
            GallerySortField.Modified => "Änderungsdatum",
            GallerySortField.Size => "Größe",
            GallerySortField.Dimensions => "Dimension",
            _ => "Name"
        });
        GallerySortSelectorButton.ToolTip = UiLanguage.Format(
            option.Descending
                ? "Sortierung: {0}, absteigend"
                : "Sortierung: {0}, aufsteigend",
            GallerySortSelectedFieldLabel.Text);
    }

    private void GallerySortSelector_Click(object sender, RoutedEventArgs e)
    {
        if (GallerySortSelectorButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = GallerySortSelectorButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void GallerySort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string key }) return;
        var current = CurrentGallerySort;
        var next = Enum.TryParse<GallerySortField>(key, out var field) &&
                   Enum.IsDefined(field)
            ? current with { Field = field } : current;
        await SetGallerySortAsync(next);
    }

    private async void GallerySortDirection_Click(object sender, RoutedEventArgs e)
    {
        var current = CurrentGallerySort;
        await SetGallerySortAsync(current with { Descending = !current.Descending });
    }

    private async Task SetGallerySortAsync(GallerySortOptions next)
    {
        var current = CurrentGallerySort;
        _appearance.GallerySortBy = next.Field.ToString();
        _appearance.GallerySortDescending = next.Descending;
        SyncGallerySortMenu();
        SaveAppearance();
        if (next == current || !_browseInitialized || _browseIndex.Count < 2)
            return;

        await ApplyGallerySortAsync(next);
    }

    private async Task ApplyGallerySortAsync(GallerySortOptions requested)
    {
        var generation = ++_gallerySortRequestVersion;
        // The index is a single immutable catalog snapshot. All comparison
        // inputs were materialized by the existing SQLite index read; a
        // potentially huge sort must not block WPF or touch the NAS.
        var original = _browseIndex;
        var navigationVersion=_explicitGalleryNavigationVersion;
        var selectedNavigationImage=SelectedGalleryNavigationImage();
        var positions = CaptureGalleryFolderOrder();
        IReadOnlyList<BrowseThumbnailIndexEntry> reordered;
        try
        {
            reordered = await _galleryCatalogReader.ReadAsync(
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    return GalleryFolderOrdering.Order(original, positions, requested);
                }, () => generation == _gallerySortRequestVersion);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.Sort", ex);
            StatusText.Text = UiLanguage.T("Sortierung fehlgeschlagen");
            return;
        }
        if (generation != _gallerySortRequestVersion ||
            !ReferenceEquals(original, _browseIndex) ||
            requested != CurrentGallerySort ||
            Dispatcher.HasShutdownStarted)
            return; // A later request or incremental transfer owns the view.

        _browseRefreshRequests.Invalidate();
        QueueGalleryAnchorRestore();
        _browseIndex = reordered;
        _publishedGallerySort = requested;
        try
        {
            // Search, inversion, selection, anchors and the page-cache must
            // all observe the ONE established projection path.
            if(await ApplyTagFilterAsync()&&generation==_gallerySortRequestVersion)
                RestoreSelectedGalleryNavigationImage(selectedNavigationImage,navigationVersion);
            BrowseScrollViewer.UpdateLayout();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.SortProjection", ex);
        }
        finally
        {
            if(navigationVersion==_explicitGalleryNavigationVersion)
                RestorePendingGalleryAnchor();
        }
    }
}
