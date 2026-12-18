using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NetVips;

namespace PCasa.App.Services;

/// <summary>
/// Configure native file-handle caching at the first REAL libvips image
/// operation, not at application/window construction. Headless maintenance,
/// installer/license probes and Chromium credit extraction must not require
/// libvips-42.dll until they actually decode an image.
/// </summary>
public static class NativeImageCachePolicy
{
    private static readonly object Gate = new();
    private static int _configured;

    public static void EnsureConfigured()
    {
        if (Volatile.Read(ref _configured) != 0) return;
        lock (Gate)
        {
            if (_configured != 0) return;
            // libvips must not retain an original's file handle in its
            // operation cache after a thumbnail load. WPF/SQLite bitmap
            // caches remain independent and unchanged.
            NetVips.Cache.MaxFiles = 0;
            Volatile.Write(ref _configured, 1);
        }
    }
}

/// <summary>
/// One source resolver for RAW images used by the existing scan, browse-cache
/// and viewer pipelines. Prefer native libvips/LibRaw demosaicing; if the
/// packaged native build has no RAW decoder, extract an embedded JPEG preview
/// with the already bundled ExifTool into PCasa's LOCAL cache. Neither path
/// changes the original RAW, writes beside it, or creates a second scanner.
/// </summary>
public static class VipsImageSource
{
    public static bool IsRawPath(string path) => CatalogMediaFormats.IsRawPath(path);

    // Optional host decoder, injected by Windows composition. The portable
    // imaging assembly remains free of WPF and new native dependencies.
    public static Func<string,(int Width,int Height)>? HostDimensions { private get; set; }
    public static Func<string,int,int,CancellationToken,Image>? HostThumbnail { private get; set; }
    private static bool CanUseHost(string path)=>Path.GetExtension(path).ToLowerInvariant()
        is ".bmp" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".tif" or ".tiff";

    public static (int Width,int Height) ReadDimensions(string path)
    {
        NativeImageCachePolicy.EnsureConfigured();
        if(HostDimensions is { } bmp&&Path.GetExtension(path).Equals(".bmp",StringComparison.OrdinalIgnoreCase))
            return bmp(path);
        try
        {
            using var header=Image.NewFromFile(path,access:Enums.Access.Sequential);
            return (header.Width,header.Height);
        }
        catch(VipsException) when(HostDimensions is not null&&CanUseHost(path))
        {return HostDimensions!(path);}
    }

    public static bool IsPsdPath(string path) =>
        Path.GetExtension(path).Equals(".psd", StringComparison.OrdinalIgnoreCase);

    public static string Resolve(string path, CancellationToken cancellationToken = default)
    {
        if (IsPsdPath(path)) return PsdCompositeCache.Resolve(path, cancellationToken);
        if (!IsRawPath(path)) return path;
        cancellationToken.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();

        // Canon CR2 is a TIFF-derived container. A successful TIFF header
        // probe does not establish that the lossless RAW pixels can decode.
        // Prefer the embedded camera JPEG for browsing; RAW development stays
        // independent and the original is never modified.
        if(Path.GetExtension(path).Equals(".cr2",StringComparison.OrdinalIgnoreCase))
        {
            try{return ExtractEmbeddedPreview(path,cancellationToken);}
            catch(IOException){cancellationToken.ThrowIfCancellationRequested();}
        }

        // Native libvips 8.18+ has a libraw loader when the native build
        // includes libraw. Probe the file once; this does not decode or alter
        // the complete sensor image. In that case the existing thumbnail and
        // viewer paths can render the original RAW directly.
        try
        {
            using var header = Image.NewFromFile(path, access: Enums.Access.Sequential);
            if (header.Width > 0 && header.Height > 0)
                return path;
        }
        catch (VipsException)
        {
            // A camera RAW may not be supported by this native build.
            // The contained JPEG preview is still useful for photo browsing.
        }

        return ExtractEmbeddedPreview(path, cancellationToken);
    }

