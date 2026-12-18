using PCasa.App.Data;
using System.IO;
using System.Windows.Media.Imaging;
using PCasa.App.Models;

namespace PCasa.App.Services;

public sealed class PackedThumbnailReader : IDisposable
{
    private readonly PackedThumbnailBytes _packed = new();
    private bool _disposed;
    private readonly BrowseCacheRepository? _locations;

    public PackedThumbnailReader(BrowseCacheRepository? locations = null)
        => _locations = locations;

    public BitmapSource? Load(
        BrowseThumbnailIndexEntry entry,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.DeferredLocationSnapshot != 0)
        {
            if (_locations is null)
                throw new InvalidOperationException("Deferred preview has no location repository.");
            if (!_locations.ResolveThumbnailLocations(new[] { entry }, cancellationToken)
                    .TryGetValue(entry.ImageId, out var resolved)) return null;
            entry = resolved;
        }

        // Fast path: exactly one active packed size. A missing active row
        // can still have a local legacy JPEG or a retained older packed row.
        // These are fallback previews, never new tier generation.
        try
        {
            if (entry.ByteLength > 0 && !string.IsNullOrWhiteSpace(entry.PackFile))
            {
                if (LoadPacked(entry, cancellationToken) is { } bitmap) return bitmap;
            }
            else if (!string.IsNullOrWhiteSpace(entry.LegacyThumbnailPath) &&
                File.Exists(entry.LegacyThumbnailPath))
            {
                using var fallback = new FileStream(entry.LegacyThumbnailPath,
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                cancellationToken.ThrowIfCancellationRequested();
                var legacy = new BitmapImage();
                legacy.BeginInit();
                legacy.CacheOption = BitmapCacheOption.OnLoad;
                legacy.DecodePixelWidth = Math.Max(48, entry.Tier);
                legacy.StreamSource = fallback;
                legacy.EndInit();
                legacy.Freeze();
                return legacy;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (_locations is not null &&
            ex is (IOException or NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException))
        { PCasaDiagnostics.Write("Gallery.ActivePreview", ex); }

        if (_locations is null) return null;
        foreach (var fallback in _locations.GetInactiveFallbacks(entry, cancellationToken))
        {
            try
            {
                if (LoadPacked(fallback, cancellationToken) is { } bitmap) return bitmap;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException)
            { PCasaDiagnostics.Write("Gallery.InactivePreview", ex); }
        }
        return null;
    }

    private BitmapSource? LoadPacked(BrowseThumbnailIndexEntry entry, CancellationToken token)
    {
        var bytes = _packed.Load(entry, token);
        if (bytes is null) return null;
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _packed.Dispose();
    }
}
