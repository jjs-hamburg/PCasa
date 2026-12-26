using System.IO;
using System.Security.Cryptography;
using System.Text;
using NetVips;

namespace PCasa.App.Services;

public class VipsThumbnailCache : IFaceImportMedia
{
    private readonly Func<string, (int Width, int Height)> _psdDimensions;
    private readonly Action<string, byte[], int, CancellationToken> _writePlaceholder;

    private const int ThumbnailSize = 512;
    private readonly string _cacheRoot;

    public VipsThumbnailCache(string? cacheRoot = null)
        : this(PsdCompositeDecoder.GetDimensions, WritePortablePlaceholder, cacheRoot) { }

    public VipsThumbnailCache(Func<string, (int Width, int Height)> psdDimensions,
        Action<string, byte[], int, CancellationToken> writePlaceholder,
        string? cacheRoot = null)
    {
        _psdDimensions = psdDimensions;
        _writePlaceholder = writePlaceholder;
        _cacheRoot = cacheRoot ?? Path.Combine(PcasaDataPaths.SharedDataRoot, "thumbnails");

        Directory.CreateDirectory(_cacheRoot);
    }

    public ThumbnailResult CreateOrUpdate(
        string sourcePath,
        string canonicalPath,
        long fileSize,
        long modifiedUtcTicks,
        string? originalSourcePath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();
        originalSourcePath ??= sourcePath;
        var rawSource = VipsImageSource.IsRawPath(originalSourcePath);
        var psdSource = VipsImageSource.IsPsdPath(originalSourcePath);
        var pngSource=Path.GetExtension(originalSourcePath).Equals(".png",StringComparison.OrdinalIgnoreCase);
        var cachePath = GetCachePath(canonicalPath, fileSize, modifiedUtcTicks,
            rawSource, psdSource,pngSource);
        if (File.Exists(cachePath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = VipsImageSource.ReadDimensions(sourcePath);
            cancellationToken.ThrowIfCancellationRequested();
            var rotated = rawSource && VipsImageSource.GetRawOrientation(originalSourcePath)
                is 5 or 6 or 7 or 8;
            if (psdSource)
            {
                var (sourceWidth, sourceHeight) =
                    _psdDimensions(originalSourcePath);
                return new ThumbnailResult(cachePath, sourceWidth, sourceHeight);
            }
            return new ThumbnailResult(cachePath,
                rotated ? header.Height : header.Width,
                rotated ? header.Width : header.Height);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var temporaryPath = cachePath + (pngSource?".tmp.png":".tmp.jpg");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = VipsImageSource.ReadDimensions(sourcePath);
            cancellationToken.ThrowIfCancellationRequested();
            var rotated = rawSource && VipsImageSource.GetRawOrientation(originalSourcePath)
                is 5 or 6 or 7 or 8;
            var width = rotated ? header.Height : header.Width;
            var height = rotated ? header.Width : header.Height;
            if (psdSource)
                (width, height) = _psdDimensions(originalSourcePath);

            using var thumbnail = VipsImageSource.LoadDisplayThumbnail(
                sourcePath, originalSourcePath, ThumbnailSize, ThumbnailSize,
                cancellationToken);
            // Scheduler cancellation reaches the native libvips evaluation,
            // not merely the boundary between two images.
            thumbnail.SetProgress(new Progress<int>(_ => { }), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if(pngSource)
                thumbnail.Pngsave(temporaryPath,keep:Enums.ForeignKeep.None);
            else if (thumbnail.HasAlpha())
            {
                using var flattened = thumbnail.Flatten(background: new[] { 255.0, 255.0, 255.0 });
                flattened.SetProgress(new Progress<int>(_ => { }), cancellationToken);
                flattened.Jpegsave(
                    temporaryPath,
                    q: 82,
                    optimizeCoding: true,
                    keep: Enums.ForeignKeep.None);
            }
            else
            {
                thumbnail.Jpegsave(
                    temporaryPath,
                    q: 82,
                    optimizeCoding: true,
                    keep: Enums.ForeignKeep.None);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, cachePath, overwrite: true);
            return new ThumbnailResult(cachePath, width, height);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public byte[] ReadFacePixelFingerprint(string renderedPath,string originalPath,CancellationToken token)
    {
        using var pixels=VipsFacePixels.Load(renderedPath,originalPath,token);
        return IntelFacePipeline.PixelFingerprint(pixels.WriteToMemory<byte>(),pixels.Width,pixels.Height);
    }

    // Explicit opt-in path for new JPEG/PNG imports. One bounded, resident
    // upright decode feeds the analysis and the ordinary 512px thumbnail.
    // The scanner's existing NAS snapshot is used unchanged.
    public ThumbnailResult CreateOrUpdateWithFacePixels(string sourcePath,string canonicalPath,
        long fileSize,long modifiedUtcTicks,string originalSourcePath,
        Action<byte[],int,int> consume,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();
        var header=VipsImageSource.ReadDimensions(sourcePath);
        var width=header.Width;
        var height=header.Height;
        using var resident=VipsFacePixels.Load(sourcePath,originalSourcePath,token);
        consume(resident.WriteToMemory<byte>(),resident.Width,resident.Height);
        token.ThrowIfCancellationRequested();
        var cachePath=GetCachePath(canonicalPath,fileSize,modifiedUtcTicks,false,false);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var temp=cachePath+"."+Guid.NewGuid().ToString("N")+".tmp.jpg";
        try
        {
            double scale=Math.Min(1.0,ThumbnailSize/(double)Math.Max(resident.Width,resident.Height));
            using var thumbnail=scale<1 ? resident.Resize(scale) : resident.Copy();
            thumbnail.SetProgress(new Progress<int>(_=>{}),token);
            thumbnail.Jpegsave(temp,q:82,optimizeCoding:true,keep:Enums.ForeignKeep.None);
            token.ThrowIfCancellationRequested();
            File.Move(temp,cachePath,overwrite:true);
            return new ThumbnailResult(cachePath,width,height);
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    // A per-file local thumbnail, deliberately distinct from any successful
    // decode cache identity. A high-contrast cross is visible without color.
    public ThumbnailResult CreateImportErrorPlaceholder(string canonicalPath,
        long fileSize, long modifiedUtcTicks, CancellationToken token)
    {
        const int size = 256;
        var path = GetCachePath(canonicalPath + "\nimport-error-v1",
            fileSize, modifiedUtcTicks, false, false);
        if (File.Exists(path)) return new ThumbnailResult(path, size, size);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".jpg";
        try
        {
            // Pixel layout and cache identity are independent of the host encoder.
            var pixels = new byte[size * size * 3];
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var offset = (y * size + x) * 3;
                var cross = x > 48 && x < 208 && y > 48 && y < 208 &&
                    (Math.Abs(x - y) < 12 || Math.Abs(x + y - size) < 12);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] =
                    cross ? (byte)240 : (byte)45;
            }
            _writePlaceholder(temporary, pixels, size, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            return new ThumbnailResult(path, size, size);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void WritePortablePlaceholder(string temporary, byte[] pixels,
        int size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();
        using var image = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        using var srgb = image.Copy(interpretation: Enums.Interpretation.Srgb);
        srgb.SetProgress(new Progress<int>(_ => { }), token);
        srgb.Jpegsave(temporary, q: 85, keep: Enums.ForeignKeep.None);
    }

    // Read-only compatibility with catalogs restored by the historical
    // path-flattening bug. No SQLite mutation and no original-file access.
    // The existing thumbnail writer already uses the first two SHA-256
    // characters as a bucket; recover that same location from its basename.
    public static string? ResolveExistingLocalPath(
        string? recordedPath, string? cacheRoot = null)
    {
        if (string.IsNullOrWhiteSpace(recordedPath)) return null;
        if (File.Exists(recordedPath)) return recordedPath;

        var filename = Path.GetFileName(recordedPath);
        if (!filename.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return null;
        var stem = Path.GetFileNameWithoutExtension(filename);
        if (stem.StartsWith("raw2-", StringComparison.OrdinalIgnoreCase))
            stem = stem[5..];
        if (stem.Length != 64 || !stem.All(char.IsAsciiHexDigit))
            return null;
        cacheRoot ??= Path.Combine(PcasaDataPaths.SharedDataRoot, "thumbnails");
        var candidate = Path.Combine(cacheRoot, stem[..2].ToLowerInvariant(), filename);
        return File.Exists(candidate) ? candidate : null;
    }

    private string GetCachePath(string canonicalPath, long fileSize,
        long modifiedUtcTicks, bool raw, bool psd,bool png=false)
    {
        var identity = $"{canonicalPath}\n{fileSize}\n{modifiedUtcTicks}" +
            (raw ? "\nraw-orientation-v2" :
             psd ? "\npsd-merged-composite-v1" : png?"\npng-alpha-v1":"");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var shard = hash[..2];
        return Path.Combine(_cacheRoot, shard,
            (raw ? "raw2-" : "") + hash + (png?".png":".jpg"));
    }
}
