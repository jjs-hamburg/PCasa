using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

internal static class CropFlow
{
    private static bool PixelsEqual(BitmapSource a, BitmapSource b)
    {
        if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight) return false;
        var stride = a.PixelWidth * 4;
        var aa = new byte[stride * a.PixelHeight];
        var bb = new byte[aa.Length];
        new FormatConvertedBitmap(a, PixelFormats.Bgra32, null, 0)
            .CopyPixels(aa, stride, 0);
        new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0)
            .CopyPixels(bb, stride, 0);
        return aa.AsSpan().SequenceEqual(bb);
    }

    private static void VerifyUnicodeRegionRoundtrip()
    {
        var root=Path.Combine(Path.GetTempPath(),"PCasa-Xmp-Transport-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var exif=Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH")!;
            const string name="Müller Bäcker";
            var source=Path.Combine(root,"synthetisch-ä.jpg");
            var bitmap=BitmapSource.Create(900,926,96,96,PixelFormats.Bgr24,null,new byte[900*926*3],900*3);
            var encoder=new JpegBitmapEncoder{QualityLevel=90};
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using(var output=File.Create(source))encoder.Save(output);
            var confirmed=new[]{new XmpFaceRegions.Region(name,.12,.12,.11,.105),
                new XmpFaceRegions.Region(name,.76,.69,.113,.107),
                new XmpFaceRegions.Region(name,.72,.18,.094,.089)};
            using var reader=new ImageExifReader();
            var seed=XmpFaceRegions.Apply(reader.Read(source).Json,[],confirmed)!;
            seed["AppliedToDimensions"]!["W"]="2424";
            seed["AppliedToDimensions"]!["H"]="3066";
            void Utf8Write(string path,params string[] commands)
            {
                var argfile=Path.Combine(root,"utf8-args.txt");
                File.WriteAllLines(argfile,commands.Append(path),new UTF8Encoding(false));
                RunExif(exif,"-charset","filename=UTF8","-@",argfile);
            }
            var prior=new System.Text.Json.Nodes.JsonObject{["Action"]="created",["SoftwareAgent"]="Other editor"};
            Utf8Write(source,"-overwrite_original",XmpFaceRegions.Command(seed),
                XmpFaceRegions.HistoryCommand(new System.Text.Json.Nodes.JsonArray(prior.DeepClone())));
            var original=reader.Read(source,CancellationToken.None,includeRegionHistory:true);
            if(!XmpFaceRegions.Equivalent(seed,XmpFaceRegions.Structure(original.Json))||
                !XmpFaceRegions.HasMismatchedDimensions(original.Json))
                throw new Exception("Stale UTF-8 fixture was not created faithfully.");
            var pixels=EditableImageFormats.DecodeForEdit(source);
            var geometry=new ImageGeometry(pixels.PixelWidth,pixels.PixelHeight);
            var steps=new[]{new PhotoEditStep("rotate",Degrees:7.3)};
            var rotated=PhotoEditSession.Render(pixels,steps,CancellationToken.None,geometry:geometry);
            var prepared=XmpFaceRegions.PrepareTransform(original.Json,geometry,rotated.PixelWidth,rotated.PixelHeight,confirmed);
            void Verify(string path)
            {
                var actual=reader.Read(path,CancellationToken.None,includeRegionHistory:true);
                if(!XmpFaceRegions.Equivalent(prepared.Regions,XmpFaceRegions.Structure(actual.Json))||
                    !XmpFaceRegions.Equivalent(prepared.History,XmpFaceRegions.HistoryStructure(actual.Json))||
                    XmpFaceRegions.Read(actual.Json).Length!=3||
                    XmpFaceRegions.Read(actual.Json).Any(r=>r.Name!=name))
                    throw new Exception("Unicode region geometry, names or archived history changed.");
            }
            var originalBytes=File.ReadAllBytes(source);
            var result=JpegCropWriter.GetAvailableCopyPath(source);
            Task.Run(()=>JpegCropWriter.SaveAsCopy(source,result,steps,CancellationToken.None,confirmed:confirmed)).GetAwaiter().GetResult();
            Verify(result);
            if(!originalBytes.SequenceEqual(File.ReadAllBytes(source)))throw new Exception("Copy changed source.");
            Task.Run(()=>JpegCropWriter.Save(source,steps,CancellationToken.None,confirmed:confirmed)).GetAwaiter().GetResult();
            Verify(source);
            Console.WriteLine("PASS: native Unicode stale-region straightening; copy and in-place save preserve names and complete history.");
        }
        finally{Directory.Delete(root,true);}
    }

    private static void VerifyLargeToneBands(string root)
    {
        const int width=37,height=2081;
        var rgb=new byte[width*height*3];
        var bgra=new byte[width*height*4];
        for(int i=0;i<width*height;i++)
        {
            rgb[i*3]=(byte)(i*13%256);
            rgb[i*3+1]=(byte)(i*7%256);
            rgb[i*3+2]=(byte)(i*3%256);
            bgra[i*4]=rgb[i*3+2];bgra[i*4+1]=rgb[i*3+1];
            bgra[i*4+2]=rgb[i*3];bgra[i*4+3]=255;
        }
        var original=BitmapSource.Create(width,height,96,96,PixelFormats.Bgra32,null,bgra,width*4);
        NativeImageCachePolicy.EnsureConfigured();
        using var native=NetVips.Image.NewFromMemory(rgb,width,height,3,NetVips.Enums.BandFormat.Uchar);
        using var source=native.Copy(interpretation:NetVips.Enums.Interpretation.Srgb);
        var render=typeof(PhotoEditSession).Assembly.GetType("PCasa.App.Services.LargeToneEdit")!
            .GetMethod("Render",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        foreach(var step in new[]{new PhotoEditStep("auto-fix"),new PhotoEditStep("auto-color"),
            new PhotoEditStep("auto-contrast"),new PhotoEditStep("brightness",Amount:.5),
            new PhotoEditStep("sharpen",Amount:.65,Radius:3),
            new PhotoEditStep("denoise-chroma",Amount:.4,Mask:"mask-shadows"),
            new PhotoEditStep("brightness",Amount:.5,Mask:"sky",MaskStrokes:[new(.5,.4,.15)]),
            new PhotoEditStep("brightness",Amount:.5,Mask:"subject",MaskStrokes:[new(.5,.5,.15)]),
            new PhotoEditStep("brightness",Amount:.5,Mask:"background",MaskStrokes:[new(.5,.5,.15)])})
        {
            var path=Path.Combine(root,"band-"+step.Kind+"-"+step.Mask+".raw");
            using(var output=(NetVips.Image)render.Invoke(null,[source,step,path,CancellationToken.None])!)
            {
                var actual=output.WriteToMemory<byte>();
                var expected=PhotoEditSession.Render(original,[step]);
                var pixels=new byte[bgra.Length];expected.CopyPixels(pixels,width*4,0);
                for(int i=0;i<width*height;i++)
                    if(actual[i*3]!=pixels[i*4+2]||actual[i*3+1]!=pixels[i*4+1]||actual[i*3+2]!=pixels[i*4])
                        throw new Exception($"Native tone mismatch at {i%width},{i/width}: {step.Kind}");
            }
            File.Delete(path);
        }
        Console.WriteLine("PASS: native row bands match full raster tone edits including spatial boundaries.");
    }

    private static void VerifyGigapixelPanorama(string root)
    {
        const int width=63576,height=19502;
        var source=Path.Combine(root,"gigapixel.jpg");
        NativeImageCachePolicy.EnsureConfigured();
        using(var image=NetVips.Image.Black(width,height,bands:3))
            image.Jpegsave(source,q:90,keep:NetVips.Enums.ForeignKeep.None);
        var original=ContentHashService.HashFile(source,CancellationToken.None);
        var copy=JpegCropWriter.GetAvailableCopyPath(source);
        var crop=new PhotoEditStep("crop",X:.2,Y:.2,Width:.1,Height:.1);
        // Keep the original over 4GB in BGRA terms; test full-resolution
        // geometry, both publication modes and the shared native metadata path.
        Task.Run(()=>JpegCropWriter.SaveAsCopy(source,copy,[crop],CancellationToken.None)).GetAwaiter().GetResult();
        var expected=((int)Math.Round(width*.1),(int)Math.Round(height*.1));
        if(VipsImageSource.ReadDimensions(copy)!=expected||
            !original.SequenceEqual(ContentHashService.HashFile(source,CancellationToken.None)))
            throw new Exception("Gigapixel crop changed the original or reduced the result resolution.");
        Task.Run(()=>JpegCropWriter.Save(source,[crop,new PhotoEditStep("rotate",Degrees:3)],CancellationToken.None)).GetAwaiter().GetResult();
        var radians=3*Math.PI/180;
        double ratio=expected.Item1/(double)expected.Item2;
        double safe=Math.Min(expected.Item1/(ratio*Math.Cos(radians)+Math.Sin(radians)),
            expected.Item2/(ratio*Math.Sin(radians)+Math.Cos(radians)));
        if(VipsImageSource.ReadDimensions(source)!=((int)Math.Floor(ratio*safe)-2,(int)Math.Floor(safe)-2))
            throw new Exception("Gigapixel straighten did not preserve the expected crop geometry.");
        Console.WriteLine("PASS: 63,576 × 19,502 JPEG crop and straighten use full-resolution native geometry.");
    }

    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "PCasa-Crop-Smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "croptest.jpg");
        var raw = Path.Combine(root, "untouched.arw");
        try
        {
            // Real JPEG, not a mocked bitmap, encoded on WPF's STA.
            var pixels = new byte[480 * 320 * 4];
            for (int y = 0; y < 320; y++)
            for (int x = 0; x < 480; x++)
            {
                int n = (y * 480 + x) * 4;
                pixels[n] = (byte)(x % 256);
                pixels[n + 1] = (byte)(y % 256);
                pixels[n + 2] = 160;
                pixels[n + 3] = 255;
            }
            var bitmap = BitmapSource.Create(480, 320, 96, 96,
                PixelFormats.Bgra32, null, pixels, 480 * 4);

            // Grouped sliders are one serializable history entry, rendered
            // by the same pipeline as the individual legacy operations.
            PhotoEditStep[] groupSteps = [new("brightness", Amount: 1.5),
                new("shadows", Amount: .25), new("contrast", Amount: -.15)];
            var group = new PhotoEditStep("tone-group", ToneSteps: groupSteps);
            var grouped = new PhotoEditSession(188, bitmap);
            var expectedGroup = PhotoEditSession.Render(bitmap, groupSteps);
            if (!PixelsEqual(grouped.RenderDraft(group), expectedGroup) ||
                grouped.HasChanges)
                throw new Exception("Grouped tone preview differs from individual operations.");
            var serialized = System.Text.Json.JsonSerializer.Serialize(group);
            var replay = System.Text.Json.JsonSerializer.Deserialize<PhotoEditStep>(serialized)!;
            if (!PixelsEqual(grouped.CommitDraft(replay), expectedGroup) ||
                grouped.AppliedSteps.Count != 1)
                throw new Exception("Grouped tone recipe was not one replayable step.");
            grouped.Undo();
            if (grouped.HasChanges || !PixelsEqual(grouped.Render(), bitmap))
                throw new Exception("Grouped tone undo failed.");
            grouped.Redo();
            if (!PixelsEqual(grouped.Render(), expectedGroup))
                throw new Exception("Grouped tone redo failed.");

            // Alpha.47: the swipe viewer must compare corresponding
            // pixels even after several edits and an actual crop. Do not
            // stretch the entire original onto the cropped output frame.
            var geometry = new PhotoEditSession(4701, bitmap);
            geometry.Apply(new PhotoEditStep("brightness", Amount: .2));
            var cropRect = new PhotoEditStep("crop",
                X: .125, Y: .25, Width: .625, Height: .5);
            geometry.Apply(cropRect);
            var alignedBefore = geometry.RenderAlignedOriginal();
            var expectedBefore = PhotoEditSession.Render(bitmap, [cropRect]);
            var editedAfter = geometry.Render();
            if (!PixelsEqual(alignedBefore, expectedBefore) ||
                alignedBefore.PixelWidth != editedAfter.PixelWidth ||
                alignedBefore.PixelHeight != editedAfter.PixelHeight)
                throw new Exception("Swipe comparison distorted an internal crop.");

            var withPending = geometry.RenderAlignedOriginal(
                new PhotoEditStep("crop", X: .1, Y: .1, Width: .8, Height: .8));
            if (withPending.PixelWidth >= alignedBefore.PixelWidth ||
                withPending.PixelHeight >= alignedBefore.PixelHeight)
                throw new Exception("Live crop was not reflected in original alignment.");
            Console.WriteLine("PASS: Alpha.47 crop-aware swipe comparison alignment.");

            // Every draft type uses the same prospective recipe and commit.
            // Verify an ordered mixed geometry/tone/detail sequence with
            // exact pixels, undo/redo, and repeated automatic correction.
            var mixed = new PhotoEditSession(7701, bitmap);
            PhotoEditStep[] drafts =
            [
                new("crop", X: .15, Y: .1, Width: .55, Height: .7),
                new("rotate", Degrees: 4.5),
                new("brightness", Amount: .15),
                new("contrast", Amount: .12),
                new("highlights", Amount: .1),
                new("shadows", Amount: .1),
                new("temperature", Amount: .1),
                new("tint", Amount: .1),
                new("saturation", Amount: .2),
                new("denoise-luma", Amount: .2),
                new("denoise-chroma", Amount: .2),
                new("sharpen", Amount: .2, Radius: 2, Detail: .7),
                new("auto-fix"), new("auto-contrast"), new("auto-color"),
                new("auto-sharpen")
            ];
            foreach (var draft in drafts)
            {
                var previous = mixed.Render();
                var count = mixed.AppliedSteps.Count;
                var preview = mixed.RenderDraft(draft);
                if (mixed.AppliedSteps.Count != count || !PixelsEqual(previous, mixed.Render()))
                    throw new Exception("Draft mutated accepted history: " + draft.Kind);
                var committedDraft = mixed.CommitDraft(draft);
                if (mixed.AppliedSteps.Count != count + 1 ||
                    !PixelsEqual(preview, committedDraft) || !PixelsEqual(preview, mixed.Render()))
                    throw new Exception("Apply changed draft pixels: " + draft.Kind);
                mixed.Undo();
                if (!PixelsEqual(previous, mixed.Render()))
                    throw new Exception("Undo lost accepted state: " + draft.Kind);
                mixed.Redo();
                if (!PixelsEqual(preview, mixed.Render()))
                    throw new Exception("Redo lost committed state: " + draft.Kind);
            }
            var beforeRepeat = mixed.Render();
            var repeatedAuto = new PhotoEditStep("auto-color");
            if (mixed.CanApply(repeatedAuto) ||
                !PixelsEqual(beforeRepeat, mixed.RenderDraft(repeatedAuto)) ||
                !PixelsEqual(beforeRepeat, mixed.CommitDraft(repeatedAuto)) ||
                mixed.AppliedSteps.Count != drafts.Length)
                throw new Exception("Automatic preview diverged from idempotent apply.");
            Console.WriteLine("PASS: Alpha.77 mixed drafts, Apply, Undo/Redo and automatic idempotence.");

            // Alpha.28: editor previews must use full-resolution zoom
            // geometry even when filters replace a smaller preview buffer.
            var physical = ViewerImageGeometry.LogicalEditPixels(
                6000, 4000, 1500, 1000, 1500, 1000);
            if (physical != (6000d, 4000d))
                throw new Exception("An unchanged edit preview reset logical zoom.");
            var croppedPhysical = ViewerImageGeometry.LogicalEditPixels(
                6000, 4000, 1500, 1000, 750, 500);
            if (croppedPhysical != (3000d, 2000d))
                throw new Exception("Zoom geometry lost physical crop dimensions.");

            // Alpha.30: a persisted square crop must never be forced into
            // the original landscape rectangle while catalog rescan is pending.
            var corrected = ViewerImageGeometry.CorrectStaleAspect(
                6000, 4000, 1200, 1200);
            if (Math.Abs(corrected.Width - corrected.Height) > .001 ||
                ViewerImageGeometry.NeedsAspectCorrection(
                    (int)corrected.Width, (int)corrected.Height, 1200, 1200))
                throw new Exception("Square saved crop stretches into a portrait.");
            var originalAspect = ViewerImageGeometry.CorrectStaleAspect(
                6000, 4000, 1200, 800);
            if (originalAspect != (6000d, 4000d))
                throw new Exception("Original uncropped zoom geometry changed.");

            // Removed mask UI must not affect ordinary full-frame editing.
            // Automatic correction is still idempotent, and highlights still
            // apply at their documented full-image default.
            var tonePixels = new byte[16 * 16 * 4];
            for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
            {
                var i = (y * 16 + x) * 4;
                tonePixels[i] = y < 8 ? (byte)210 : (byte)50;
                tonePixels[i + 1] = y < 8 ? (byte)180 : (byte)75;
                tonePixels[i + 2] = y < 8 ? (byte)160 : (byte)90;
                tonePixels[i + 3] = 255;
            }
            var toneSource = BitmapSource.Create(16, 16, 96, 96,
                PixelFormats.Bgra32, null, tonePixels, 16 * 4);
            var once = new PhotoEditSession(457, toneSource);
            once.Apply(new PhotoEditStep("auto-fix"));
            var onceRendered = once.Render();
            once.Apply(new PhotoEditStep("auto-fix"));
            if (once.AppliedSteps.Count != 1 ||
                !PixelsEqual(once.Render(), onceRendered))
                throw new Exception("Automatic correction compounded on repeat.");
            var highlightsResult = PhotoEditSession.Render(toneSource,
                [new PhotoEditStep("highlights", Amount: .8)]);
            var highlightsBytes = new byte[tonePixels.Length];
            highlightsResult.CopyPixels(highlightsBytes, 16 * 4, 0);
            var top = (2 * 16 + 8) * 4;
            if (highlightsBytes.AsSpan(top, 3)
                .SequenceEqual(tonePixels.AsSpan(top, 3)))
                throw new Exception("Full-image highlights adjustment failed.");
            Console.WriteLine("PASS: Alpha.31 full-frame tone, auto idempotence and no masks.");

            var encoder = new JpegBitmapEncoder { QualityLevel = 91 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(path)) encoder.Save(output);
            var exif = Environment.GetEnvironmentVariable("PCASA_EXIFTOOL_PATH");
            if (string.IsNullOrWhiteSpace(exif) || !File.Exists(exif))
                throw new Exception("Test requires installed ExifTool.");
            RunExif(exif, "-overwrite_original", "-GPSLatitude=53.5",
                "-GPSLatitudeRef=N", "-GPSLongitude=10.25",
                "-GPSLongitudeRef=E", "-Keywords=PCasaCropSmoke", path);
            var original = File.ReadAllBytes(path);

            // Real encoded output, not merely a coordinate-unit test: native
            // ExifTool must confirm the new dimensions and clipped region.
            var faceSource=Path.Combine(root,"face-geometry.jpg");
            File.Copy(path,faceSource);
            using(var faceReader=new ImageExifReader())
            {
                var originalRegions=new[]{new XmpFaceRegions.Region("Partial",.1,.2,.3,.2),
                    new XmpFaceRegions.Region("Outside",.8,.8,.1,.1)};
                var structure=XmpFaceRegions.Apply(faceReader.Read(faceSource).Json,[],originalRegions);
                RunExif(exif,"-overwrite_original",XmpFaceRegions.Command(structure),faceSource);
                var sourceBytes=File.ReadAllBytes(faceSource);
                var copied=JpegCropWriter.GetAvailableCopyPath(faceSource);
                Task.Run(()=>JpegCropWriter.SaveAsCopy(faceSource,copied,
                    [new PhotoEditStep("crop",.2,.1,.5,.5)],CancellationToken.None)).GetAwaiter().GetResult();
                var actual=XmpFaceRegions.Read(faceReader.Read(copied).Json);
                if(!sourceBytes.SequenceEqual(File.ReadAllBytes(faceSource))||actual.Length!=1||
                    !XmpFaceRegions.Same(actual[0],new("Partial",0,.2,.4,.4)))
                    throw new Exception("Native crop did not preserve the source and verify the clipped XMP region.");
                // Fractional straightening produces nontrivial normalized
                // geometry and more than one surviving face. Verify native
                // roundtrip, not just the previously tested exact crop fractions.
                var straightenSource=Path.Combine(root,"straighten-regions.jpg");
                File.Copy(faceSource,straightenSource);
                var straightenBytes=File.ReadAllBytes(straightenSource);
                var straightenCopy=JpegCropWriter.GetAvailableCopyPath(straightenSource);
                var straightenSteps=new[]{new PhotoEditStep("rotate",Degrees:7.3)};
                var straightenPixels=EditableImageFormats.DecodeForEdit(straightenSource);
                var straightenGeometry=new ImageGeometry(straightenPixels.PixelWidth,straightenPixels.PixelHeight);
                var rotated=PhotoEditSession.Render(straightenPixels,straightenSteps,CancellationToken.None,geometry:straightenGeometry);
                var expectedStraightenRegions=XmpFaceRegions.PrepareTransform(faceReader.Read(straightenSource).Json,straightenGeometry,
                    rotated.PixelWidth,rotated.PixelHeight).Regions;
                Task.Run(()=>JpegCropWriter.SaveAsCopy(straightenSource,straightenCopy,straightenSteps,CancellationToken.None)).GetAwaiter().GetResult();
                if(!straightenBytes.SequenceEqual(File.ReadAllBytes(straightenSource))||
                    !XmpFaceRegions.Equivalent(expectedStraightenRegions,XmpFaceRegions.Structure(faceReader.Read(straightenCopy).Json)))
                    throw new Exception("Native straightening failed the full region roundtrip.");
                Task.Run(()=>JpegCropWriter.Save(straightenSource,straightenSteps,CancellationToken.None)).GetAwaiter().GetResult();
                if(!XmpFaceRegions.Equivalent(expectedStraightenRegions,XmpFaceRegions.Structure(faceReader.Read(straightenSource).Json)))
                    throw new Exception("Native in-place straightening failed the full region roundtrip.");
                var undefinedSource=Path.Combine(root,"undefined-exif-orientation.jpg");
                File.Copy(faceSource,undefinedSource);
                RunExif(exif,"-overwrite_original","-IFD0:Orientation#=0",undefinedSource);
                var undefinedExif=faceReader.Read(undefinedSource);
                if(System.Text.Json.Nodes.JsonNode.Parse(undefinedExif.Json)?["IFD0:Orientation"]?.ToString()!="0")
                    throw new Exception("Invalid orientation fixture not created.");
                var undefinedBytes=File.ReadAllBytes(undefinedSource);
                var undefinedCopy=JpegCropWriter.GetAvailableCopyPath(undefinedSource);
                Task.Run(()=>JpegCropWriter.SaveAsCopy(undefinedSource,undefinedCopy,
                    [new PhotoEditStep("crop",.2,.1,.5,.5)],CancellationToken.None)).GetAwaiter().GetResult();
                var repairedOrientation=faceReader.Read(undefinedCopy);
                var repairedRegions=XmpFaceRegions.Read(repairedOrientation.Json);
                if(!undefinedBytes.SequenceEqual(File.ReadAllBytes(undefinedSource))||
                    System.Text.Json.Nodes.JsonNode.Parse(repairedOrientation.Json)?["IFD0:Orientation"]?.ToString()!="1"||
                    repairedRegions.Length!=1||!XmpFaceRegions.Same(repairedRegions[0],new("Partial",0,.2,.4,.4)))
                    throw new Exception("Undefined EXIF orientation prevented correct crop or changed the source.");
                var staleSource=Path.Combine(root,"stale-face-geometry.jpg");
                File.Copy(faceSource,staleSource);
                var stale=XmpFaceRegions.Structure(faceReader.Read(staleSource).Json)!.AsObject();
                stale["AppliedToDimensions"]!["W"]="1234";
                var previous=new System.Text.Json.Nodes.JsonObject{["Action"]="created",["SoftwareAgent"]="Other editor"};
                RunExif(exif,"-overwrite_original",XmpFaceRegions.Command(stale),
                    XmpFaceRegions.HistoryCommand(new System.Text.Json.Nodes.JsonArray(previous.DeepClone())),staleSource);
                var staleBytes=File.ReadAllBytes(staleSource);
                var staleCopy=JpegCropWriter.GetAvailableCopyPath(staleSource);
                Task.Run(()=>JpegCropWriter.SaveAsCopy(staleSource,staleCopy,
                    [new PhotoEditStep("crop",.2,.1,.5,.5)],CancellationToken.None,confirmed:[originalRegions[0]])).GetAwaiter().GetResult();
                var repaired=faceReader.Read(staleCopy,CancellationToken.None,includeRegionHistory:true);
                var archived=XmpFaceRegions.HistoryStructure(repaired.Json)!.AsArray();
                var repairedFaces=XmpFaceRegions.Read(repaired.Json);
                if(!staleBytes.SequenceEqual(File.ReadAllBytes(staleSource))||archived.Count!=2||
                    !XmpFaceRegions.Equivalent(previous,archived[0])||
                    !XmpFaceRegions.Equivalent(stale,XmpFaceRegions.ArchivedRegion(archived[1]))||
                    repairedFaces.Length!=1||!XmpFaceRegions.Same(repairedFaces[0],new("Partial",0,.2,.4,.4)))
                    throw new Exception("Native stale region recovery lost metadata or guessed positions.");
            }
            Console.WriteLine("PASS: native full-resolution crop writes exact clipped portable face geometry.");
            VerifyUnicodeRegionRoundtrip();

            // Restoring older pixels must not restore older descriptive metadata.
            foreach (var extension in new[] { ".jpg", ".png" })
            {
                var annotated = Path.Combine(root, "Wiederherstellung-ä" + extension);
                var asciiSeed=Path.Combine(root,"restore-annotations-seed"+extension);
                EditableImageFormats.Encode(bitmap, asciiSeed);
                RunExif(exif, "-overwrite_original", "-XMP-dc:Subject=archived-tag",
                    "-EXIF:DateTimeOriginal=2024:01:02 03:04:05", asciiSeed);
                File.Move(asciiSeed,annotated);
                var annotationUndo = new UndoHistoryService(new UndoOptions
                {
                    DirectoryPath = Path.Combine(root, "annotation-undo-" + extension.TrimStart('.')),
                    MaximumVersionsPerImage = 3,
                    MaximumBytes = 1024L * 1024 * 1024
                });
                var archived = annotationUndo.CaptureBeforeSave(annotated, CancellationToken.None);
                var editedAnnotation = Path.Combine(root, "restore-annotations-edited" + extension);
                EditableImageFormats.Encode(new CroppedBitmap(bitmap,
                    new Int32Rect(0, 0, 240, 160)), editedAnnotation);
                RunExif(exif, "-overwrite_original", "-XMP-dc:Subject=current-tag",
                    "-EXIF:DateTimeOriginal=2025:02:03 04:05:06", editedAnnotation);
                File.Move(editedAnnotation, annotated, overwrite: true);
                Task.Run(() => annotationUndo.Restore(annotated, archived.Id,
                    CancellationToken.None)).GetAwaiter().GetResult();
                using var keywordReader = new ExifToolKeywordWriter.Session();
                if (!keywordReader.Read(annotated).SequenceEqual(new[] { "current-tag" }) ||
                    ExifDateMetadata.ReadFields(annotated).DateTimeOriginal != "2025:02:03 04:05:06" ||
                    EditableImageFormats.Dimensions(annotated) != (480, 320))
                    throw new Exception("Restore changed current metadata or failed to restore pixels: " + extension);
                var archivedBytes=File.ReadAllBytes(archived.SnapshotPath);
                Task.Run(()=>annotationUndo.Restore(annotated,archived.Id,CancellationToken.None,
                    restoreMetadata:true)).GetAwaiter().GetResult();
                if(!File.ReadAllBytes(annotated).SequenceEqual(archivedBytes)||
                    ExifDateMetadata.ReadFields(annotated).DateTimeOriginal!="2024:01:02 03:04:05"||
                    !keywordReader.Read(annotated).SequenceEqual(new[]{"archived-tag"}))
                    throw new Exception("Full Undo failed to restore exact archived bytes and metadata: "+extension);

            }

            // Alpha.61 regression: a COLOR-ONLY edit must save normally
            // AND as copy, with all protected EXIF/XMP/IPTC camera dates
            // intact, not just DateTimeOriginal. Exercise real ExifTool
            // transfer and MTA staging, including subsecond/timezone data.
            var datedSource = Path.Combine(root, "dates-color.jpg");
            File.Copy(path, datedSource);
            RunExif(exif, "-overwrite_original",
                "-EXIF:DateTimeOriginal=2026:11:21 10:11:12",
                "-EXIF:CreateDate=2026:11:21 10:11:12",
                "-EXIF:ModifyDate=2026:11:21 10:11:12",
                "-EXIF:SubSecTimeOriginal=741",
                "-EXIF:SubSecTimeDigitized=741",
                "-EXIF:OffsetTimeOriginal=+01:00",
                "-EXIF:OffsetTimeDigitized=+01:00",
                "-XMP-exif:DateTimeOriginal=2026:11:21 10:11:12+01:00",
                "-XMP-xmp:CreateDate=2026:11:21 10:11:12+01:00",
                "-IPTC:DateCreated=2026:11:21",
                "-IPTC:TimeCreated=10:11:12+01:00",
                datedSource);
            using var protectedKeywords = new ExifToolKeywordWriter.Session();
            protectedKeywords.Write(datedSource, ["Original-PCasa-Tag"]);
            var reference = Path.Combine(root, "dates-reference.jpg");
            File.Copy(datedSource, reference);
            var referenceDates = ExifDateMetadata.ReadFields(reference);
            if (referenceDates.DateTimeOriginal != "2026:11:21 10:11:12" ||
                referenceDates.CreateDate != "2026:11:21 10:11:12")
                throw new Exception("EXIF date-rich test fixture was not created.");

            // Force precisely the failure class seen in Alpha.59/60: the
            // staged metadata disagrees with the original, but the source
            // must never be changed during the protected-dates repair.
            var damaged = Path.Combine(root, "dates-damaged.jpg");
            File.Copy(datedSource, damaged);
            RunExif(exif, "-overwrite_original",
                "-EXIF:DateTimeOriginal=2037:02:03 04:05:06",
                "-EXIF:SubSecTimeOriginal=",
                "-XMP-xmp:CreateDate=2037:02:03 04:05:06",
                damaged);
            var rejected = false;
            try { ExifDateMetadata.VerifyUnchanged(datedSource, damaged); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected)
                throw new Exception("Changed EXIF dates escaped strict validation.");
            ExifDateMetadata.Preserve(datedSource, damaged);
            ExifDateMetadata.VerifyUnchanged(datedSource, damaged);
            if (!File.ReadAllBytes(reference).SequenceEqual(
                    File.ReadAllBytes(datedSource)))
                throw new Exception("Date repair modified the source image.");

            var colorSteps = new[] { new PhotoEditStep("saturation", Amount: .2) };
            var datedOriginalBytes = File.ReadAllBytes(datedSource);
            var datedCopy = JpegCropWriter.GetAvailableCopyPath(datedSource);
            Task.Run(() => JpegCropWriter.SaveAsCopy(datedSource, datedCopy,
                colorSteps, CancellationToken.None)).GetAwaiter().GetResult();
            ExifDateMetadata.VerifyUnchanged(reference, datedCopy);
            if (!File.ReadAllBytes(datedSource).SequenceEqual(datedOriginalBytes) ||
                !protectedKeywords.Read(datedCopy).SequenceEqual(new[] { "Original-PCasa-Tag" }))
                throw new Exception("Color SaveCopy changed protected metadata or source bytes.");

            Task.Run(() => JpegCropWriter.Save(datedSource, colorSteps,
                CancellationToken.None)).GetAwaiter().GetResult();
            ExifDateMetadata.VerifyUnchanged(reference, datedSource);
            if (ExifDateMetadata.ReadFields(datedSource) != referenceDates ||
                !protectedKeywords.Read(datedSource).SequenceEqual(new[] { "Original-PCasa-Tag" }))
                throw new Exception("Color Save changed EXIF photo dates.");
            if (Directory.GetFiles(root, ".pcasa-edit-*").Length != 0)
                throw new Exception("Date-preserving color save left staged files.");
            Console.WriteLine(
                "PASS: Alpha.61 color-only Save/SaveCopy and staged-date repair preserve exact " +
                "EXIF/XMP/IPTC capture dates, timezone and subseconds.");

            // Alpha.62: reproduce the actual scanner-JPEG metadata anomaly,
            // without checking a private user photograph into public source.
            // The Canon scanner stored EXIF CreateDate as yyyy/MM/dd, while
            // DateTimeOriginal/ModifyDate and XMP/IPTC use canonical forms.
            // ExifTool's typed date writer normalizes this source text and
            // a strict source/staged metadata comparison then rejects Save.
            var scanner = Path.Combine(root, "scanner-noncanonical.jpg");
            File.Copy(datedSource, scanner);
            RunExif(exif, "-overwrite_original",
                "-EXIF:CreateDate=2022:01:30 14:13:38", scanner);
            PatchSingleAscii(scanner,
                "2022:01:30 14:13:38", "2022/01/30 14:13:38");
            var scannerReference = Path.Combine(root, "scanner-reference.jpg");
            File.Copy(scanner, scannerReference);
            if (ExifDateMetadata.ReadFields(scanner).CreateDate !=
                "2022/01/30 14:13:38")
                throw new Exception(
                    "Noncanonical scanner EXIF test fixture was normalized on read.");

            // Different punctuation, identical date AND time: safe. The
            // comparison is semantic, never a raw ASCII byte comparison.
            var canonicalCopy = Path.Combine(root, "scanner-canonical.jpg");
            File.Copy(scanner, canonicalCopy);
            PatchSingleAscii(canonicalCopy,
                "2022/01/30 14:13:38", "2022:01:30 14:13:38");
            ExifDateMetadata.VerifyUnchanged(scanner, canonicalCopy);
            if (ExifDateMetadata.ReadFields(canonicalCopy).CreateDate ==
                ExifDateMetadata.ReadFields(scanner).CreateDate)
                throw new Exception(
                    "Date separator test did not create distinct raw values.");

            // Safety: a true one-second change is NOT mere normalization.
            var wrongTime = Path.Combine(root, "scanner-wrong-time.jpg");
            File.Copy(canonicalCopy, wrongTime);
            PatchSingleAscii(wrongTime,
                "2022:01:30 14:13:38", "2022:01:30 14:13:39");
            var changedTimeRejected = false;
            try { ExifDateMetadata.VerifyUnchanged(scanner, wrongTime); }
            catch (InvalidDataException) { changedTimeRejected = true; }
            if (!changedTimeRejected)
                throw new Exception(
                    "Actual time change was incorrectly accepted as separators.");

            // Also check that the narrowly scoped normalizer does not
            // equate missing timestamps, changed offsets, altered fractions,
            // invalid dates or changed calendar days. XMP ISO/EXIF native
            // punctuation may differ without any timezone conversion.
            var dateEquivalent = typeof(ExifDateMetadata).GetMethod(
                "SameProtectedTag", System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Date equivalence comparator is missing.");
            bool Equivalent(string tag, string? left, string? right)
                => (bool)dateEquivalent.Invoke(null, [tag, left, right])!;
            if (!Equivalent("EXIF:CreateDate",
                    "2022/01/30 14:13:38", "2022:01:30 14:13:38") ||
                !Equivalent("XMP-xmp:CreateDate",
                    "2022:01:30 14:13:38+01:00",
                    "2022-01-30T14:13:38+01:00") ||
                !Equivalent("IPTC:DateCreated", "2022/01/30", "2022:01:30") ||
                Equivalent("EXIF:CreateDate",
                    "2022/01/30 14:13:38", "2022:01:30 14:13:39") ||
                Equivalent("EXIF:CreateDate",
                    "2022/01/30 14:13:38", null) ||
                Equivalent("EXIF:CreateDate",
                    "2022/02/30 14:13:38", "2022:02:30 14:13:38") ||
                Equivalent("XMP-xmp:CreateDate",
                    "2022/01/30 14:13:38+01:00",
                    "2022:01:30 14:13:38+02:00") ||
                Equivalent("EXIF:SubSecTimeOriginal", "007", "7") ||
                Equivalent("EXIF:OffsetTimeOriginal", "+01:00", "+02:00") ||
                Equivalent("IPTC:DateCreated", "2022/01/30", "2022:01:31"))
                throw new Exception(
                    "Protected date normalization accepted a changed date/time or " +
                    "rejected equivalent separator formats.");

            if (!File.ReadAllBytes(scanner).SequenceEqual(
                    File.ReadAllBytes(scannerReference)))
                throw new Exception("EXIF comparison modified original JPEG.");

            // Exercise the actual encoder and ExifTool metadata copy:
            // no raw TIFF patching is required even when ExifTool chooses
            // canonical separators on the staged JPEG. Reconcile only
            // genuinely changed/missing fields and verify the dates again.
            var untreatedStage = Path.Combine(root, "scanner-stage.jpg");
            var copyMetadataMethod = typeof(JpegCropWriter).GetMethod(
                "CopyMetadata", System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Pixel editor metadata copier not found.");
            Task.Run(() =>
            {
                var rendered = PhotoEditSession.Render(
                    EditableImageFormats.DecodeForEdit(scanner), colorSteps);
                EditableImageFormats.Encode(rendered, untreatedStage);
                copyMetadataMethod.Invoke(null,
                    [scanner, untreatedStage, rendered.PixelWidth,
                        rendered.PixelHeight, CancellationToken.None, null, null]);
            }).GetAwaiter().GetResult();
            ExifDateMetadata.Preserve(scanner, untreatedStage);
            ExifDateMetadata.VerifyUnchanged(scanner, untreatedStage);
            File.Delete(untreatedStage);

            // Both public save modes must succeed with this exact EXIF
            // condition. Real MTA pipeline, real ExifTool, strict read-back.
            var scannerBytes = File.ReadAllBytes(scanner);
            var scannerCopy = JpegCropWriter.GetAvailableCopyPath(scanner);
            Task.Run(() => JpegCropWriter.SaveAsCopy(scanner, scannerCopy,
                colorSteps, CancellationToken.None)).GetAwaiter().GetResult();
            ExifDateMetadata.VerifyUnchanged(scannerReference, scannerCopy);
            if (!File.ReadAllBytes(scanner).SequenceEqual(scannerBytes))
                throw new Exception("Noncanonical EXIF SaveCopy altered source.");

            Task.Run(() => JpegCropWriter.Save(scanner, colorSteps,
                CancellationToken.None)).GetAwaiter().GetResult();
            ExifDateMetadata.VerifyUnchanged(scannerReference, scanner);
            // The saved JPEG may legitimately contain either separator
            // spelling; only the calendar date/time must match.
            if (!Equivalent("EXIF:CreateDate",
                ExifDateMetadata.ReadFields(scannerReference).CreateDate,
                ExifDateMetadata.ReadFields(scanner).CreateDate))
                throw new Exception(
                    "Scanner's semantic EXIF CreateDate was modified.");
            if (Directory.GetFiles(root, ".pcasa-edit-*").Length != 0)
                throw new Exception("Noncanonical EXIF save leaked staged files.");
            Console.WriteLine(
                "PASS: Alpha.62 slash/colon EXIF dates compare by value for color " +
                "Save/SaveCopy; changed times, offsets, fractions and missing dates fail.");

            // Alpha.37: libvips must release native source handles when a
            // thumbnail has finished. Otherwise the viewer may keep Windows
            // File.Replace blocked even after the result was decoded.
            NativeImageCachePolicy.EnsureConfigured();
            if (NetVips.Cache.MaxFiles != 0)
                throw new Exception("libvips image reader did not disable cached native file handles.");
            using (var thumb = NetVips.Image.Thumbnail(path, 96))
                _ = thumb.JpegsaveBuffer();
            using (var exclusive = File.Open(path, FileMode.Open,
                       FileAccess.ReadWrite, FileShare.None))
                if (exclusive.Length != original.Length)
                    throw new Exception("Native preview left the source image locked.");
            Console.WriteLine("PASS: libvips thumbnail releases original file handle.");

            // Simulate a short foreign reader lock and verify that one
            // validated staged write succeeds without losing/overwriting
            // its original source and without a second edit transaction.
            var blockedTarget = Path.Combine(root, "locked-replace-target.jpg");
            var readyStage = Path.Combine(root, "locked-replace-stage.jpg");
            File.WriteAllBytes(blockedTarget, [1, 2, 3, 4]);
            File.WriteAllBytes(readyStage, [5, 6, 7, 8]);
            var heldReplace = new FileStream(blockedTarget, FileMode.Open,
                FileAccess.Read, FileShare.Read);
            var replaceMethod = typeof(JpegCropWriter).GetMethod(
                "ReplaceWithSharingRetry",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Sharing-lock retry implementation missing.");
            try
            {
                var runningReplace = Task.Run(() => replaceMethod.Invoke(
                    null, [readyStage, blockedTarget, CancellationToken.None]));
                Thread.Sleep(480);
                heldReplace.Dispose();
                runningReplace.GetAwaiter().GetResult();
            }
            finally { heldReplace.Dispose(); }
            if (!File.ReadAllBytes(blockedTarget).AsSpan().SequenceEqual(new byte[] { 5, 6, 7, 8 }) ||
                File.Exists(readyStage))
                throw new Exception("Locked edit could not commit after reader released.");
            Console.WriteLine("PASS: One atomic image write survives a transient Windows sharing lock.");

            // Panorama output can be rendered into an arbitrary folder. A
            // local working copy inherits source tags/GPS; the rendered file
            // outside PCasa remains byte-for-byte unchanged.
            var renderedDirectory = Path.Combine(root, "external-panorama-output");
            Directory.CreateDirectory(renderedDirectory);
            var foreignRendered = Path.Combine(renderedDirectory, "AutopanoOutput.jpg");
            File.Copy(path, foreignRendered);
            var foreignBytes = File.ReadAllBytes(foreignRendered);
            var secondSource = Path.Combine(root, "panorama-second.jpg");
            File.Copy(path, secondSource);
            var panorama = PanoramaTransaction.Begin(
                [(21L, path), (22L, secondSource)],
                ["PCasaCropSmoke"], 53.5, 10.25);
            string imported;
            try
            {
                var stagedPanorama = PanoramaTransaction.StageExternalResult(
                    panorama, foreignRendered);
                if (stagedPanorama == foreignRendered ||
                    !stagedPanorama.StartsWith(panorama.Directory,
                        StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Autopano result was not staged locally.");
                imported = PanoramaTransaction.Import(panorama, stagedPanorama);
            }
            finally { PanoramaTransaction.Cleanup(panorama); }
            if (!Path.GetFileName(imported).Equals(
                    "croptest-2px-Panorama.jpg", StringComparison.OrdinalIgnoreCase) ||
                !File.ReadAllBytes(foreignRendered).SequenceEqual(foreignBytes))
                throw new Exception("External panorama result was overwritten or misnamed.");
            var panoramaExif = ReadExif(exif, "-n", "-GPSLatitude",
                "-GPSLongitude", "-Keywords", imported);
            if (!panoramaExif.Contains("53.5") ||
                !panoramaExif.Contains("10.25") ||
                !panoramaExif.Contains("PCasaCropSmoke"))
                throw new Exception("Autopano import lost inherited tags/GPS: " + panoramaExif);
            Console.WriteLine("PASS: Arbitrary Autopano export path imports safely with tags and GPS.");
            VerifyLargeToneBands(root);
            VerifyGigapixelPanorama(root);

            // Alpha.35: verifying an ordinary JPEG's still-image format must
            // NOT leave a native libvips loader holding the source open before
            // Windows File.Replace. A fresh exclusive handle is a direct
            // regression check for that particular failure path.
            EditableImageFormats.ValidateStillImage(path);
            var testedDimensions = EditableImageFormats.Dimensions(path);
            if (testedDimensions != (480, 320))
                throw new Exception("JPEG dimensions verification lost physical pixel dimensions.");
            using (var exclusive = new FileStream(path, FileMode.Open,
                       FileAccess.ReadWrite, FileShare.None))
                if (exclusive.Length != original.Length)
                    throw new Exception("Still-image format/dimensions probe kept the JPEG locked.");

            // Alpha.35: the forensic probe MUST detect a held source handle
            // and must never alter or close that handle. Windows Restart
            // Manager may or may not identify its owner (especially on SMB).
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.Read))
            {
                var report = FileLockDiagnostics.DescribeFailure(
                    "Image.Edit.Replace:rotate",
                    new IOException("Synthetic sharing violation"), path);
                if (!report.Contains("Image.Edit.Replace:rotate") ||
                    !report.Contains("exclusive-read=failed(") ||
                    !report.Contains("exclusive-write=failed(") ||
                    !report.Contains("HRESULT=0x") ||
                    !report.Contains(path))
                    throw new Exception("File lock diagnostics did not report a held source.");
            }
            var freeReport = FileLockDiagnostics.DescribeFailure(
                "Image.Edit.Replace:rotate",
                new IOException("Synthetic sharing violation"), path);
            if (!freeReport.Contains("exclusive-read=ok") ||
                !freeReport.Contains("exclusive-write=ok") ||
                !File.ReadAllBytes(path).SequenceEqual(original))
                throw new Exception("File lock diagnosis modified or retained a source handle.");

            // Alpha.27: all supported still formats, not RAW, videos or
            // animated/multipage images. No silent JPEG conversion.
            foreach (var suffix in new[] {
                ".jpg", ".jpeg", ".png", ".tif", ".tiff",
                ".bmp", ".gif", ".webp", ".heic", ".heif",
                ".avif", ".jxl" })
                if (!EditableImageFormats.Supports(Path.Combine(root, "still" + suffix)))
                    throw new Exception("Static still-image edit format missing: " + suffix);
            foreach (var suffix in new[] { ".arw", ".nef", ".cr3", ".mp4", ".mov" })
                if (EditableImageFormats.Supports(Path.Combine(root, "readonly" + suffix)))
                    throw new Exception("RAW/video must remain read-only: " + suffix);

            // Full-resolution preview and writer replay the SAME step kinds.
            // Each slider operation may be undone independently, even if the
            // final decoded source originated from a modern libvips codec.
            var toneSteps = new[] {
                new PhotoEditStep("denoise-luma", Amount: .65),
                new PhotoEditStep("denoise-chroma", Amount: .7),
                new PhotoEditStep("sharpen", Amount: .6, Radius: 2, Detail: .8),
                new PhotoEditStep("highlights", Amount: -.35),
                new PhotoEditStep("shadows", Amount: .35),
                new PhotoEditStep("contrast", Amount: .2),
                new PhotoEditStep("temperature", Amount: .2),
                new PhotoEditStep("tint", Amount: -.2),
                new PhotoEditStep("saturation", Amount: .2),
                new PhotoEditStep("auto-sharpen")
            };
            var edits = new PhotoEditSession(901, bitmap);
            foreach (var step in toneSteps) edits.Apply(step);
            if (edits.AppliedSteps.Count != toneSteps.Length ||
                !edits.CanUndo) throw new Exception("Advanced tools do not share Undo.");
            edits.Undo();
            if (edits.AppliedSteps.Count != toneSteps.Length - 1 || !edits.CanRedo)
                throw new Exception("Advanced editor Undo/Redo failed.");
            edits.Redo();
            var tonePreview = Task.Run(() => edits.Render())
                .GetAwaiter().GetResult();
            if (tonePreview.PixelWidth != 480 || tonePreview.PixelHeight != 320)
                throw new Exception("Advanced corrections changed pixel dimensions.");
            Console.WriteLine(
                "PASS: Alpha.27 sharpening/denoising/tone adjustments share preview, MTA and Undo history.");

            // Transparency must not be flattened or saved as JPEG. The format
            // is a real PNG on disk and is validated after the durable writer.
            var pngPath = Path.Combine(root, "alpha.png");
            var alphaPixels = new byte[64 * 48 * 4];
            for (var p = 0; p < alphaPixels.Length; p += 4)
            {
                alphaPixels[p] = 80;
                alphaPixels[p + 1] = 150;
                alphaPixels[p + 2] = 200;
                alphaPixels[p + 3] = (byte)((p / 4) % 64 < 32 ? 255 : 96);
            }
            var alphaBitmap = BitmapSource.Create(64, 48, 96, 96,
                PixelFormats.Bgra32, null, alphaPixels, 64 * 4);
            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(alphaBitmap));
            using (var pngOutput = File.Create(pngPath)) pngEncoder.Save(pngOutput);
            var pngBefore = File.ReadAllBytes(pngPath);
            var pngCopy = JpegCropWriter.GetAvailableCopyPath(pngPath);
            Task.Run(() => JpegCropWriter.SaveAsCopy(pngPath, pngCopy,
                [new PhotoEditStep("contrast", Amount: .15)],
                CancellationToken.None)).GetAwaiter().GetResult();
            if (!File.ReadAllBytes(pngPath).SequenceEqual(pngBefore))
                throw new Exception("PNG save-as-copy changed original bytes.");
            using (var pngInput = File.OpenRead(pngCopy))
            {
                var frame = BitmapDecoder.Create(pngInput, BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad).Frames.Single();
                var rgba = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                var resulting = new byte[64 * 48 * 4];
                rgba.CopyPixels(resulting, 64 * 4, 0);
                if (resulting[3] != 255 ||
                    resulting[(40 * 4) + 3] != 96)
                    throw new Exception("PNG alpha channel was lost in edit copy.");
            }
            Console.WriteLine("PASS: PNG edits preserve extension, transparency and original source bytes.");

            // An animation is one media item but NOT a still-photo edit
            // target. Never reduce a multi-frame GIF to a single image.
            var animatedPath = Path.Combine(root, "animated.gif");
            var gifEncoder = new GifBitmapEncoder();
            gifEncoder.Frames.Add(BitmapFrame.Create(bitmap));
            gifEncoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var gifOutput = File.Create(animatedPath))
                gifEncoder.Save(gifOutput);
            try
            {
                EditableImageFormats.ValidateStillImage(animatedPath);
                throw new Exception("Animated GIF was silently accepted for editing.");
            }
            catch (NotSupportedException) { }
            Console.WriteLine("PASS: Animated images are never flattened by editor.");


            // Alpha.23: "Save as copy" is a full-resolution durable JPEG
            // write. It must never alter the source, overwrite an existing
            // sibling, strip GPS/tags or leave any temp/sidecar files.
            var firstCopy = JpegCropWriter.GetAvailableCopyPath(path);
            if (!string.Equals(firstCopy,
                    Path.Combine(root, "croptest-Kopie.jpg"),
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("First copy has the wrong sibling filename.");
            var copySteps = new[] { new PhotoEditStep("crop", .1, .1, .5, .5) };
            Task.Run(() => JpegCropWriter.SaveAsCopy(path, firstCopy,
                copySteps, CancellationToken.None)).GetAwaiter().GetResult();
            if (!File.ReadAllBytes(path).SequenceEqual(original))
                throw new Exception("Save as copy modified the original bytes.");
            using (var copyInput = File.OpenRead(firstCopy))
            {
                var copyFrame = BitmapDecoder.Create(copyInput,
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
                if (copyFrame.PixelWidth != 240 ||
                    copyFrame.PixelHeight != 160)
                    throw new Exception("Save as copy did not apply the edit.");
            }
            var copyExif = ReadExif(exif, "-n", "-GPSLatitude",
                "-GPSLongitude", "-Keywords", firstCopy);
            if (!copyExif.Contains("53.5") || !copyExif.Contains("10.25") ||
                !copyExif.Contains("PCasaCropSmoke"))
                throw new Exception("Save as copy lost embedded GPS or IPTC tags.");
            var firstCopyBytes = File.ReadAllBytes(firstCopy);
            var secondCopy = JpegCropWriter.GetAvailableCopyPath(path);
            if (!string.Equals(secondCopy,
                    Path.Combine(root, "croptest-Kopie-2.jpg"),
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Existing copy was not numbered safely.");
            Task.Run(() => JpegCropWriter.SaveAsCopy(path, secondCopy,
                copySteps, CancellationToken.None)).GetAwaiter().GetResult();
            if (!File.ReadAllBytes(path).SequenceEqual(original) ||
                !File.ReadAllBytes(firstCopy).SequenceEqual(firstCopyBytes))
                throw new Exception("Second copy modified original or first copy.");
            try
            {
                Task.Run(() => JpegCropWriter.SaveAsCopy(path, firstCopy,
                    copySteps, CancellationToken.None)).GetAwaiter().GetResult();
                throw new Exception("Duplicate durable save overwrote a copy.");
            }
            catch (IOException) { }
            if (!File.ReadAllBytes(firstCopy).SequenceEqual(firstCopyBytes) ||
                Directory.GetFiles(root, ".pcasa-edit-*").Length != 0)
                throw new Exception("Duplicate copy save damaged a previous result or leaked temp files.");

            File.WriteAllBytes(raw, [1, 2, 3, 4]);
            try
            {
                JpegCropWriter.Save(raw, new Rect(0, 0, .5, .5),
                    CancellationToken.None);
                throw new Exception("RAW image write was not rejected.");
            }
            catch (NotSupportedException) { }
            if (File.ReadAllBytes(raw).Length != 4)
                throw new Exception("RAW source changed.");

            // Alpha.40: a real pixel write must preserve the Windows
            // creation timestamp but advance the modified timestamp.
            // Otherwise OneDrive and browse-cache versions can keep showing
            // stale pixels even after a successful edit and manual refresh.
            var creationBeforeEdit = File.GetCreationTimeUtc(path);
            var modifiedBeforeEdit = DateTime.UtcNow.AddHours(-3);
            File.SetLastWriteTimeUtc(path, modifiedBeforeEdit);
            // Exercise the real scheduler-worker apartment (MTA), not just
            // the WPF test's STA main thread.
            Task.Run(() => JpegCropWriter.Save(path,
                new Rect(.1, .1, .5, .5), CancellationToken.None))
                .GetAwaiter().GetResult();
            if (Math.Abs((File.GetCreationTimeUtc(path) -
                    creationBeforeEdit).TotalSeconds) > 2 ||
                File.GetLastWriteTimeUtc(path) <= modifiedBeforeEdit.AddMinutes(1))
                throw new Exception(
                    "Internal edit did not preserve creation and advance modification time.");

            using (var input = File.OpenRead(path))
            {
                var frame = BitmapDecoder.Create(input, BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad).Frames.Single();
                if (frame.PixelWidth != 240 || frame.PixelHeight != 160)
                    throw new Exception("Crop dimensions do not match requested pixels.");
            }
            var gps = ReadExif(exif, "-n", "-GPSLatitude", "-GPSLongitude",
                "-Keywords", path);
            if (!gps.Contains("53.5") || !gps.Contains("10.25") ||
                !gps.Contains("PCasaCropSmoke"))
                throw new Exception("JPEG crop lost GPS or keyword metadata: " + gps);

            var versions = new UndoHistoryService(UndoOptions.Load())
                .GetVersions(path);
            if (versions.Count < 1)
                throw new Exception("Central pre-save Undo version was not created.");
            if (!File.ReadAllBytes(versions[0].SnapshotPath).SequenceEqual(original))
                throw new Exception("Undo backup does not match the original bytes.");
            if (Directory.GetFiles(root, ".pcasa-edit-*").Length > 0)
                throw new Exception("Temporary crop files were not removed.");
            // Regression for the reported Windows file-lock sequence:
            // Crop -> restore -> crop the same path again, on MTA workers.
            var undo = new UndoHistoryService(UndoOptions.Load());
            Task.Run(() => undo.Restore(path, versions[0].Id,
                CancellationToken.None)).GetAwaiter().GetResult();
            using (var restoredInput = File.OpenRead(path))
            {
                var restoredFrame = BitmapDecoder.Create(restoredInput,
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
                if (restoredFrame.PixelWidth != 480 || restoredFrame.PixelHeight != 320)
                    throw new Exception("Undo did not restore original image dimensions.");
            }
            Task.Run(() => JpegCropWriter.Save(path,
                new Rect(.2, .2, .5, .5), CancellationToken.None))
                .GetAwaiter().GetResult();
            using (var croppedAgain = File.OpenRead(path))
            {
                var frame = BitmapDecoder.Create(croppedAgain,
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
                if (frame.PixelWidth != 240 || frame.PixelHeight != 160)
                    throw new Exception("Second crop after restore failed.");
            }
            if (!undo.HasRestorableVersion(path))
                throw new Exception("Verified restore availability lost after second crop.");
            // The same checksummed availability logic feeds the Edit menu,
            // thumbnail context command and recycling glyph. An archive
            // record alone is not sufficient when its bytes are corrupt.
            var isolatedOptions = new UndoOptions
            {
                DirectoryPath = Path.Combine(root, "verified-undo"),
                MaximumVersionsPerImage = 3,
                MaximumBytes = 1024L * 1024 * 1024
            };
            var isolated = new UndoHistoryService(isolatedOptions);
            var isolatedVersion = isolated.CaptureBeforeSave(path, CancellationToken.None);
            if (!isolated.HasRestorableVersion(path) ||
                !isolated.GetVerifiedRestorablePaths(CancellationToken.None).Contains(
                    Path.GetFullPath(path)))
                throw new Exception("Valid local Undo snapshot must be restorable.");
            File.WriteAllBytes(isolatedVersion.SnapshotPath, [1, 2, 3]);
            if (isolated.HasRestorableVersion(path) ||
                isolated.GetVerifiedRestorablePaths(CancellationToken.None).Contains(
                    Path.GetFullPath(path)))
                throw new Exception("Corrupt Undo snapshot must never show Restore.");
            File.Delete(isolatedVersion.SnapshotPath);
            if (isolated.HasRestorableVersion(path))
                throw new Exception("Missing Undo snapshot must never show Restore.");
            // Alpha.21: Crop and straighten are ONE unsaved, globally
            // reversible edit session. The MTA writer replays all accepted
            // steps in exactly one verified commit, preserving embedded GPS.
            BitmapSource editorSource;
            using (var source = File.OpenRead(path))
                editorSource = BitmapDecoder.Create(source,
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
            var session = new PhotoEditSession(1001, editorSource);
            if (session.Original is BitmapFrame || !session.Original.IsFrozen)
                throw new Exception("Editor source remains coupled to an STA decoder.");
            if (session.HasChanges || session.CanUndo || session.CanRedo)
                throw new Exception("New edit session is not initially clean.");
            session.Apply(new PhotoEditStep("crop", .1, .1, .8, .8));
            var cropSize = (session.Render().PixelWidth, session.Render().PixelHeight);
            session.Apply(new PhotoEditStep("rotate", Degrees: 90));
            var turned = session.Render();
            if (turned.PixelWidth != cropSize.Item2 ||
                turned.PixelHeight != cropSize.Item1 || !session.CanUndo)
                throw new Exception("Quarter-turn did not swap cropped image axes.");
            session.Undo();
            if (!session.CanRedo || session.Render().PixelWidth != cropSize.Item1)
                throw new Exception("Global undo did not revert rotated crop.");
            session.Redo();
            if (!session.CanUndo || session.CanRedo ||
                session.Render().PixelWidth != cropSize.Item2)
                throw new Exception("Global redo did not restore rotation.");
            session.Apply(new PhotoEditStep("rotate", Degrees: 2.5));
            if (session.CanRedo)
                throw new Exception("A new edit after undo/redo kept a stale redo branch.");
            var expected = session.Render();
            // Arbitrary angles must work on the real MTA worker, not just in
            // a preview. WPF TransformedBitmap rejects non-90-degree angles.
            var mtaPreview = Task.Run(() => PhotoEditSession.Render(
                session.Original, session.AppliedSteps)).GetAwaiter().GetResult();
            if (mtaPreview.PixelWidth != expected.PixelWidth ||
                mtaPreview.PixelHeight != expected.PixelHeight)
                throw new Exception("MTA straightening disagrees with UI geometry.");
            // White corners after small-angle straightening must stay white:
            // the auto-crop must not leave black/transparent triangles.
            var white = new byte[320 * 200 * 4];
            Array.Fill(white, (byte)255);
            var whiteSource = BitmapSource.Create(320, 200, 96, 96,
                PixelFormats.Bgra32, null, white, 320 * 4);
            // Freeze at the origin before the MTA test worker receives it.
            whiteSource.Freeze();
            var whiteTurn = Task.Run(() => PhotoEditSession.Render(
                whiteSource, [new PhotoEditStep("rotate", Degrees: 2.5)]))
                .GetAwaiter().GetResult();
            var corners = new byte[checked(whiteTurn.PixelWidth * whiteTurn.PixelHeight * 4)];
            whiteTurn.CopyPixels(corners, whiteTurn.PixelWidth * 4, 0);
            foreach (var (cx, cy) in new[]
            {
                (0, 0), (whiteTurn.PixelWidth - 1, 0),
                (0, whiteTurn.PixelHeight - 1),
                (whiteTurn.PixelWidth - 1, whiteTurn.PixelHeight - 1)
            })
            {
                var offset = (cy * whiteTurn.PixelWidth + cx) * 4;
                if (corners[offset] != 255 || corners[offset + 1] != 255 ||
                    corners[offset + 2] != 255 || corners[offset + 3] != 255)
                    throw new Exception("Straightening left a dark corner.");
            }
            static string PublicationHash(string file)
            {
                using var stream = File.OpenRead(file);
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            }
            var originalHash = PublicationHash(path);
            string? candidateHash = null;
            Task.Run(() => JpegCropWriter.Save(path, session.AppliedSteps,
                CancellationToken.None, candidate =>
                {
                    if (PublicationHash(path) != originalHash)
                        throw new Exception("Image changed before candidate was journalable.");
                    candidateHash = PublicationHash(candidate);
                })).GetAwaiter().GetResult();
            if (candidateHash is null || PublicationHash(path) != candidateHash)
                throw new Exception("Published image does not match the pre-publication fingerprint.");
            // Simulate process death after atomic replacement but before the
            // scheduler cursor was committed. The durable replay guard must
            // not call its publisher at all (null delegates make that fail).
            var windowType = typeof(PCasa.App.MainWindow);
            var fingerprintType = windowType.GetNestedType("WriteFingerprint",
                System.Reflection.BindingFlags.NonPublic)!;
            var publishReplayMethod = windowType.GetMethod("PublishDurableImage",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var fingerprint = Activator.CreateInstance(fingerprintType,
                new object?[] { originalHash, candidateHash })!;
            publishReplayMethod.Invoke(null, new object?[] { path, path, fingerprint, null, null,
                CancellationToken.None, null });
            if (PublicationHash(path) != candidateHash)
                throw new Exception("A recovered image edit modified its committed result.");
            Console.WriteLine("PASS: Replayed relative image edit recognizes the already published candidate.");
            using (var saved = File.OpenRead(path))
            {
                var result = BitmapDecoder.Create(saved, BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad).Frames.Single();
                if (result.PixelWidth != expected.PixelWidth ||
                    result.PixelHeight != expected.PixelHeight)
                    throw new Exception(
                        "Single-commit full-resolution edit differs from preview.");
            }
            var preserved = ReadExif(exif, "-n", "-GPSLatitude",
                "-GPSLongitude", "-Keywords", path);
            if (!preserved.Contains("53.5") || !preserved.Contains("10.25") ||
                !preserved.Contains("PCasaCropSmoke"))
                throw new Exception(
                    "Combined Crop/Rotate/straighten lost original metadata.");
            if (Directory.GetFiles(root, ".pcasa-edit-*").Length != 0)
                throw new Exception("Multi-step editor leaked a staged JPEG.");
            Console.WriteLine(
                "PASS: Global editor Undo/Redo, Crop+90°+straighten single P0 JPEG commit, embedded GPS preserved.");
            Console.WriteLine("PASS: Restore availability rejects corrupted and missing snapshots.");
            Console.WriteLine("PASS: Crop -> Restore -> Crop reuses same path without file lock.");
            Console.WriteLine("PASS: MTA JPEG crop, source RAW untouched, GPS/keywords preserved, byte-perfect central Undo.");
            return 0;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    // Synthetic fixture builder: change ONLY a known 19-character EXIF
    // ASCII timestamp with an identically sized string. Fail closed if
    // the source date appears more than once; never patch image pixels.
    private static void PatchSingleAscii(string path, string source, string replacement)
    {
        if (source.Length != replacement.Length)
            throw new Exception("Date fixture lengths differ.");
        var bytes = File.ReadAllBytes(path);
        var needle = Encoding.ASCII.GetBytes(source);
        var replacementBytes = Encoding.ASCII.GetBytes(replacement);
        var found = -1;
        for (var offset = 0; offset <= bytes.Length - needle.Length; offset++)
        {
            if (!bytes.AsSpan(offset, needle.Length).SequenceEqual(needle)) continue;
            if (found >= 0)
                throw new Exception("Scanner date fixture contains ambiguous text.");
            found = offset;
        }
        if (found < 0) throw new Exception("Scanner EXIF date fixture not found.");
        replacementBytes.CopyTo(bytes, found);
        File.WriteAllBytes(path, bytes);
    }

    private static string ReadExif(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new IOException("ExifTool not started.");
        var output = process.StandardOutput.ReadToEnd();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit(60000);
        if (process.ExitCode != 0) throw new IOException(errors);
        return output;
    }

    private static void RunExif(string exe, params string[] args)
        => _ = ReadExif(exe, args);
}

