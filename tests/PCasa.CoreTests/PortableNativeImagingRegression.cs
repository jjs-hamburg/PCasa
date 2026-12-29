using NetVips;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class PortableNativeImagingRegression
{
    public static void Run(string directory)
    {
        var sandbox = Path.Combine(directory, "native-imaging");
        var originals = Path.Combine(sandbox, "originals");
        var thumbs = Path.Combine(sandbox, "thumbs");
        var packs = Path.Combine(sandbox, "packs");
        Directory.CreateDirectory(originals);
        NativeImageCachePolicy.EnsureConfigured();

        // Real portrait source large enough to exercise every size tier.
        var jpeg = Path.Combine(originals, "portrait.jpg");
        var png = Path.Combine(originals, "transparent.png");
        var psd = Path.Combine(originals, "composite.psd");
        const int width = 200, height = 400;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            pixels[i] = 180;
            pixels[i + 1] = (byte)(x % 255);
            pixels[i + 2] = 30;
            pixels[i + 3] = 192;
        }
        using (var memory = Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar))
        using (var color = memory.Copy(interpretation: Enums.Interpretation.Srgb))
        {
            color.Pngsave(png);
            using var flat = color.Flatten(background: new[] { 255.0, 255.0, 255.0 });
            flat.Jpegsave(jpeg, q: 90);
        }
        // AI uploads must preserve PNG even without transparency; JPEG stays
        // JPEG. Decode the actual payload to verify dimensions and alpha.
        var opaquePng=Path.Combine(sandbox,"opaque.png");
        using(var opaque=Image.NewFromFile(jpeg))opaque.Pngsave(opaquePng);
        foreach(var (file,mime,alpha) in new[]{(png,"image/png",true),(opaquePng,"image/png",false),(jpeg,"image/jpeg",false)})
        {
            var sourceBytes=File.ReadAllBytes(file);
            var input=PhotoExport.ReadAiInput(file);
            using var decoded=Image.NewFromBuffer(input.Bytes);
            if(input.MimeType!=mime||decoded.Width!=width||decoded.Height!=height||decoded.HasAlpha()!=alpha||
                mime=="image/png"&&!input.Bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})||
                mime=="image/jpeg"&&(input.Bytes[0]!=255||input.Bytes[1]!=216))
                throw new Exception("AI upload format, dimensions or alpha changed: "+file);
            if(alpha&&decoded.Getpoint(width/2,height/2)[3]!=192)
                throw new Exception("AI upload changed the PNG alpha value.");
            if(!sourceBytes.SequenceEqual(File.ReadAllBytes(file)))
                throw new Exception("AI upload changed the original file.");
        }
        File.Copy(Path.Combine(directory, "fixture-0.psd"), psd);

        // Native ExifTool write/read, followed by the real portable scanner.
        using (var session = new ExifToolKeywordWriter.Session())
        {
            session.Write(jpeg, new[] { "portable native test" });
            if (!session.Read(jpeg).Contains("portable native test"))
                throw new Exception("Native keyword round-trip failed.");
        }
        // A two-frame animated GIF (including loop count and frame delays)
        // and a transparent PNG must round-trip XMP without an IPTC block.
        var metadataFixtures=Path.Combine(sandbox,"metadata");
        Directory.CreateDirectory(metadataFixtures);
        var gif=Path.Combine(metadataFixtures,"animated.gif");
        File.WriteAllBytes(gif,Convert.FromBase64String("R0lGODlhAwADAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwECAAAh+QQACQAAACwAAAAAAwADAAAIBwABCBw4MCAAIfkEAQ8AAQAsAAAAAAMAAwCBAAD/AAAAAAAAAAAACAcAAQgcODAgADs="));
        var pngMetadata=Path.Combine(metadataFixtures,"transparent.png");
        File.Copy(png,pngMetadata);
        using(var session=new ExifToolKeywordWriter.Session())
        foreach(var file in new[]{gif,pngMetadata})
        {
            var stamp=File.GetLastWriteTimeUtc(file);
            session.Write(file,new[]{"Person","portable XMP"});
            var snapshot=session.ReadSnapshot(file);
            if(!snapshot.Xmp.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]{"Person","portable XMP"})||snapshot.Iptc.Count!=0)
                throw new Exception("GIF/PNG XMP keyword write failed: "+file);
            session.Write(file,Array.Empty<string>());
            if(session.ReadSnapshot(file).Combined.Count!=0||File.GetLastWriteTimeUtc(file)!=stamp)
                throw new Exception("GIF/PNG keyword removal or timestamp preservation failed: "+file);
        }
        if(Directory.GetFiles(metadataFixtures).Length!=2)
            throw new Exception("GIF/PNG metadata write left a sidecar or temporary file.");
        // Actual native MWG structured read/write on every protected
        // container, including an escaped name and an already-existing tag.
        var regionJpeg=Path.Combine(metadataFixtures,"regions.jpg");File.Copy(jpeg,regionJpeg);
        foreach(var file in new[]{regionJpeg,pngMetadata,gif})
        {
            var face=new XmpFaceRegions.Region("0012, Müller | [Jr.]",.12,.21,.23,.31);
            using var session=new ExifToolKeywordWriter.Session();
            using var reader=new ImageExifReader();
            session.Write(file,["photograph"]);
            session.WriteFaceRegions(file,[],[face],_=>true);
            var recovered=XmpFaceRegions.Read(reader.Read(file).Json);
            if(recovered.Length!=1||!XmpFaceRegions.Same(face,recovered[0])||
                !session.Read(file).Contains("photograph"))
                throw new Exception("Native MWG face region readback failed: "+file);
            var bytes=File.ReadAllBytes(file);
            session.WriteFaceRegions(file,[],[face],_=>true);
            if(!bytes.SequenceEqual(File.ReadAllBytes(file)))
                throw new Exception("Idempotent face region replay rewrote the original.");
            bool blocked=false;
            try{session.WriteFaceRegions(file,[face],[],_=>false);}
            catch(InvalidDataException){blocked=true;}
            if(!blocked||!bytes.SequenceEqual(File.ReadAllBytes(file)))
                throw new Exception("Unverified pixel identity allowed a face region write.");
            session.Write(file,["photograph","other keyword"]);
            if(!XmpFaceRegions.Same(face,XmpFaceRegions.Read(reader.Read(file).Json).Single()))
                throw new Exception("An ordinary keyword edit lost the face region.");
            session.WriteFaceRegions(file,[face],[],_=>true);
            if(XmpFaceRegions.Read(reader.Read(file).Json).Length!=0)
                throw new Exception("Confirmed face region removal failed: "+file);
        }
        // Real selective sharing uses the same bundled metadata executable.
        // Validate that removing one category preserves the other and
        // does not modify the source bytes.
        var shareSource=Path.Combine(metadataFixtures,"share.jpg");
        File.Copy(jpeg,shareSource);
        using(var session=new ExifToolKeywordWriter.Session())
            session.WriteGps(shareSource,12.5,-23.25);
        var shareSourceBytes=File.ReadAllBytes(shareSource);
        foreach(bool removeGps in new[]{true,false})
        {
            var prepared=PhotoSharePreparation.Prepare(new[]{shareSource},
                new PhotoShareOptions(0,false,false){RemoveGps=removeGps,RemoveTags=!removeGps});
            try
            {
                using var reader=new ImageExifReader();
                using var session=new ExifToolKeywordWriter.Session();
                var exif=reader.Read(prepared.Files.Single());
                var keywords=session.Read(prepared.Files.Single());
                if(removeGps&&(exif.GpsLatitude.HasValue||exif.GpsLongitude.HasValue||!keywords.Contains("portable native test"))||
                    !removeGps&&(exif.GpsLatitude is null||Math.Abs(exif.GpsLatitude.Value-12.5)>.00001||keywords.Count!=0))
                    throw new Exception("Selective share metadata removal changed the wrong category.");
                if(!File.ReadAllBytes(shareSource).SequenceEqual(shareSourceBytes))
                    throw new Exception("Sharing changed the source image.");
            }
            finally{Directory.Delete(prepared.Directory,true);}
        }
        var before = Directory.EnumerateFiles(originals)
            .ToDictionary(path => path, File.ReadAllBytes);
        var database = new LocalDatabase(Path.Combine(sandbox, "native.db"));
        database.Initialize();
        var roots = new FolderRepository(database);
        roots.Add(originals);
        var root = roots.GetAll().Single();
        var catalog = new ImageCatalogRepository(database);
        var profiles = new BrowseThumbnailProfileRepository(database);
        var media = new PortableImportMedia(thumbs, packs, Path.Combine(sandbox, "psd"));
        var faceCatalog=new FaceCatalogRepository(database);
        faceCatalog.SetFolderEnabled(root.Id,originals,true);
        var fakeFace=new EmptyDetector();
        var scanner = new FolderScanner(catalog, media, roots, profiles);
        var imported = scanner.Scan(root);
        if (imported.Updated != 3 || imported.Failed != 0)
            throw new Exception($"Native import failed: {imported}");
        var jpegId = catalog.GetImageId(jpeg) ?? throw new Exception("Native JPEG not indexed.");
        var pngId=catalog.GetImageId(png) ?? throw new Exception("PNG not indexed.");
        var psdId=catalog.GetImageId(psd) ?? throw new Exception("PSD not indexed.");
        var selectedIds=new[]{jpegId,pngId,psdId};
        if(fakeFace.Calls!=0 || faceCatalog.HasRecognitionData(selectedIds))
            throw new Exception("Ordinary native import must not analyze faces.");
        var tags = new TagCatalogOperations(database);
        if (tags.GetKeywords(jpegId)?.Contains("portable native test") != true)
            throw new Exception("Native keywords were not imported.");

        var index = new BrowseCacheRepository(database);
        using (var packed = new PackedThumbnailBytes(packs))
        foreach (var tier in profiles.Get().Tiers)
        {
            var entries = index.GetIndex(tier);
            if (entries.Count != 3)
                throw new Exception($"Expected three real thumbnails in tier {tier}.");
            var dialogEntries=index.GetPresentationEntries(tier,new[]{jpegId});
            if(dialogEntries.Count!=1||dialogEntries[0].ImageId!=jpegId||dialogEntries[0].ByteLength<=0||
                dialogEntries[0].PackFile!=entries.Single(entry=>entry.ImageId==jpegId).PackFile)
                throw new Exception("Person dialog must read only the requested existing gallery preview.");
            foreach (var entry in entries)
            {
                var bytes = packed.Load(entry) ?? throw new Exception("Missing packed bytes.");
                using var decoded = Image.NewFromBuffer(bytes);
                // PNG transparency is intentional; JPEG and the flattened PSD
                // previews must remain opaque. Verify both the alpha channel
                // and the actual opacity of the constant-alpha PNG fixture.
                var expectedAlpha=entry.ImageId==pngId;
                if (decoded.Width != entry.PixelWidth || decoded.Height != entry.PixelHeight ||
                    decoded.Width >= decoded.Height || decoded.HasAlpha()!=expectedAlpha)
                    throw new Exception($"Packed thumbnail {entry.ImageId}, tier {tier}: " +
                        $"dimensions {decoded.Width}x{decoded.Height}, expected {entry.PixelWidth}x{entry.PixelHeight}; " +
                        $"alpha {decoded.HasAlpha()}, expected {expectedAlpha}.");
                if(expectedAlpha)
                {
                    var pixel=decoded.Getpoint(decoded.Width/2,decoded.Height/2);
                    if(pixel.Length!=4||Math.Abs(pixel[3]-192)>1)
                        throw new Exception($"PNG packed tier {tier} did not retain the fixture opacity of 192.");
                }
            }
        }

        var unchanged = scanner.Scan(root);
        if (unchanged.Updated != 0 || unchanged.Unchanged != 3 || unchanged.Failed != 0 || fakeFace.Calls!=0)
            throw new Exception("Native import rebuilt unchanged originals.");

        // Only an explicit selected-image request runs native inference.
        // Use the production selected-only scheduler and adapter.
        faceCatalog.SwitchToSelectedAnalysis();
        var inference=new VipsFaceInference(new IntelFacePipeline(fakeFace),media);
        RunSelected(database,faceCatalog,inference,selectedIds).GetAwaiter().GetResult();
        if(fakeFace.Calls!=3)
            throw new Exception("Manual native analysis did not process exactly the three selected images.");
        var originalFingerprint=ReadPixelFingerprint(database,jpegId);
        if(!VipsFaceInference.MatchesPixelFingerprint(jpeg,jpeg,originalFingerprint,CancellationToken.None))
            throw new Exception("A stored face pixel fingerprint must validate the original independently of a missing file hash.");
        var otherFingerprint=originalFingerprint.ToArray();otherFingerprint[0]^=1;
        if(VipsFaceInference.MatchesPixelFingerprint(jpeg,jpeg,otherFingerprint,CancellationToken.None))
            throw new Exception("A different analyzed image must not validate a stale face crop.");
        var request=DateTime.UtcNow.ToString("O");
        var stale=faceCatalog.TryBegin(jpegId,request,allowDisabledFolder:true)! with { ModifiedUtcTicks=0 };
        if(inference.AnalyzeAndPublish(stale,_=>throw new Exception("Stale publication"),CancellationToken.None))
            throw new Exception("Stale explicit source accepted.");
        RunSelected(database,faceCatalog,inference,new[]{jpegId}).GetAwaiter().GetResult();
        if(fakeFace.Calls!=4 ||
            !ReadPixelFingerprint(database,jpegId).SequenceEqual(originalFingerprint))
            throw new Exception("Repeated manual analysis must use the identical pixel pipeline.");

        var placeholder = media.CreateImportErrorPlaceholder(
            Path.Combine(originals, "invalid.jpg"), 1, 1, CancellationToken.None);
        using (var decoded = Image.NewFromFile(placeholder.Path))
            if (decoded.Width != 256 || decoded.Height != 256)
                throw new Exception("Portable error preview failed to encode.");

        foreach (var (path, bytes) in before)
            if (!File.ReadAllBytes(path).SequenceEqual(bytes))
                throw new Exception("Read-only import modified an original.");
        if (Directory.EnumerateFiles(originals).Count() != before.Count)
            throw new Exception("Import created a file alongside an original.");

        Console.WriteLine("PASS: native libvips JPEG, PNG, PSD, packed tiers, error preview and ExifTool metadata.");
    }
    private static byte[] ReadPixelFingerprint(LocalDatabase database,long id)
    {
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT pixel_fingerprint FROM face_analysis WHERE image_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return (byte[])cmd.ExecuteScalar()!;
    }

    private static async Task RunSelected(LocalDatabase database,FaceCatalogRepository faces,
        IFaceInference inference,long[] ids)
    {
        await using var scheduler=new PCasaScheduler();
        scheduler.EnableDurablePackages(database);
        var jobs=new FaceAnalysisScheduler(scheduler,faces,inference,selectedOnly:true);
        var requested=DateTime.UtcNow.ToString("O");
        await jobs.EnqueueSelectedAsync(ids,requestedUtc:requested).WaitAsync(TimeSpan.FromSeconds(30));
        if(!faces.AllSelectedAnalysisCompleted(ids,requested))
            throw new Exception("Manual native analysis did not publish all selected results.");
    }

    private sealed class EmptyDetector : IIntelFaceTensors
    {
        public int Calls { get; private set; }
        public float[] Detect(float[] input)
        {
            Calls++;
            if(input.Length!=270000||input.Any(x=>!float.IsFinite(x)))
                throw new Exception("Shared RGB decode.");
            var result=new float[1400];result[0]=-1;return result;
        }
        public float[] Landmarks(float[] input)=>throw new Exception("No face expected.");
        public float[] Embed(float[] input)=>throw new Exception("No face expected.");
    }
}