    private static readonly ConcurrentDictionary<string,
        (long Length, long Ticks, int Orientation)> OrientationCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// RAW previews sometimes carry no EXIF orientation of their own. Read the
    /// orientation from the RAW container, disable automatic libvips rotation
    /// and apply it exactly once to both gallery and viewer. Normal JPEG/PNG
    /// paths keep the stable built-in libvips rotation.
    /// </summary>
    public static Image LoadDisplayThumbnail(string renderedPath, string originalPath,
        int width, int height, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();
        if(!IsRawPath(originalPath))
        {
            var host=HostThumbnail;
            if(host is not null&&Path.GetExtension(renderedPath).Equals(".bmp",StringComparison.OrdinalIgnoreCase))
                return host(renderedPath,width,height,token);
            if(host is null||!CanUseHost(renderedPath))
                return Image.Thumbnail(renderedPath,width,height:height,size:Enums.Size.Down);
            try
            {
                // A header or lazy pipeline alone is not proof of decoding.
                // Evaluate the bounded thumbnail inside the fallback boundary.
                using var native=Image.Thumbnail(renderedPath,width,height:height,size:Enums.Size.Down);
                native.SetProgress(new Progress<int>(_=>{}),token);
                return native.CopyMemory();
            }
            catch(VipsException)
            {
                token.ThrowIfCancellationRequested();
                return host(renderedPath,width,height,token);
            }
        }

        Image DecodeRaw(string path)
        {
            var orientation=GetRawOrientation(originalPath,token);
            using var pixels=Image.Thumbnail(path,width,height:height,size:Enums.Size.Down,noRotate:true);
            return FinishRawDisplayPixels(pixels, orientation, token);
        }
        try{return DecodeRaw(renderedPath);}
        catch(VipsException) when(string.Equals(renderedPath,originalPath,StringComparison.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            return DecodeRaw(ExtractEmbeddedPreview(originalPath,token));
        }
    }

    private static Image FinishRawDisplayPixels(Image pixels, int orientation, CancellationToken token)
    {
        pixels.SetProgress(new Progress<int>(_ => { }), token);
        using var oriented = ApplyOrientation(pixels, orientation);
        oriented.SetProgress(new Progress<int>(_ => { }), token);
        var resident = oriented.CopyMemory();
        if (token.IsCancellationRequested)
        {
            resident.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return resident;
    }

    // The viewer must not promote a TIFF-derived container's reduced IFD
    // to "original loaded". Preserve the existing fast gallery pipeline.
    public static Image LoadViewerThumbnail(string originalPath, int width, int height,
        CancellationToken token = default)
    {
        if (!IsRawPath(originalPath))
            return LoadDisplayThumbnail(Resolve(originalPath, token), originalPath, width, height, token);

        bool Enough(Image image) =>
            image.Width >= width - 1 || image.Height >= height - 1;

        try
        {
            using var initial = LoadDisplayThumbnail(Resolve(originalPath, token),
                originalPath, width, height, token);
            if (Enough(initial)) return initial.CopyMemory();
        }
        catch (Exception ex) when (ex is VipsException or IOException or NotSupportedException)
        { token.ThrowIfCancellationRequested(); }

        // A camera's full-size JPEG is sufficient for a screen-sized view.
        // Never mistake its thumbnail for a full-resolution sensor decode.
        try
        {
            using var preview = LoadDisplayThumbnail(ExtractEmbeddedPreview(originalPath, token),
                originalPath, width, height, token);
            if (Enough(preview)) return preview.CopyMemory();
        }
        catch (Exception ex) when (ex is VipsException or IOException or NotSupportedException)
        { token.ThrowIfCancellationRequested(); }

        // LibRaw handles the actual sensor data even for DNG containers with
        // no JPEG preview. Output is temporary, local, and unrotated so the
        // existing RAW orientation contract still applies exactly once.
        return DecodeRawViewer(originalPath, width, height, token);
    }

    private static Image DecodeRawViewer(string path, int width, int height, CancellationToken token)
    {
        var executable = Environment.GetEnvironmentVariable("PCASA_RAW_DECODER_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            executable = Path.Combine(AppContext.BaseDirectory, "raw-decoder", "PCasa.RawDecode.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("RAW decoder is not installed.", executable);

        var temporary = Path.Combine(Path.GetTempPath(), "PCasa-Raw-" +
            Guid.NewGuid().ToString("N") + ".ppm");
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(path);
            start.ArgumentList.Add(temporary);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException("RAW decoder could not start.");
            void Stop()
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            using var cancellation = token.Register(Stop);
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120000))
            {
                Stop();
                process.WaitForExit();
                throw new TimeoutException("RAW decoding timed out.");
            }
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(temporary))
                throw new IOException("RAW decode failed: " + errors.GetAwaiter().GetResult().Trim());
            return LoadDecodedRawPixels(temporary, path, width, height, token);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    // The bridge writes a fixed P6 header and packed 8-bit RGB pixels.
    // The shipped libvips web build has no PPM loader; create an image
    // directly from the validated pixel buffer instead of codec discovery.
    private static Image LoadDecodedRawPixels(string temporary, string originalPath,
        int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NativeImageCachePolicy.EnsureConfigured();
        using var input = File.OpenRead(temporary);
        string ReadHeaderLine()
        {
            var line = new StringBuilder();
            while (line.Length < 64)
            {
                int value = input.ReadByte();
                if (value == '\n') return line.ToString();
                if (value < 32 || value > 126) break;
                line.Append((char)value);
            }
            throw new InvalidDataException("Invalid RAW decoder header.");
        }

        if (ReadHeaderLine() != "P6")
            throw new InvalidDataException("Invalid RAW decoder pixel format.");
        var dimensions = ReadHeaderLine().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (dimensions.Length != 2 ||
            !ushort.TryParse(dimensions[0], out ushort sourceWidth) ||
            !ushort.TryParse(dimensions[1], out ushort sourceHeight) ||
            sourceWidth == 0 || sourceHeight == 0 || ReadHeaderLine() != "255")
            throw new InvalidDataException("Invalid RAW decoder dimensions.");
        long length = (long)sourceWidth * sourceHeight * 3;
        if (length > Array.MaxLength || input.Length - input.Position != length)
            throw new InvalidDataException("Invalid RAW decoder pixel length.");

        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        using var pixels = Image.NewFromMemory(bytes, sourceWidth, sourceHeight, 3,
            Enums.BandFormat.Uchar);
        using var rgb = pixels.Copy(interpretation: Enums.Interpretation.Srgb);
        double scale = Math.Min(1.0, Math.Min(width / (double)sourceWidth,
            height / (double)sourceHeight));
        using var scaled = scale < 1.0 ? rgb.Resize(scale) : rgb.Copy();
        return FinishRawDisplayPixels(scaled, GetRawOrientation(originalPath, token), token);
    }

    public static int GetRawOrientation(string path,
        CancellationToken token = default)
    {
        if (!IsRawPath(path)) return 1;
        var info = new FileInfo(path);
        if (OrientationCache.TryGetValue(path, out var cached) &&
            cached.Length == info.Length && cached.Ticks == info.LastWriteTimeUtc.Ticks)
            return cached.Orientation;

        var executable = Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            executable = OperatingSystem.IsWindows()
                ? Path.Combine(AppContext.BaseDirectory, "exiftool", "exiftool.exe")
                : "exiftool";
        if ((OperatingSystem.IsWindows() || Path.IsPathFullyQualified(executable)) && !File.Exists(executable))
            throw new FileNotFoundException("ExifTool für RAW-Orientierung fehlt.", executable);

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-charset");
        start.ArgumentList.Add("filename=UTF8");
        start.ArgumentList.Add("-@");
        start.ArgumentList.Add("-");
        using var process = Process.Start(start)
            ?? throw new IOException("ExifTool für RAW-Orientierung konnte nicht starten.");
        using var stop = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var errors = process.StandardError.ReadToEndAsync();
        var result = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.WriteLine("-s3");
        process.StandardInput.WriteLine("-n");
        process.StandardInput.WriteLine("-Orientation");
        process.StandardInput.WriteLine("--");
        process.StandardInput.WriteLine(path);
        process.StandardInput.Close();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ExifTool konnte RAW-Orientierung nicht lesen.");
        }
        token.ThrowIfCancellationRequested();
        var stderr = errors.GetAwaiter().GetResult();
        var value = result.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new IOException("RAW-Orientierung nicht lesbar: " + stderr.Trim());
        var orientation = int.TryParse(value, out var parsed) && parsed is >= 1 and <= 8
            ? parsed : 1;
        if (OrientationCache.Count >= 1024) OrientationCache.Clear();
        OrientationCache[path] = (info.Length, info.LastWriteTimeUtc.Ticks, orientation);
        return orientation;
    }

