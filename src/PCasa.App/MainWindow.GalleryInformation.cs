using System.Windows;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryInformationCancellation;
    private long _galleryInformationRevision;

    // Same immutable index and actual renderer mask as the gallery. No
    // SQL, filesystem reads, or thumbnail decoding to count visible images.
    private async void UpdateGalleryInformation()
    {
        if (SelectionText is null || BrowseSurface is null || Dispatcher.HasShutdownStarted) return;
        var revision = ++_galleryInformationRevision;
        _galleryInformationCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _galleryInformationCancellation = cancellation;
        var token = cancellation.Token;
        var index = _displayedBrowseIndex;
        var hidden = BrowseSurface.HiddenFolderIds;
        var selected = _selectedImageIds.ToHashSet();
        try
        {
            var result = await Task.Run(() =>
            {
                int visible = 0, chosen = 0;
                long total = 0, chosenBytes = 0;
                foreach (var entry in index)
                {
                    token.ThrowIfCancellationRequested();
                    if (hidden.Contains(entry.PhotoFolderId)) continue;
                    visible++;
                    total += Math.Max(0L, entry.FileSize);
                    if (selected.Contains(entry.ImageId))
                    {
                        chosen++;
                        chosenBytes += Math.Max(0L, entry.FileSize);
                    }
                }
                return (visible, chosen, bytes: chosen > 0 ? chosenBytes : total);
            }, token);
            if (revision != _galleryInformationRevision || Dispatcher.HasShutdownStarted) return;
            SelectionText.Text = UiLanguage.Format("{0:N0} Bilder | {1:N0} ausgewählt | {2}",
                result.visible, result.chosen, GalleryInformationSize(result.bytes));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Gallery.Information", ex); }
        finally
        {
            if (ReferenceEquals(_galleryInformationCancellation, cancellation))
                _galleryInformationCancellation = null;
            cancellation.Dispose();
        }
    }

    private static string GalleryInformationSize(long bytes)
    {
        double value = bytes;
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "N0" : "N1", System.Globalization.CultureInfo.CurrentCulture)
            + " " + units[unit];
    }
}