    public static Image ApplyOrientation(Image pixels, int orientation)
    {
        // Thumbnail(noRotate: true) can carry a sequential JPEG decoder.
        // EXIF 3-8 need reverse/column-wise reads. A lazy Rot/Flip seems
        // successful until PngsaveBuffer/JpegsaveBuffer evaluates pixels,
        // where libvips otherwise fails with "VipsJpeg: out of order read".
        //
        // Materialize ONLY the already downsized thumbnail, before changing
        // its access direction. This avoids decoding a full sensor RAW into
        // memory, and it keeps ordinary/orientation-1 images on the fast path.
        if (orientation is < 3 or > 8)
            return orientation == 2
                ? pixels.Flip(Enums.Direction.Horizontal)
                : pixels.Copy();

        using var resident = pixels.CopyMemory();
        return orientation switch
        {
            3 => resident.Rot(Enums.Angle.D180),
            4 => resident.Flip(Enums.Direction.Vertical),
            5 => RotateAndFlip(resident, Enums.Angle.D90, Enums.Direction.Horizontal),
            6 => resident.Rot(Enums.Angle.D90),
            7 => RotateAndFlip(resident, Enums.Angle.D90, Enums.Direction.Vertical),
            8 => resident.Rot(Enums.Angle.D270),
            _ => resident.Copy()
        };
    }

    private static Image RotateAndFlip(Image pixels, Enums.Angle angle,
        Enums.Direction direction)
    {
        using var rotated = pixels.Rot(angle);
        return rotated.Flip(direction);
    }

    private static string ExtractEmbeddedPreview(string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        var identity = $"{Path.GetFullPath(path)}\n{file.Length}\n{file.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
        var destination = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCasa", "raw-previews", hash[..2], hash + ".jpg");
        lock (SourceFileLocks.ForPath(path))
        {
            bool ValidPreview(string candidate)
            {
                try
                {
                    using var preview=Image.Thumbnail(candidate,64,height:64,size:Enums.Size.Down);
                    preview.SetProgress(new Progress<int>(_=>{}),token);
                    using var decoded=preview.CopyMemory();
                    return decoded.Width>0&&decoded.Height>0;
                }
                catch(VipsException){token.ThrowIfCancellationRequested();return false;}
            }
            if(File.Exists(destination))
            {
                if(ValidPreview(destination))return destination;
                File.Delete(destination);
            }

            var executable = Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
            if (string.IsNullOrWhiteSpace(executable))
                executable = OperatingSystem.IsWindows()
                ? Path.Combine(AppContext.BaseDirectory, "exiftool", "exiftool.exe")
                : "exiftool";
            if ((OperatingSystem.IsWindows() || Path.IsPathFullyQualified(executable)) && !File.Exists(executable))
                throw new FileNotFoundException(
                    "ExifTool für die eingebettete RAW-Vorschau fehlt.", executable);

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var previewTags = IsPsdPath(path)
                ? new[] { "PreviewImage", "ThumbnailImage", "PhotoshopThumbnail", "JpgFromRaw" }
                : new[] { "JpgFromRaw", "PreviewImage", "OtherImage", "ThumbnailImage" };
            foreach (var tag in previewTags)
            {
                token.ThrowIfCancellationRequested();
                var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Extract(executable, path, tag, temporary, token);
                    using (var input = File.OpenRead(temporary))
                    {
                        if (input.Length < 1024 || input.ReadByte() != 0xFF ||
                            input.ReadByte() != 0xD8)
                            continue;
                    }
                    if(!ValidPreview(temporary))continue;
                    File.Move(temporary, destination, overwrite: true);
                    return destination;
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        throw new NotSupportedException(
            (IsPsdPath(path) ? "PSD" : "RAW") +
            " lässt sich nicht decodieren und enthält keine JPEG-Vorschau: " + path);
    }

    private static void Extract(string executable, string original, string tag,
        string destination, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // UTF-8 argument file is necessary for non-ASCII network paths.
        start.ArgumentList.Add("-charset");
        start.ArgumentList.Add("filename=UTF8");
        start.ArgumentList.Add("-@");
        start.ArgumentList.Add("-");
        using var process = Process.Start(start)
            ?? throw new IOException("ExifTool konnte die RAW-Datei nicht lesen.");
        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.WriteLine("-b");
        process.StandardInput.WriteLine("-" + tag);
        process.StandardInput.WriteLine("--");
        process.StandardInput.WriteLine(original);
        process.StandardInput.Close();

        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write))
            process.StandardOutput.BaseStream.CopyTo(output);

        if (!process.WaitForExit(60000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ExifTool RAW-Vorschau-Extraktion dauerte zu lange.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var errors = stderr.GetAwaiter().GetResult();
        // A missing optional preview tag is expected on many camera models.
        // Try the next tag instead of failing the entire import immediately.
        if (process.ExitCode != 0 && new FileInfo(destination).Length == 0)
            return;
    }
}
