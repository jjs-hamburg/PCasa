Warning: truncated output (original token count: 112742)
Total output lines: 6978

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PCasa.App;
using PCasa.App.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class Program
{
    private static void VerifyAlpha250RenameAndAngleRules()
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
        var angle=typeof(MainWindow).GetMethod("StraightenAngleFromSlider",flags)!;
        var slider=typeof(MainWindow).GetMethod("StraightenSliderFromAngle",flags)!;
        foreach(double value in new[]{-45d,-31.5,-5d,0d,5d,31.5,45d})
        {
            double degrees=(double)angle.Invoke(null,[value,true])!;
            double roundtrip=(double)slider.Invoke(null,[degrees,true])!;
            if(Math.Abs(value-roundtrip)>1e-9)throw new Exception("Wide angle round-trip failed.");
        }
        if((double)angle.Invoke(null,[31.5,true])! != 10 ||
           (double)angle.Invoke(null,[-31.5,true])! != -10 ||
           (double)angle.Invoke(null,[5d,false])! != 5)
            throw new Exception("Fine center or ordinary range changed.");
        var person=typeof(MainWindow).GetMethod("FormatRenamePersonTags",flags)!;
        var tags=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"Christina","Jens-Jürgen"};
        if((string)person.Invoke(null,["Jens-Jürgen\nLandscape\nChristina\nJens-Jürgen",tags])!="Christina-Jens-Jürgen" ||
           (string)person.Invoke(null,["Landscape",tags])!="")
            throw new Exception("Person rename tokens must use exact classified tags, sorted and unique.");
    }

    private static void VerifyConditionalInfoRenameNumbers()
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
        var assign=typeof(MainWindow).GetMethod("ConditionalInfoRenameNumbers",flags)!;
        var names=new Dictionary<string,string>{{"a","Anna"},{"b","Christina"},{"c","anna"},{"d","Jens-Jürgen"},{"e","Jens-Jürgen"}};
        var numbers=(Dictionary<string,int?>)assign.Invoke(null,[names,7])!;
        if(numbers["a"]!=7||numbers["c"]!=8||numbers["b"] is not null||numbers["d"]!=7||numbers["e"]!=8)
            throw new Exception("Conditional numbering did not restart per case-insensitive name group or numbered a singleton.");
        var mask=typeof(MainWindow).GetMethod("InfoRenameMask",flags)!;
        string Mask(string pattern,bool enabled,bool included)=>(string)mask.Invoke(null,[pattern,enabled,included])!;
        if(Mask("{Personen}-{Nummer}",true,false)!="{Personen}"||
           Mask("{Personen}-",true,false)!="{Personen}"||
           Mask("{Personen}-{Nummer}-{Datum}",true,false)!="{Personen}-{Datum}"||
           Mask("{Personen}-",true,true)!="{Personen}-{Nummer}"||
           Mask("{Originalname}",false,false)!="{Originalname}")
            throw new Exception("Conditional numbering changed explicit separators or left orphan separators.");
    }

    private static void VerifyDevelopmentBadgeProjection()
    {
        BrowseThumbnailIndexEntry Row(long id,string filename) =>
            new(id,30,192,"test.pack",id*100,100,64,64,FileName:filename,HasGps:true);
        var original=Row(10,"original.jpg");
        var png=Row(11,"original.png");
        var unrelated=Row(12,"unrelated.jpg");
        var raw=Row(13,"original.arw") with {IsRaw=true};
        var rows=new[]{original,png,unrelated,raw};
        // These status receipts can have missing pixels or belong to an old
        // tier. No pack location, dimensions, GPS or other field may change.
        var changes=new Dictionary<long,BrowseThumbnailIndexEntry>{
            [10]=original with {Tier=384,PackFile="",ByteLength=0,PixelWidth=1,HasGps=false,IsRawDeveloped=true},
            [11]=png with {IsRawDeveloped=true,IsPanoramaSource=true},
            [13]=raw with {IsRawDeveloped=true}};
        var patched=ThumbnailRefreshProjection.ReplaceDerivations(rows,changes);
        if(!patched.SequenceEqual(new[]{original with {IsRawDeveloped=true},
            png with {IsRawDeveloped=true,IsPanoramaSource=true},unrelated,raw with {IsRawDeveloped=true}})||
            !ReferenceEquals(patched[2],unrelated)||
            !ReferenceEquals(ThumbnailRefreshProjection.ReplaceDerivations(patched,changes),patched))
            throw new Exception("Derivation status lost a pair, changed pixels, or replaced an unrelated image.");
        var cleared=ThumbnailRefreshProjection.ReplaceDerivations(patched,
            new Dictionary<long,BrowseThumbnailIndexEntry>{{10,original}});
        if(cleared[0].IsRawDeveloped||!cleared[1].IsRawDeveloped)
            throw new Exception("Removing one relationship changed another pair.");
        using var cache=new BrowseThumbnailPageCache();
        cache.SetIndex(rows);
        var bitmap=BitmapSource.Create(1,1,96,96,PixelFormats.Bgr32,null,new byte[]{10,20,30,0},4);
        bitmap.Freeze();
        cache.ShowEditedImage(original.ImageId,bitmap);
        if(!cache.TryGet(0,out var before)||before is null)
            throw new Exception("Test setup has no live preview.");
        cache.ApplyDerivationProjection(rows,patched,changes);
        if(!cache.TryGet(0,out var after)||!ReferenceEquals(before,after))
            throw new Exception("A metadata-only badge update evicted the existing preview.");

        var renderer=typeof(ThumbnailStatusIconOverlay).Assembly.GetType("PCasa.App.Controls.ThumbnailStatusIconRenderer")!;
        var draw=renderer.GetMethod("Draw",System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Static)!;
        bool Green(Drawing drawing)
            => drawing is GeometryDrawing geometry&&geometry.Brush is SolidColorBrush brush&&brush.Color==Color.FromRgb(37,139,57)
                ||drawing is DrawingGroup group&&group.Children.Any(Green);
        bool RendersGreen(bool isRaw,bool psd,bool developed)
        {
            var visual=new DrawingVisual();
            using(var dc=visual.RenderOpen())
                draw.Invoke(null,new object[]{dc,new Rect(0,0,100,100),false,false,isRaw,1d,false,psd,false,developed,false,false});
            return Green(visual.Drawing);
        }
        if(!RendersGreen(true,false,true)||RendersGreen(true,false,false)||
            RendersGreen(false,false,true)||RendersGreen(false,true,true))
            throw new Exception("Only linked RAW originals may receive a green format badge.");
        var filmstrip=new MainWindow.GpsFilmstripEntry{Id=raw.ImageId,Name="caption"};
        filmstrip.UpdateStatus(patched[3]);
        if(!filmstrip.RawDeveloped||!filmstrip.IsRaw)
            throw new Exception("GPS filmstrip did not reuse the RAW development status.");
        filmstrip.UpdateStatus(patched[0],showDeveloped:false);
        if(filmstrip.RawDeveloped)throw new Exception("Show-developed option failed.");
    }

    private static void VerifyDuplicateRules()
    {
        var exit=typeof(MainWindow).GetMethod("ShouldExitResolvedDuplicateFilter",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        bool Exits(bool duplicate,int deleted,int errors,bool same,bool active,bool published,int remaining)
            => (bool)exit.Invoke(null,[duplicate,deleted,errors,same,active,published,remaining])!;
        if(!Exits(true,1,0,true,true,true,0) ||
            Exits(true,2,0,true,true,true,1) || Exits(true,0,0,true,true,true,0) ||
            Exits(true,1,1,true,true,true,0) || Exits(true,1,0,false,true,true,0) ||
            Exits(true,1,0,true,true,false,0) || Exits(false,1,0,true,true,true,0))
            throw new Exception("Duplicate cleanup must close only its successfully resolved search.");
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.Services.DuplicateGallery")!;
        var hash=type.GetMethod("PixelFingerprint",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        string Digest(byte[] bytes,bool png,double dpi)
        {
            var source=BitmapSource.Create(2,2,dpi,dpi,PixelFormats.Bgr24,null,bytes,6);
            BitmapEncoder encoder=png?new PngBitmapEncoder():new BmpBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream=new MemoryStream();
            encoder.Save(stream);stream.Position=0;
            return (string)hash.Invoke(null,new object[]{stream,CancellationToken.None})!;
        }
        byte[] rgb=[1,2,3,4,5,6,7,8,9,10,11,12];
        var first=Digest(rgb,true,96);
        if(first!=Digest(rgb,true,144)||first!=Digest(rgb,false,96))
            throw new Exception("Pixel identity depended on container or resolution metadata.");
        var changed=(byte[])rgb.Clone();changed[4]++;
        if(first==Digest(changed,true,96))
            throw new Exception("Different full-resolution pixels were classified as identical.");

        BrowseThumbnailIndexEntry Entry(long id,long folder,long bytes)=>
            new(id,folder,384,"",0,0,10,10,FileName:"photo.jpg",FileSize:bytes);
        var groups=new List<BrowseThumbnailIndexEntry>[]
        {
            new(){Entry(1,10,100),Entry(2,20,110),Entry(3,30,120)},
            new(){Entry(4,10,30)},new(){Entry(5,10,50),Entry(6,20,50)}
        };
        var result=type.GetMethod("Group",System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{groups,2})!;
        var entries=(IReadOnlyList<BrowseThumbnailIndexEntry>)result.GetType().GetProperty("Entries")!.GetValue(result)!;
        if(entries.Count!=5||entries.Take(3).Any(x=>x.DuplicateGroupId!=1)||
            entries.Skip(3).Any(x=>x.DuplicateGroupId!=5)||
            (long)result.GetType().GetProperty("ReclaimableBytes")!.GetValue(result)!=260)
            throw new Exception("Duplicate grouping or conservative storage total is incorrect.");
        var cross=type.GetMethod("CrossDirectories",System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{result,new HashSet<long>{10},new HashSet<long>{30}})!;
        var crossEntries=(IReadOnlyList<BrowseThumbnailIndexEntry>)cross.GetType().GetProperty("Entries")!.GetValue(cross)!;
        if(crossEntries.Count!=2||crossEntries.Any(x=>x.DuplicateGroupId!=1||x.PhotoFolderId==20))
            throw new Exception("Cross-directory search retained an unrelated duplicate group.");
        // Known whole-source hashes can be grouped without opening even one
        // original; these deliberately nonexistent paths prove that contract.
        using var db=new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        db.Open();
        using(var setup=db.CreateCommand())
        {
            setup.CommandText="""
                CREATE TABLE images(id INTEGER PRIMARY KEY,photo_folder_id INTEGER,local_path TEXT,
                    file_size INTEGER,modified_utc_ticks INTEGER,content_sha256 BLOB,import_error TEXT);
                CREATE TABLE metadata_hash_verification(image_id INTEGER PRIMARY KEY);
                """;
            setup.ExecuteNonQuery();
        }
        var candidates=groups.SelectMany(x=>x).Concat(new[]{Entry(7,10,50),Entry(8,10,50)}).ToArray();
        foreach(var entry in candidates)
        {
            using var insert=db.CreateCommand();
            insert.CommandText="INSERT INTO images VALUES($id,$folder,$path,$size,$ticks,$hash,NULL)";
            insert.Parameters.AddWithValue("$id",entry.ImageId);
            insert.Parameters.AddWithValue("$folder",entry.PhotoFolderId);
            insert.Parameters.AddWithValue("$path",@"Z:\nonexistent\photo.jpg");
            insert.Parameters.AddWithValue("$size",entry.FileSize);
            insert.Parameters.AddWithValue("$ticks",entry.ModifiedUtcTicks);
            insert.Parameters.AddWithValue("$hash",entry.ImageId==7?(object)DBNull.Value:
                Enumerable.Repeat((byte)(entry.ImageId<=3?1:entry.ImageId==4?2:3),32).ToArray());
            insert.ExecuteNonQuery();
        }
        using(var pending=db.CreateCommand())
        {
            pending.CommandText="INSERT INTO metadata_hash_verification VALUES(8)";
            pending.ExecuteNonQuery();
        }
        var exactMethod=type.GetMethod("ReadExact",System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static)!;
        object Exact(IReadOnlyList<BrowseThumbnailIndexEntry> scope)=>
            exactMethod.Invoke(null,new object[]{db,scope,CancellationToken.None})!;
        var exact=Exact(candidates);
        if((int)exact.GetType().GetProperty("Groups")!.GetValue(exact)!=2||
           (int)exact.GetType().GetProperty("Unverified")!.GetValue(exact)!=2)
            throw new Exception("Byte-identical catalog hashes depended on inaccessible originals or trusted unverified revisions.");
        var limited=Exact(candidates.Where(x=>x.PhotoFolderId==10).ToArray());
        if((int)limited.GetType().GetProperty("Groups")!.GetValue(limited)!=0)
            throw new Exception("Exact SQL search included images outside the requested scope.");
        var overlapping=new List<BrowseThumbnailIndexEntry>[]
        {
            new(){Entry(1,10,100),Entry(2,20,110)},new(){Entry(2,20,110),Entry(3,30,120)}
        };
        var union=type.GetMethod("Group",System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static)!.Invoke(null,new object[]{overlapping,0})!;
        if((int)union.GetType().GetProperty("Groups")!.GetValue(union)!=1||
           ((IReadOnlyList<BrowseThumbnailIndexEntry>)union.GetType().GetProperty("Entries")!.GetValue(union)!).Count!=3)
            throw new Exception("Overlapping exact/pixel groups repeated images.");
        var retain=type.GetMethod("RetainVerifiedResults",System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static)!;
        var current=new[]{Entry(1,10,100),Entry(2,20,110),Entry(3,30,120) with {ModifiedUtcTicks=99},
            Entry(5,10,50),Entry(7,20,50),Entry(8,30,50)};
        var retained=retain.Invoke(null,new object?[]{entries,current,2,null,CancellationToken.None})!;
        var retainedEntries=(IReadOnlyList<BrowseThumbnailIndexEntry>)retained.GetType().GetProperty("Entries")!.GetValue(retained)!;
        if(!retainedEntries.Select(e=>e.ImageId).Order().SequenceEqual(new long[]{1,2}))
            throw new Exception("Background reconciliation invented duplicate matches or preserved unverified revisions.");
        Console.WriteLine("PASS: Background duplicate reconciliation only retains still-valid confirmed groups.");
        var sequence=PhotoSequence.Create(entries,new HashSet<long>{20,30},1,PhotoSequenceScope.CurrentFolder);
        if(sequence.Count!=3||sequence.At(1).ImageId!=2)
            throw new Exception("A duplicate group was split by folder or collapsed tree state.");
        // The layout keeps every copy addressable, but each group owns only
        // one preview; two groups fit side-by-side on a wide gallery.
        var surface=new BrowseGallerySurface();
        var binding=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
        typeof(BrowseGallerySurface).GetField("_index",binding)!.SetValue(surface,entries.Select(e=>e with
            {DuplicateDetail=@"C:\\photos\\a very long directory\\another directory\\photo.jpg"}).ToArray());
        typeof(BrowseGallerySurface).GetMethod("BuildLayout",binding)!.Invoke(surface,new object[]{1600d});
        var sections=(System.Collections.IList)typeof(BrowseGallerySurface).GetField("_sections",binding)!.GetValue(surface)!;
        if(sections.Count!=1)throw new Exception("Duplicate cards wasted an entire row per group.");
        var cards=(System.Collections.IList)sections[0]!.GetType().GetProperty("Cards")!.GetValue(sections[0])!;
        if(cards.Count!=2)throw new Exception("Duplicate groups did not produce exactly one card each.");
        var card=cards[0]!;var cardType=card.GetType();
        var offsets=(double[])cardType.GetProperty("Offsets")!.GetValue(card)!;
        if(offsets.Length!=4||offsets[2]<=offsets[1])throw new Exception("Copy list lost a file.");
        // Keep selection is independent of ordinary gallery selection.
        // Preview splitter commits GridLength before the next arrange.
        var column = new ColumnDefinition { Width = new GridLength(317) };
        var committedWidth=typeof(MainWindow).GetMethod("CommittedSidebarWidth",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        if ((double)committedWidth.Invoke(null,new object[]{column,170d})! != 317)
            throw new Exception("Sidebar persisted a stale layout measurement.");
        var keeps = new DuplicateKeepSelection();
        var versions = new[]
        {
            Entry(1,10,100) with { DuplicateGroupId=1, FileName="a.jpg", DuplicateDetail=@"C:\a.jpg" },
            Entry(2,20,110) with { DuplicateGroupId=1, FileName="a - Kopie.jpg", DuplicateDetail=@"D:\a - Kopie.jpg" },
            Entry(3,30,120) with { DuplicateGroupId=1, FileName="a (2).jpg", DuplicateDetail=@"D:\a (2).jpg" },
            Entry(5,10,50) with { DuplicateGroupId=5, FileName="b.jpg", DuplicateDetail=@"C:\b.jpg" },
            Entry(6,20,50) with { DuplicateGroupId=5, FileName="c.jpg", DuplicateDetail=@"D:\c.jpg" }
        };
        keeps.Publish(versions);
        if(keeps.Plan().Length!=0) throw new Exception("Unmarked groups must never delete files.");
        if(!keeps.Directories().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(
            new[]{@"C:\",@"D:\"}))
            throw new Exception("Duplicate folder list omitted a source directory.");
        keeps.SelectDirectories(new[]{@"D:\"});
        if(!keeps.Kept.SetEquals(new long[]{2,3,6}) ||
            !keeps.Plan().Select(x=>x.Target.ImageId).ToHashSet().SetEquals(new long[]{1,5}))
            throw new Exception("Folder preset did not keep every selected folder version.");
        keeps.Clear();
        keeps.Toggle(2);
        keeps.SelectDirectories(new[]{@"C:\"});
        if(!keeps.Kept.SetEquals(new long[]{2,5}))
            throw new Exception("Folder preset overwrote a manually reviewed group.");
        keeps.Clear();
        keeps.Toggle(2); keeps.Toggle(3);
        keeps.SelectShortestNames();
        if(!keeps.Kept.SetEquals(new long[]{2,3}) ||
            keeps.Plan().Select(x=>x.Target.ImageId).Single()!=1)
            throw new Exception("Manual marks or equal-length names were overwritten.");
        keeps.Clear(); keeps.SelectShortestNames();
        if(!keeps.Kept.SetEquals(new long[]{1}) ||
            !keeps.Plan().Select(x=>x.Target.ImageId).ToHashSet().SetEquals(new long[]{2,3}))
            throw new Exception("Unique shortest filename was not selected.");
        keeps.Publish(versions.Where(x=>x.ImageId!=2).ToArray());
        if(!keeps.Kept.Contains(1)||keeps.Plan().Single().Target.ImageId!=3)
            throw new Exception("Resolved member must not erase the remaining marks.");
        keeps.Publish(versions.Select(x=>x.ImageId==3?x with{ModifiedUtcTicks=99}:x).ToArray());
        if(keeps.Plan().Length!=0||keeps.Kept.Count!=0)
            throw new Exception("New or revised duplicate membership retained unsafe deletion marks.");
        keeps.Toggle(5);keeps.Toggle(6);
        if(keeps.Plan().Length!=0)throw new Exception("Keeping all versions must never delete a file.");
        keeps.Clear();
        keeps.ToggleDeleteAll(1);
        if(keeps.Plan().Length!=3||keeps.Plan().Any(x=>x.Survivor is not null||x.Target.DuplicateGroupId!=1))
            throw new Exception("Explicit delete-all did not include exactly its own group.");
        keeps.ToggleDeleteAll(1);
        if(keeps.Plan().Length!=0)throw new Exception("Canceling delete-all retained deletion marks.");
        keeps.Toggle(1);keeps.Toggle(1);
        if(keeps.Plan().Length!=0)throw new Exception("Deselecting the last survivor must not implicitly delete every version.");
        keeps.ToggleDeleteAll(1);
        keeps.Publish(versions.Select(x=>x.ImageId==3?x with{ModifiedUtcTicks=100}:x).ToArray());
        if(keeps.Plan().Length!=0)throw new Exception("Changed group retained explicit delete-all authorization.");
        var nameMethod=type.GetMethod("ReadNames",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        var nameResult=nameMethod.Invoke(null,new object[]{db,candidates,CancellationToken.None})!;
        var nameEntries=(IReadOnlyList<BrowseThumbnailIndexEntry>)nameResult.GetType().GetProperty("Entries")!.GetValue(nameResult)!;
        if(nameEntries.Count!=candidates.Length||nameEntries.Any(x=>!x.DuplicateShowVersions)||
            (int)nameResult.GetType().GetProperty("Groups")!.GetValue(nameResult)!=1)
            throw new Exception("Name-only search did not group equal names without file access.");
        var oneFolder=nameMethod.Invoke(null,new object[]{db,candidates.Where(e=>e.PhotoFolderId==10).ToArray(),CancellationToken.None})!;
        if((int)oneFolder.GetType().GetProperty("Groups")!.GetValue(oneFolder)!=0)
            throw new Exception("Name-only search returned a same-folder group.");
        typeof(BrowseGallerySurface).GetField("_index",binding)!.SetValue(surface,entries.Select(e=>e with
            {DuplicateShowVersions=true,DuplicateDetail=@"C:\photos\photo.jpg"}).ToArray());
        typeof(BrowseGallerySurface).GetMethod("BuildLayout",binding)!.Invoke(surface,new object[]{1600d});
        sections=(System.Collections.IList)typeof(BrowseGallerySurface).GetField("_sections",binding)!.GetValue(surface)!;
        cards=(System.Collections.IList)sections[0]!.GetType().GetProperty("Cards")!.GetValue(sections[0])!;
        var cells=(Rect[])cards[0]!.GetType().GetProperty("Versions")!.GetValue(cards[0])!;
        if(cells.Length!=3||cells[0].Y!=cells[1].Y||cells[0].X==cells[1].X)
            throw new Exception("Name/pixel versions did not get individual side-by-side previews.");
        Console.WriteLine("PASS: Full-resolution exact pixels, grouped copies, compact cards, savings, navigation and guarded keep selection.");
    }

    private static void VerifyCaptureTransferRules()
    {
        var match=typeof(MainWindow).GetMethod("MatchCaptureTransferNames",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        (long Source,long Target)[] Match((long,string)[] source,(long,string)[] target,bool pre,bool suf)
            =>((long,long)[])match.Invoke(null,new object[]{source,target,pre,suf})!;
        (long,string)[] originals=[(1,"DSC001.ARW"),(2,"DSC002.jpg"),(3,"DSC003.tif"),(4,"DSC004.jpg")];
        (long,string)[] outputs=[(11,"edited_DSC001.jpeg"),(12,"DSC002-topaz.png"),(13,"new_DSC003-a.jpg"),(14,"dsc004.PNG")];
        if(!Match(originals,outputs,true,true).SequenceEqual(new (long,long)[]{(1,11),(2,12),(3,13),(4,14)})||
            !Match(originals,outputs,true,false).SequenceEqual(new (long,long)[]{(1,11),(4,14)})||
            !Match(originals,outputs,false,true).SequenceEqual(new (long,long)[]{(2,12),(4,14)})||
            !Match(originals,outputs,false,false).SequenceEqual(new (long,long)[]{(4,14)}))
            throw new Exception("Capture transfer ignored independent prefix/suffix options or extension-independent matching.");
        if(Match([(1,"DSC001.jpg"),(2,"DSC001.arw")],[(3,"processed_DSC001.jpg")],true,true).Length!=0||
           Match([(1,"DSC001.jpg")],[(2,"DSC001-a.jpg"),(3,"DSC001-b.jpg")],true,true).Length!=0||
           Match([(1,"DSC001.jpg"),(2,"DSC00.jpg")],[(3,"xDSC001y.jpg")],true,true).Length!=0||
           !Match([(1,"DSC001.jpg")],[(2,"DSC001.png"),(3,"DSC001-b.jpg")],true,true).SequenceEqual(new (long,long)[]{(1,2)})||
           Match([(1,"DSC001.jpg")],[(2,"DSC001.png"),(3,"DSC001.tif"),(4,"DSC001-b.jpg")],true,true).Length!=0)
            throw new Exception("Capture transfer guessed an ambiguous source or target or failed exact precedence.");
        var defaultSource=typeof(MainWindow).GetMethod("CaptureTransferDefaultSource",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        PhotoFolderSummary[] folders=[new(1,1,@"S:\Photos", @"S:\Photos","Photos",1),
            new(2,1,@"S:\Photos\Edited", @"S:\Photos\Edited","Edited",1)];
        if(!Equals(defaultSource.Invoke(null,[folders,2L]),folders[1].LocalPath)||
            defaultSource.Invoke(null,[folders,99L]) is not null||
            defaultSource.Invoke(null,[folders,null]) is not null)
            throw new Exception("Capture transfer did not use the exact current catalog folder.");
        var createPicker=typeof(MainWindow).GetMethod("CaptureTransferFolderPicker",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        foreach(var folder in folders)
        {
            var picker=(Microsoft.Win32.OpenFolderDialog)createPicker.Invoke(null,[folder.LocalPath])!;
            if(picker.InitialDirectory!=folder.LocalPath)
                throw new Exception("Capture transfer picker did not start in the supplied source folder.");
        }
        Console.WriteLine("PASS: Capture transfer exact matches, independent affixes, conservative pairing and folder defaults.");
    }

    private static void VerifyInfoBatchRules()
    {
        var transform=typeof(MainWindow).GetMethod("TransformInfoDate",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        DateTime Apply(DateTime original,int mode,int?[] parts)=>
            (DateTime)transform.Invoke(null,new object[]{original,mode,parts})!;
        var source=new DateTime(2020,5,14,17,26,38);
        if(Apply(source,0,[null,null,2024,null,null,null])!=new DateTime(2024,5,14,17,26,38)
            ||Apply(source,0,[2,6,2025,null,null,null])!=new DateTime(2025,6,2,17,26,38)
            ||Apply(source,1,[1,null,null,-2,10,null])!=source.AddDays(1).AddHours(-2).AddMinutes(10))
            throw new Exception("Batch date components altered an unselected value.");
        try
        {
            Apply(new DateTime(2020,2,29),0,[null,null,2021,null,null,null]);
            throw new Exception("Invalid leap date was silently adjusted.");
        }
        catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is ArgumentOutOfRangeException){}
        var parser=typeof(MainWindow).GetMethod("ParseInfoDateParts",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        int?[] Parse(string date,string time,int mode)=>
            (int?[])parser.Invoke(null,new object[]{date,time,mode})!;
        if(!Parse("2024","",0).SequenceEqual(new int?[]{null,null,2024,null,null,null})||
           !Parse("05.1977","",0).SequenceEqual(new int?[]{null,5,1977,null,null,null})||
           !Parse("24.11.","14:30",0).SequenceEqual(new int?[]{24,11,null,14,30,null})||
           !Parse("+1..","-2:10",1).SequenceEqual(new int?[]{1,null,null,-2,10,null}))
            throw new Exception("Partial date/time input lost or invented components.");
        var photoTransform=typeof(MainWindow).GetMethod("TransformPhotoDate",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        string Photo(string? before,string date,string time="")=>
            (string)photoTransform.Invoke(null,new object?[]{before,0,Parse(date,time,0)})!;
        if(Photo(null,"1977")!="1977"||Photo(null,"05.1977")!="1977:05"||
           Photo(null,"15.05.1977")!="1977:05:15"||
           Photo("1977","05.1977")!="1977:05"||
           Photo("2020:05:14 17:26:38","1977")!="1977"||
           Photo("2020:05:14 17:26:38","05.1977")!="1977:05"||
           Photo("2020:05:14 17:26:38","15.05.1977")!="1977:05:15"||
           Photo("2020:05:14 17:26:38",".11.")!="2020:11:14 17:26:38")
            throw new Exception("Capture date precision was lost or invented.");
        var formatToken=typeof(MainWindow).GetMethod("FormatRenameDateToken",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        string Token(string value,bool clock)=>(string)formatToken.Invoke(null,new object[]{value,clock})!;
        if(Token("1977",false)!="1977"||Token("1977:05",false)!="197705"||
           Token("2020:05:14 17:26:38",true)!="172638")
            throw new Exception("Rename date tokens lost the chosen date precision.");
        try{Token("1977",true);throw new Exception("Unknown clock was invented.");}
        catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is FormatException){}
        var casing=typeof(MainWindow).GetMethod("ApplyInfoNameCase",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        string Case(string name,int mode)=>(string)casing.Invoke(null,new object[]{name,mode})!;
        if(Case("aBc_ÜbER-2026 test",0)!="aBc_ÜbER-2026 test"||
           Case("aBc_ÜbER-2026 test",1)!="ABC_ÜBER-2026 TEST"||
           Case("aBc_ÜbER-2026 test",2)!="abc_über-2026 test"||
           Case("aBc_ÜbER-2026 test",3)!="Abc_Über-2026 Test")
            throw new Exception("Batch filename casing did not preserve separators or apply word initials.");
        if(new PhotoViewerSettings().WheelNavigates)
            throw new Exception("Existing mouse wheel zoom default was changed.");
        Console.WriteLine("PASS: Batch component preservation, relative shift, invalid dates and wheel default.");
    }
    private static void VerifyProgramPickerStart()
    {
        var resolve=typeof(MainWindow).Assembly.GetType("PCasa.App.ExternalEditorsWindow")!
            .GetMethod("ProgramPickerStart",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        var folder=Path.Combine(Path.GetTempPath(),"pcasa-picker-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path=Path.Combine(folder,"editor.exe");
            File.WriteAllBytes(path,new byte[]{0});
            (string Directory,string FileName) Start(string value)
                =>((string Directory,string FileName))resolve.Invoke(null,new object[]{value})!;
            var configured=Start(path);
            if(configured.Directory!=folder||configured.FileName!="editor.exe")
                throw new Exception("External program picker ignored the configured executable.");
            var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var fallback=Start("");
            if(fallback.Directory!=programFiles||fallback.FileName.Length!=0)
                throw new Exception("Unconfigured editor did not start in Program Files.");
            foreach(var value in new[]{Path.Combine(folder,"missing.exe"),
                Path.Combine(folder,"old-version","editor.exe")})
            {
                var existingParent=Start(value);
                if(existingParent.Directory!=folder||existingParent.FileName.Length!=0)
                    throw new Exception("Missing editor did not start in its nearest existing parent.");
            }
        }
        finally{Directory.Delete(folder,true);}
        Console.WriteLine("PASS: external program picker starts at its configured executable, existing parent or Program Files.");
    }

    private static void VerifyDeletionApproval(Application app, MainWindow owner)
    {
        // This runs only in the isolated CI smoke executable. A stuck modal
        // dispatcher must fail the test, not leave the release gate waiting.
        using var watchdog=new System.Threading.Timer(_=>
            Environment.FailFast("Deletion confirmation smoke test exceeded 90 seconds."),
            null,TimeSpan.FromSeconds(90),System.Threading.Timeout.InfiniteTimeSpan);
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|
            System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.Instance;
        var type=typeof(ConfirmedDeletion);
        var request=typeof(PcasaDialog).GetMethod("RequestDeletion",flags)!;
        var consume=type.GetMethod("Consume",flags)!;
        const string key="gallery:delete:window-smoke";
        const string kind="gallery-delete-v1";
        const string payload="[]";
        const string title="PCasa deletion confirmation test";
        IEnumerable<Button> Buttons(DependencyObject node)
        {
            if(node is Button b){yield return b;yield break;}
            foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                foreach(var button in Buttons(child))yield return button;
        }
        object? Confirm(bool approve)
        {
            Exception? failure=null;
            // Wait for this specific modal window to be visible instead of
            // assuming a single queued callback runs after it has loaded.
            var driver=new DispatcherTimer(DispatcherPriority.Background,app.Dispatcher)
                {Interval=TimeSpan.FromMilliseconds(20)};
            driver.Tick+=(_,_) =>
            {
                var dialog=app.Windows.OfType<Window>().FirstOrDefault(w=>
                    w.Title==title&&ReferenceEquals(w.Owner,owner)&&w.IsVisible);
                if(dialog is null)return;
                driver.Stop();
                try
                {
                    var choices=Buttons(dialog).ToArray();
                    var cancel=choices.Single(b=>b.IsCancel);
                    var yes=choices.Single(b=>!b.IsCancel);
                    if(!cancel.IsDefault||yes.IsDefault)
                        throw new Exception("Deletion default is not cancellation.");
                    // A routed Click without an affirmative input is not consent.
                    yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(!dialog.IsVisible)throw new Exception("Unarmed Click approved deletion.");
                    if(approve)
                    {
                        // Exercise the real two-event affirmative mouse route.
                        yes.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                            System.Windows.Input.Mouse.PrimaryDevice,0,System.Windows.Input.MouseButton.Left)
                            {RoutedEvent=UIElement.PreviewMouseLeftButtonDownEvent});
                        yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if(dialog.IsVisible)throw new Exception("Explicit input did not approve deletion.");
                    }
                    else cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch(Exception ex){failure=ex;}
                finally{if(dialog.IsVisible)dialog.Close();}
            };
            driver.Start();
            try
            {
                var approval=request.Invoke(null,[owner,key,kind,payload,"Delete fixture?",title,"Test"]);
                if(failure is not null)throw failure;
                if(driver.IsEnabled)throw new Exception("Deletion fixture did not display its modal dialog.");
                return approval;
            }
            finally{driver.Stop();}
        }
        Console.WriteLine("CHECK: Deletion modal cancellation and explicit approval.");
        if(Confirm(false) is not null)throw new Exception("Cancellation issued deletion authorization.");
        var approval=Confirm(true)??throw new Exception("Deliberately confirmed deletion did not issue authorization.");
        bool Consume(string k,string t,string p)=>(bool)consume.Invoke(approval,[k,t,p])!;
        if(Consume(key,kind,"[{}]")||Consume(key+"-other",kind,payload)||
            Consume(key,"folder-filesystem-delete-v1",payload)||
            !Consume(key,kind,payload)||Consume(key,kind,payload))
            throw new Exception("Deletion authorization was not single-use and bound to the exact recipe.");
        void Rejected(Func<Task<Task>> action)
        {
            var admission=action();
            Until(owner,()=>admission.IsCompleted,"Unconfirmed deletion admission did not finish.");
            try{admission.GetAwaiter().GetResult();}
            catch(InvalidOperationException ex) when(ex.Message.Contains("requires its own confirmed dialog",StringComparison.Ordinal)){return;}
            throw new Exception("Unconfirmed durable delete was admitted.");
        }
        var sandbox=Path.Combine(Path.GetTempPath(),"pcasa-delete-approval-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        var scheduler=new PCasaScheduler();
        try
        {
            var database=new PCasa.App.Data.LocalDatabase(Path.Combine(sandbox,"test.db"));
            database.Initialize();
            scheduler.EnableDurablePackages(database);
            int executions=0;
            scheduler.RegisterDurablePackageType(kind,(k,_)=>{
                var package=new SchedulerTaskPackage(k);
                package.AddStep(token=>{Interlocked.Increment(ref executions);return Task.CompletedTask;});
                return package;
            });
            Rejected(()=>scheduler.AdmitDurableRecipeAsync(key,kind,payload,SchedulerPriority.ManualAction));
            Rejected(()=>scheduler.AdmitDurablePackageAsync(new SchedulerTaskPackage(key),kind,payload,SchedulerPriority.ManualAction));
            Rejected(()=>scheduler.AdmitDurableRecipeAsync("folder:filesystem-delete:window-smoke",
                "folder-filesystem-delete-v1","{}",SchedulerPriority.ManualAction));
            Console.WriteLine("CHECK: Unconfirmed deletion refused; exercising authorized durable admission.");
            var authorized=Confirm(true)??throw new Exception("Second explicit approval missing.");
            var admit=typeof(PCasaScheduler).GetMethod("AdmitConfirmedDeletionAsync",flags,null,
                new[]{typeof(string),typeof(string),typeof(string),type},null)!;
            Task<Task> Admit(string k,string t,string p)=>(Task<Task>)admit.Invoke(scheduler,[k,t,p,authorized])!;
            Rejected(()=>Admit(key,kind,"[{}]"));
            Rejected(()=>Admit(key+"-other",kind,payload));
            var admission=Admit(key,kind,payload);
            Until(owner,()=>admission.IsCompleted,"Authorized deletion admission did not finish.");
            var completion=admission.GetAwaiter().GetResult();
            Until(owner,()=>completion.IsCompleted,"Authorized deletion fixture did not finish.");
            completion.GetAwaiter().GetResult();
            Rejected(()=>Admit(key,kind,payload));
            var journal=DurablePackageJournal.OpenExisting(database);
            if(executions!=1||journal.CompletedPayload(key)!=payload||
                journal.Pending().Any(row=>row.Key.StartsWith("gallery:delete:",StringComparison.Ordinal)))
                throw new Exception("Confirmed deletion did not execute exactly its one durable fixture job.");
        }
        finally
        {
            Console.WriteLine("CHECK: Disposing isolated deletion scheduler.");
            var disposal=scheduler.DisposeAsync().AsTask();
            Until(owner,()=>disposal.IsCompleted,"Deletion scheduler shutdown timed out.");
            disposal.GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(sandbox,true);
        }
        Console.WriteLine("PASS: Real deletion dialog defaults to cancel, rejects an unarmed click, and admits exactly one authorized durable fixture job.");
    }

    private static void VerifyDialogInteraction(Application app)
    {
        VerifyProgramPickerStart();
        ExternalEditorConfigurationFlow.Run();
        var style=(Style)app.FindResource("PcasaStatusButtonStyle");
        var template=(ControlTemplate)style.Setters.OfType<Setter>()
            .Single(setter=>setter.Property==Control.TemplateProperty).Value;
        if(!template.Triggers.OfType<Trigger>().Any(trigger=>
            trigger.Property==Button.IsDefaultedProperty&&
            trigger.Setters.OfType<Setter>().Any(setter=>setter.Property==Border.BorderThicknessProperty&&
                setter.Value is Thickness thickness&&thickness.Left>=2)))
            throw new Exception("Effective Return target has no non-color default border.");
        var textStyle=(Style)app.FindResource(typeof(TextBox));
        var selection=new TextBox{Style=textStyle,Text="1999-12"};
        selection.SelectAll();
        if(selection.SelectionBrush is not SolidColorBrush highlight||
            selection.SelectionTextBrush is not SolidColorBrush glyphs||
            highlight.Color!=Color.FromRgb(0,90,158)||glyphs.Color!=Colors.White||
            selection.SelectionOpacity<=0||selection.SelectionOpacity>=1||
            selection.SelectionLength!=selection.Text.Length)
            throw new Exception("Text selection lost its contrasting glyph/background pair or adorner transparency.");
        var configure=typeof(MainWindow).Assembly.GetType("PCasa.App.DialogInteraction")!
            .GetMethod("EnsureSafeDefault",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
        var panel=new StackPanel();
        var action=new Button();
        var cancel=new Button{IsCancel=true};
        panel.Children.Add(action);panel.Children.Add(cancel);
        var test=new Window{Content=panel};
        try
        {
            configure.Invoke(null,new object[]{test});
            if(!cancel.IsDefault||action.IsDefault)
                throw new Exception("Missing default did not prefer the explicit safe cancellation.");
            cancel.IsDefault=false;action.IsDefault=true;
            configure.Invoke(null,new object[]{test});
            if(!action.IsDefault||cancel.IsDefault)
                throw new Exception("Dialog policy overwrote an explicit default.");
            action.IsDefault=false;cancel.IsCancel=false;
            configure.Invoke(null,new object[]{test});
            if(action.IsDefault||cancel.IsDefault)
                throw new Exception("Dialog policy invented a default for a chooser.");
        }
        finally{test.Close();}
        Console.WriteLine("PASS: Effective default border, contrasting selection, and safe default policy.");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // This test constructs and displays a complete MainWindow. Keep it off
        // users' machines: the GitHub-hosted Windows runner has an ephemeral,
        // isolated Windows profile and no real PCasa catalogue.
        if (!string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"),
                "true", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                "Window smoke test requires an ephemeral GitHub Actions runner.");
            return 2;
        }

        // The WPF Application.Run loop normally installs this context.
        // Our console-hosted STA smoke test pumps Dispatcher frames manually;
        // install the same UI context before any async void WPF event fires.
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        if (args.Length == 2 && args[0] == "--raw-viewer-smoke")
        {
            var path = args[1];
            var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
            // The older catalog only knows IFD0 (the 160x120 preview).
            var info = new PhotoViewerImageInfo(1, path, Path.GetFileName(path), 160, 120);
            var decoded = PhotoViewerImageLoader.Load(info, 160, CancellationToken.None);
            if (decoded.PixelWidth < 780 || decoded.PixelHeight < 580)
                throw new Exception($"RAW viewer returned the reduced IFD: {decoded.PixelWidth}x{decoded.PixelHeight}.");
            using var scaled = RawImageSource.LoadViewerThumbnail(path, 320, 320, CancellationToken.None);
            if (Math.Abs(scaled.Width - 320) > 1 || scaled.Height < 230 || scaled.Height > 250)
                throw new Exception($"RAW RGB output was not correctly downscaled: {scaled.Width}x{scaled.Height}.");
            if (!hash.AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))
                throw new Exception("RAW viewer modified the source.");
            Console.WriteLine("PASS: RAW viewer resolves actual sensor pixels despite stale catalog dimensions.");
            return 0;
        }

        if (args.Length == 2 &&
            string.Equals(args[0], "--chromium-credits", StringComparison.OrdinalIgnoreCase))
            return ChromiumCreditsFlow.Run(args[1]);
        if (args.Contains("--alpha58-durable", StringComparer.OrdinalIgnoreCase))
            return Alpha58DurableFlow.Run();
        if (args.Contains("--xmp-transport-diagnostic", StringComparer.OrdinalIgnoreCase))
            return CropFlow.DiagnoseUnicodeRegionTransport();
        if (args.Contains("--crop-flow", StringComparer.OrdinalIgnoreCase))
            return CropFlow.Run();
        if (args.Contains("--tag-flow", StringComparer.OrdinalIgnoreCase))
            return TagFlow.Run();
        if (args.Contains("--folder-removal", StringComparer.OrdinalIgnoreCase))
            return FolderRemovalFlow.Run();
        if (args.Contains("--folder-add", StringComparer.OrdinalIgnoreCase))
            return FolderAddFlow.Run();
        if (args.Contains("--gallery-files", StringComparer.OrdinalIgnoreCase))
            return GalleryFileOperationFlow.Run();
        if (args.Contains("--taskmanager", StringComparer.OrdinalIgnoreCase))
            return TaskManagerFlow.Run();
        if (args.Contains("--taskmanager-global", StringComparer.OrdinalIgnoreCase))
            return GlobalTaskOrderFlow.Run();

        PCasa.App.MainWindow? window = null;
        try
        {
            ExternalEditSmokeFlow.Run();
            PsdCompositeSmokeFlow.Run();
            LocalizationFlow.Run();
            AiDialogFlow.Run();
            VerifyInfoBatchRules();
            VerifyCaptureTransferRules();
            VerifyDuplicateRules();
            CardDavSettingsFlow.Run();
            var canDeletePermanently = typeof(PCasa.App.MainWindow).GetMethod(
                "MayDeletePermanently",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!;
            bool Permanent(string path) => (bool)canDeletePermanently.Invoke(
                null, new object[] { path })!;
            if (!Permanent(@"\\server\share\photo.jpg") ||
                Permanent(Path.Combine(Path.GetTempPath(), "photo.jpg")))
                throw new Exception(
                    "Deletion confirmation misclassified local recycle-bin and UNC paths.");
            Console.WriteLine(
                "PASS: Manual gallery deletion can classify recycle-bin policy without scheduler or NAS probe.");

            var app = new PCasa.App.App();
            app.InitializeComponent();
            window = new PCasa.App.MainWindow();
            window.Show();
            VerifyDialogInteraction(app);
            VerifyDeletionApproval(app,window);
            TypographyContract.Check(window);
            // Only global export settings remain. The native Windows
            // share adapter must be built and shipped with the app.
            {
                var shareType=typeof(MainWindow).Assembly.GetType("PCasa.App.PhotoShareWindow")!;
                var share=(Window)Activator.CreateInstance(shareType,new PhotoShareSettings())!;
                share.Owner=window;
                try
                {
                    var fields=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                    if(shareType.GetField("_name",fields) is not null||
                       shareType.GetField("_exe",fields) is not null||
                       shareType.GetField("_args",fields) is not null||
                       shareType.GetField("_size",fields)!.GetValue(share) is not ComboBox{IsEnabled:true}||
                       shareType.GetField("_quality",fields)!.GetValue(share) is not Slider{IsEnabled:true}||
                       shareType.GetField("_gps",fields)!.GetValue(share) is not CheckBox{IsEnabled:true})
                        throw new Exception("Share dialog must contain only independent global image preferences.");
                }
                finally{share.Close();}
                var native=System.Runtime.InteropServices.NativeLibrary.Load(
                    Path.Combine(AppContext.BaseDirectory,"PCasa.WindowsShare.dll"));
                try
                {
                    _=System.Runtime.InteropServices.NativeLibrary.GetExport(native,"PcasaShowShare");
                    _=System.Runtime.InteropServices.NativeLibrary.GetExport(native,"PcasaClearShare");
                }
                finally{System.Runtime.InteropServices.NativeLibrary.Free(native);}
            }

            // A catalog folder can exist for ordering/navigation without
            // creating a local database thumbnail read for a hidden row.
            {
                var tagType = typeof(MainWindow).Assembly.GetType("PCasa.App.Models.FolderTreeTag")!;
                var tag = Activator.CreateInstance(tagType, new object[] { @"C:\\test", (long?)long.MaxValue })!;
                var requested = tagType.GetField("_thumbnailRequested", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!;
                var preview = new FolderTreeThumbnailImage { Folder = tag, Visibility = Visibility.Collapsed };
                var host = new Window { Content = preview, Width = 100, Height = 100, ShowInTaskbar = false };
                try
                {
                    host.Show();
                    Flush(host);
                    if (requested.GetValue(tag) is true)
                        throw new Exception("Hidden folder requested a thumbnail during tree construction.");
                    preview.Visibility = Visibility.Visible;
                    Until(host, () => requested.GetValue(tag) is true,
                        "Visible folder did not request its thumbnail.");
                }
                finally { host.Close(); }
            }
            // About has exactly one user-visible release identity: Version.
            var aboutDialogType = typeof(PCasa.App.MainWindow).Assembly
                .GetType("PCasa.App.PcasaAboutWindow")!;
            if (aboutDialogType.GetConstructors(
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance).Single()
                .GetParameters().Length != 2)
                throw new Exception("About dialog still expects an optional build identifier.");
            // Prior WPF tests in this isolated runner can persist a 1044px
            // window size. The user's approved complete one-row toolbar
            // targets normal/wide windows; do not silently shrink old UI.
            window.WindowState = WindowState.Normal;
            window.Width = 1500;
            Flush(window);
            // Alpha.43 deliberately keeps the initial gallery layout
            // invisible while restoring the saved anchor and warming the
            // visible packed pages. Tests that inject SYNTHETIC gallery rows
            // later must not race with this real asynchronous startup read.
            // Verify the production startup contract before testing the
            // unrelated live-edge navigation with fake rows.
            Until(window, () =>
                typeof(PCasa.App.MainWindow).GetField(
                    "_startupGalleryPublished",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance)!
                    .GetValue(window) is true,
                "Initial gallery startup never published its restored viewport.");
            if (window.FindName("BrowseScrollViewer") is not ScrollViewer startupScroller ||
                startupScroller.Opacity != 1 || !startupScroller.IsHitTestVisible)
                throw new Exception(
                    "Startup gallery was not visible after the startup page warm completed.");
            // First frame is also the release fence for speculative pages and
            // background monitoring. A gallery that stays deferred forever
            // would appear initially but stop loading pages after navigation.
            Flush(window);
            if (window.FindName("BrowseSurface") is not BrowseGallerySurface startupSurface ||
                startupSurface.ViewportPageRequestsDeferred)
                throw new Exception(
                    "Viewport page requests remained suspended after first paint.");
            var startupFlags = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic;
            if (typeof(PCasa.App.MainWindow).GetField(
                    "_startupGalleryPresented", startupFlags)!.GetValue(window) is not true)
                throw new Exception("First gallery frame was not presented.");
            Alpha58WindowSmoke.Run(window);
            Alpha266GalleryFlow.Run();
            PersonRegisterFlow.Run(window);
            ManualFaceReviewFlow.Run(window);
            FolderPathDisplayFlow.Run(window);
            if (PicasaGalleryScrollBar.TryScrollTarget(0, 1000, -96, out _) ||
                PicasaGalleryScrollBar.TryScrollTarget(1000, 1000, 96, out _) ||
                PicasaGalleryScrollBar.TryScrollTarget(0, 0, 96, out _) ||
                !PicasaGalleryScrollBar.TryScrollTarget(0, 1000, 96, out var fromTop) ||
                fromTop != 96 ||
                !PicasaGalleryScrollBar.TryScrollTarget(1000, 1000, -96, out var fromBottom) ||
                fromBottom != 904 ||
                !PicasaGalleryScrollBar.TryScrollTarget(950, 1000, 96, out var clamped) ||
                clamped != 1000)
                throw new Exception("Gallery edge scroll did not suppress only outward movement.");
            Console.WriteLine("PASS: Gallery edge suppresses outward scroll and accepts immediate reversal.");
            // Use the real WPF popup and actual Click handlers. Decade
            // navigation must not masquerade as selectable year buttons.
            {
                const System.Reflection.BindingFlags privateInstance =
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic;
                var mainType = typeof(PCasa.App.MainWindow);
                var dateType = mainType.Assembly.GetType("PCasa.App.GalleryDateFilterWindow")!;
                var initial = mainType.GetField("_galleryDateStartParts", privateInstance)!
                    .GetValue(window)!;
                var dateField = mainType.GetField("_galleryDateField", privateInstance)!
                    .GetValue(window)!;
                var dateFilterDialog = (Window)Activator.CreateInstance(dateType,
                    [dateField, initial, null])!;
                dateFilterDialog.Owner = window;
                try
                {
                    dateFilterDialog.Show();
                    Flush(dateFilterDialog);
                    var buttons = (Button[])dateType.GetField("_startButtons", privateInstance)!
                        .GetValue(dateFilterDialog)!;
                    var yearButton = buttons[2];
                    var selectedYear = int.Parse(yearButton.Content.ToString()!);
                    yearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Flush(dateFilterDialog);
                    Popup CurrentPopup() => (Popup)dateType.GetField("_popup", privateInstance)!
                        .GetValue(dateFilterDialog)!;
                    StackPanel CurrentPanel() => (StackPanel)((Border)CurrentPopup().Child).Child;
                    Button[] Years() => ((UniformGrid)CurrentPanel().Children[1])
                        .Children.Cast<Button>().ToArray();
                    var decades = Years();
                    var starts = decades.Select(button =>
                        int.Parse(button.Content.ToString()!)).ToArray();
                    if (CurrentPanel().Children.Count != 2 ||
                        !starts.SequenceEqual(starts.OrderBy(year => year)) ||
                        !starts.Contains(selectedYear / 10 * 10) ||
                        !starts.Contains(1900) || starts.Any(year => year > DateTime.Today.Year))
                        throw new Exception("Decade popup must present an ascending grid independent of the catalog.");
                    var opened = CurrentPopup();
                    var now = DateTime.Today.Year;
                    var recentDecade = now / 10 * 10;
                    decades.Single(button => button.Content.ToString() == recentDecade.ToString())
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!Years().Select(button => int.Parse(button.Content.ToString()!))
                            .SequenceEqual(Enumerable.Range(recentDecade, now - recentDecade + 1)))
                        throw new Exception("Future years must not be offered.");
                    ((Button)((DockPanel)CurrentPanel().Children[0]).Children[0])
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    decades = Years();
                    decades.Single(button => button.Content.ToString() == "1980")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!opened.IsOpen || yearButton.Content.ToString() != selectedYear.ToString())
                        throw new Exception("Selecting a decade must navigate, not change the date or close the popup.");
                    var years = Years();
                    if (CurrentPanel().Children.Count != 2 ||
                        !years.Select(button => int.Parse(button.Content.ToString()!))
                            .SequenceEqual(Enumerable.Range(1980, 10)))
                        throw new Exception("The decade grid must be replaced by ten ascending years.");
                    ((Button)((DockPanel)CurrentPanel().Children[0]).Children[0])
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!Years().Any(button => button.Content.ToString() == "1980"))
                        throw new Exception("Year dateFilterDialog back button must restore the decade grid.");
                    Years().Single(button => button.Content.ToString() == "1980")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Years().Single(button => button.Content.ToString() == "1985")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Flush(dateFilterDialog);
                    if (opened.IsOpen || yearButton.Content.ToString() != "1985")
                        throw new Exception("A year click must immediately commit and close its popup.");
                    yearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Flush(dateFilterDialog);
                    if (!Years().Any(button => button.Content.ToString() == "1980"))
                        throw new Exception("Reopening the year popup must show the decade grid.");
                }
                finally { dateFilterDialog.Close(); }
                Console.WriteLine("PASS: Ascending decade and year grids are separate, catalog-independent, and commit on one year click.");
            }
            var deferredSurface = new BrowseGallerySurface();
            deferredSurface.DeferViewportPageRequests(true);
            deferredSurface.SetViewport(1000, 600);
            if (!deferredSurface.ViewportPageRequestsDeferred)
                throw new Exception("Provisional thumbnail loads were not suspended.");
            deferredSurface.DeferViewportPageRequests(false);
            if (deferredSurface.ViewportPageRequestsDeferred)
                throw new Exception("Provisional thumbnail loads cannot be released.");
            Console.WriteLine(
                "PASS: Startup warms the restored viewport before releasing background thumbnails.");

            // A submenu arrow is not sufficient: the application-wide WPF
            // template must contain a working PART_Popup for child programs.
            {
                var submenu = new MenuItem { Header = "Topaz" };
                var parentMenu = new MenuItem { Header = "Bearbeiten mit …" };
                parentMenu.Items.Add(submenu);
                var context = new ContextMenu { PlacementTarget = window };
                context.Items.Add(parentMenu);
                try
                {
                    context.IsOpen = true;
                    Flush(window);
                    parentMenu.IsSubmenuOpen = true;
                    Flush(window);
                    if (parentMenu.Template.FindName("PART_Popup", parentMenu)
                        is not Popup { IsOpen: true })
                        throw new Exception(
                            "The application's context-menu template does not open its child popup.");
                }
                finally { context.IsOpen = false; }
            }

            // The external batch and panorama decisions must use the SAME
            // existing three-button viewer footer as a single external edit.
            // Verify that Save cannot replace mismatched formats or panoramas.
            {
                const System.Reflection.BindingFlags privateInstance =
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic;
                var mainType = typeof(PCasa.App.MainWindow);
                var nested = mainType.GetNestedType("ExternalBatchReview",
                    System.Reflection.BindingFlags.NonPublic)
                    ?? throw new Exception("Missing shared batch review state.");
                var reviewConstructor = nested.GetConstructors(
                    System.Reflection.BindingFlags.Public |
                    privateInstance).Single();
                var reviewField = mainType.GetField(
                    "_externalBatchReview", privateInstance)!;
                var refresh = mainType.GetMethod(
                    "UpdateEditControls", privateInstance)!;
                var outputsProperty = nested.GetProperty("Outputs")!;
                var cancelButton = (Button)window.FindName("CropCancelButton")!;
                var copyButton = (Button)window.FindName("CropSaveCopyButton")!;
                var saveButton = (Button)window.FindName("CropSaveButton")!;
                var stopButton = (Button)window.FindName("ExternalSessionStopButton")!;
                var sourceFiles = new[] { @"C:\smoke\a.jpg", @"C:\smoke\b.jpg" };
                var session = new PanoramaSession(Guid.NewGuid(),
                    [1, 2], sourceFiles, sourceFiles,
                    @"C:\smoke", [], null, null, IsPanorama: false);
                var review = reviewConstructor.Invoke([session]);
                try
                {
                    reviewField.SetValue(window, review);
                    refresh.Invoke(window, []);
                    if (!cancelButton.IsEnabled || copyButton.IsEnabled ||
                        saveButton.IsEnabled || stopButton.Visibility != Visibility.Visible)
                        throw new Exception("Unfinished batch footer must offer Cancel only.");
                    outputsProperty.SetValue(review, new[]
                    {
                        new ExternalBatchOutput(0, @"C:\smoke\a.jpg"),
                        new ExternalBatchOutput(1, @"C:\smoke\b.jpg")
                    });
                    refresh.Invoke(window, []);
                    if (!cancelButton.IsEnabled || !copyButton.IsEnabled ||
                        !saveButton.IsEnabled)
                        throw new Exception("Same-format batch must offer all three choices.");
                    outputsProperty.SetValue(review, new[]
                    {
                        new ExternalBatchOutput(0, @"C:\smoke\a.png"),
                        new ExternalBatchOutput(1, @"C:\smoke\b.jpg")
                    });
                    refresh.Invoke(window, []);
                    if (!copyButton.IsEnabled || saveButton.IsEnabled)
                        throw new Exception("Changed-format batch must disable original Save.");
                    nested.GetProperty("Busy")!.SetValue(review,true);
                    refresh.Invoke(window,[]);
                    if(!stopButton.IsEnabled || copyButton.IsEnabled || saveButton.IsEnabled)
                        throw new Exception("Stop must acknowledge a busy external save without admitting another save.");
                    nested.GetProperty("Busy")!.SetValue(review,false);
                    var panoramaSession = session with { IsPanorama = true };
                    var panoramaReview = reviewConstructor.Invoke([panoramaSession]);
                    outputsProperty.SetValue(panoramaReview,
                        new[] { new ExternalBatchOutput(0, @"C:\smoke\pano.jpg") });
                    reviewField.SetValue(window, panoramaReview);
                    refresh.Invoke(window, []);
                    if (!copyButton.IsEnabled || saveButton.IsEnabled)
                        throw new Exception("Panorama footer must allow Copy, not Save.");
                }
                finally
                {
                    reviewField.SetValue(window, null);
                    refresh.Invoke(window, []);
                }
                Console.WriteLine(
                    "PASS: Shared external batch/panorama footer has correct Cancel, Copy and Save gates.");
            }

            // Folder tree uses pixel rather than item-step scrolling, allowing
            // precision touchpads to move in smaller increments. This must
            // not alter the gallery's independent scrolling behavior.
            var folderTreeForScroll = (TreeView?)window.FindName("FoldersTree");
            if (folderTreeForScroll is null ||
                ScrollViewer.GetCanContentScroll(folderTreeForScroll))
                throw new Exception("Folder tree did not enable fine pixel scrolling.");
            Console.WriteLine("PASS: Folder tree uses pixel-based scrolling.");
            var folderMenuItems=folderTreeForScroll.ContextMenu!.Items.OfType<MenuItem>().ToArray();
            int infoIndex=Array.FindIndex(folderMenuItems,item=>Equals(item.Header,"Ordnerinformationen"));
            if(infoIndex<0||infoIndex+1>=folderMenuItems.Length||folderMenuItems[infoIndex+1].Name!="ContextFavoriteFolderMenuItem")
                throw new Exception("Favorites command must immediately follow folder information.");

            var menu = Descendants<Menu>(window).FirstOrDefault()
                ?? throw new Exception("Main menu was not constructed.");
            var items = menu.Items.OfType<MenuItem>().ToArray();
            var labels = items.Select(item => item.Header?.ToString()).ToArray();
            if (!labels.SequenceEqual(new[] {
                    "Datei", "Bearbeiten", "Darstellung", "Gesichtserkennung", "Optionen", "Hilfe" }))
                throw new Exception("Unexpected top-level menu labels: " +
                    string.Join(", ", labels));
            var fileMenu = items.Single(item => Equals(item.Header, "Datei"));
            if (fileMenu.Items.OfType<MenuItem>().Count() != 1 ||
                !Equals(fileMenu.Items.OfType<MenuItem>().Single().Header, "Beenden"))
                throw new Exception("File menu must contain only Exit.");
            var optionsMenu = items.Single(item => Equals(item.Header, "Optionen"));
            var optionLabels = optionsMenu.Items.OfType<MenuItem>()
                .Select(item => item.Header?.ToString()).ToArray();
            if (!optionLabels.SequenceEqual(new[]
                {
                    "Ordnermanager", "Sprache", "CardDAV", "GEDCOM", "Gesichtserkennung", "Externe Bildbearbeitung", "KI-Bildbearbeitung", "Virtuelle Ordner", "RAW / Panorama", "Teilen",
                    "GPX Import", "Slideshow", "Taskmanager...",
                    "Datenbankverwaltung..."
                }))
                throw new Exception("Incorrect Options menu order: " +
                    string.Join(", ", optionLabels));
            if (items.Any(item => Equals(item.Header, "Ordner") ||
                Equals(item.Header, "Extras")))
                throw new Exception("Obsolete top-level menu remains.");
            if (window.FindName("EditCompareSingleButton") is not Button ||
                window.FindName("EditCompareSideButton") is not Button ||
                window.FindName("EditCompareSplitButton") is not Button)
                throw new Exception("Original/edit comparison mode buttons missing.");
            var editMenu = items.Single(item => Equals(item.Header, "Bearbeiten"));
            var restoreMenu = editMenu.Items.OfType<MenuItem>().Single(item =>
                Equals(item.Header, "Bild wiederherstellen"));
            if (restoreMenu.IsEnabled)
                throw new Exception("Restore must be disabled without a selected, restorable image.");
            var helpMenu = items.Single(item => Equals(item.Header, "Hilfe"));
            var helpCommands = helpMenu.Items.OfType<MenuItem>().ToArray();
            if (helpCommands.Length != 2 ||
                !Equals(helpCommands[0].Header, "Nach Updates suchen") ||
                !Equals(helpCommands[1].Header, "Über PCasa"))
                throw new Exception("Help must contain only Check for Update and About in order.");
            Console.WriteLine("PASS: Menu reduced and reorganized with bilingual Help commands.");

            // Alpha.29: one manual refresh command applies to ANY photo
            // or video and only to the selected image IDs. No other image
            // in a half-million entry catalog should enter its P0 package.
            var thumbEntries = new BrowseThumbnailIndexEntry[]
            {
                new(10, 2, 192, "", 0, 0, 1, 1, FileName: "one.mp4"),
                new(11, 2, 192, "", 0, 0, 1, 1, FileName: "two.mov"),
                new(12, 2, 192, "", 0, 0, 1, 1, FileName: "photo.jpg"),
                new(13, 2, 192, "", 0, 0, 1, 1, FileName: "other.jpg")
            };
            var selectThumbnailMethod = typeof(PCasa.App.MainWindow).GetMethod(
                "SelectThumbnailIds",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!;
            var mixed = (long[])selectThumbnailMethod.Invoke(null,
                [12L, new long[] { 10, 11, 12 }, thumbEntries])!;
            if (!mixed.OrderBy(id => id).SequenceEqual(new long[] { 10, 11, 12 }))
                throw new Exception(
                    "Refresh Thumbnail excluded selected photos or included another photo.");
            var onlyClicked = (long[])selectThumbnailMethod.Invoke(null,
                [13L, new long[] { 10, 11, 12 }, thumbEntries])!;
            if (!onlyClicked.SequenceEqual(new long[] { 13 }))
                throw new Exception(
                    "Right-clicking an unselected photo refreshed the whole selection.");
            var old = thumbEntries[2] with { HasRestore = true, HasGps = true };
            var renewed = old with
            {
                PackFile = "new.pack", ByteOffset = 314, ByteLength = 19,
                PixelWidth = 200, PixelHeight = 150, HasRestore = false
            };
            var replaced = ThumbnailRefreshProjection.ReplaceLocation(old, renewed);
            if (!replaced.HasRestore || !replaced.HasGps ||
                replaced.ByteOffset != 314 || replaced.ImageId != old.ImageId)
                throw new Exception(
                    "Targeted thumbnail refresh changed catalog badges or image identity.");
            var changedList = ThumbnailRefreshProjection.Replace(thumbEntries,
                new Dictionary<long, BrowseThumbnailIndexEntry> { [12L] = renewed });
            if (!ReferenceEquals(changedList[0], thumbEntries[0]) ||
                !ReferenceEquals(changedList[1], thumbEntries[1]) ||
                !ReferenceEquals(changedList[3], thumbEntries[3]))
                throw new Exception("One thumbnail refresh replaced unrelated index entries.");
            var placeholder=old with {HasImportError=true,OriginalWidth=256,OriginalHeight=256};
            var repairedEntry=renewed with {HasImportError=false,OriginalWidth=1600,OriginalHeight=1200};
            var repaired=ThumbnailRefreshProjection.ReplaceLocation(placeholder,repairedEntry);
            if(repaired.HasImportError||repaired.OriginalWidth!=1600||
               repaired.ImageId!=placeholder.ImageId||repaired.PhotoFolderId!=placeholder.PhotoFolderId)
                throw new Exception("Repair did not replace the error placeholder's catalog projection.");
            Console.WriteLine(
                "PASS: Photo/video thumbnail refresh honors selected IDs and preserves unrelated index entries.");
            VerifyDevelopmentBadgeProjection();
            VerifyAlpha250RenameAndAngleRules();
            VerifyConditionalInfoRenameNumbers();
            Console.WriteLine("PASS: Multi-image derivation status preserves pixels and renders only RAW development badges.");

            // The five editors use identically sized ICON buttons with
            // captions outside them; the three autos form their own row.
            var initEditing = typeof(PCasa.App.MainWindow).GetMethod(
                "InitializeCropTools",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            initEditing.Invoke(window, null);
            Flush(window);
            // Rendering is size-driven, not an initial imperative draw.
            if (window.FindName("ViewerStraightenGrid") is not StraightenGridOverlay)
                throw new Exception("Straighten grid uses the old Canvas painter.");
            if (StraightenGridOverlay.Divisions != 24)
                throw new Exception("Straighten grid spacing was not halved.");
            var gridProbe = new StraightenGridOverlay { Width = 480, Height = 320 };
            void AssertGridPaint(int width, int height)
            {
                gridProbe.Width = width;
                gridProbe.Height = height;
                gridProbe.Measure(new Size(width, height));
                gridProbe.Arrange(new Rect(0, 0, width, height));
                var bitmap = new RenderTargetBitmap(width, height, 96, 96,
                    PixelFormats.Pbgra32);
                bitmap.Render(gridProbe);
                var bytes = new byte[width * height * 4];
                bitmap.CopyPixels(bytes, width * 4, 0);
                var x = width / 24; // A new line absent in the 12-part grid.
                var painted = 0;
                for (var y = 4; y < height - 4; y++)
                    for (var dx = -1; dx <= 1; dx++)
                        if (bytes[(y * width + x + dx) * 4 + 3] > 0)
                            painted++;
                if (painted < 5)
                    throw new Exception("Straighten grid missing after WPF layout.");
            }
            AssertGridPaint(480, 320);
            gridProbe.Visibility = Visibility.Collapsed;
            gridProbe.Visibility = Visibility.Visible;
            AssertGridPaint(240, 160);
            Console.WriteLine("PASS: Fine straighten grid is rendered and survives layout changes.");

            var manualTools = (WrapPanel)window.FindName("ViewerToolsList")!;
            var automaticTools = (StackPanel)window.FindName("ViewerAutoToolsList")!;
            if (manualTools.Children.Count != 2 ||
                automaticTools.Children.Count != 4 ||
                automaticTools.Orientation != Orientation.Horizontal)
                throw new Exception("Expected two manual tools, three autos and the optional AI card in one row.");
            // Automatic sharpening belongs next to its radius/detail
            // controls, not as a fourth icon overflowing the auto row.
            var sharpenAuto = (Button)window.FindName("SharpenAutoButton")!;
            var sharpenRadius = (Slider)window.FindName("SharpenRadiusSlider")!;
            var sharpenDetail = (Slider)window.FindName("SharpenDetailSlider")!;
            if (sharpenAuto is null || sharpenRadius is null ||
                sharpenDetail is null ||
                !Equals(sharpenAuto.Content, UiLanguage.T("Schärfen (automatisch)")))
                throw new Exception(
                    "Auto-sharpen and radius/detail controls are missing from the tonal editor.");
            // Alpha.31: four truly readable tabs; unfinished masks removed.
            var editPanel = (Grid)window.FindName("ViewerEditingPanel")!;
            // Only the external program list can scroll. All internal
            // editor controls, tabs and decision buttons stay fixed.
            var externalScroll = (ScrollViewer)window.FindName("ExternalEditorToolsScroll")!;
            static IEnumerable<ScrollViewer> EditorScrolls(DependencyObject node)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(node)
                             .OfType<DependencyObject>())
                {
                    if (child is ScrollViewer scroll) yield return scroll;
                    foreach (var nested in EditorScrolls(child)) yield return nested;
                }
            }
            if (!EditorScrolls(editPanel).SequenceEqual(new[] { externalScroll }) ||
                externalScroll is null ||
                externalScroll.Content is not StackPanel externalContent || !externalContent.Children.Contains((UIElement)window.FindName("ExternalEditorToolsList")) ||
                externalScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Auto ||
                externalScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled)
                throw new Exception("Only external program cards should have an automatic vertical scrollbar.");
            if (window.FindName("EditorTabMasks") is not null ||
                window.FindName("ViewerPanelMasks") is not null ||
                window.FindName("ViewerMaskPaintOverlay") is not null ||
                window.FindName("EditorMaskEnabled") is not null)
                throw new Exception("Retired mask UI is still reachable.");
            var tabs = (TabControl)window.FindName("EditorToolTabs")!;
            if (tabs.Items.Count != 4)
                throw new Exception("Expected Quick, Light, Color and Details only.");
            var quickTab = (TabItem)window.FindName("EditorTabQuick")!;
            var lightTab = (TabItem)window.FindName("EditorTabLight")!;
            var detailPanel = (StackPanel)window.FindName("ViewerPanelDetail")!;
            // Inspect the ACTUAL TextBlock in the applied control template.
            // TabItem.Foreground alone can be white while its header glyphs
            // still render black because of the third-party WPF theme.
            lightTab.IsSelected = true;
            lightTab.ApplyTemplate();
            var lightCaption = (TextBlock?)lightTab.Template.FindName(
                "TabCaption", lightTab);
            var editorTextColor = ((SolidColorBrush)Application.Current.Resources[
                "PcasaTextBrush"]).Color;
            if (lightCaption?.Foreground is not SolidColorBrush lightBrush ||
                lightBrush.Color != editorTextColor)
                throw new Exception("Selected tab caption does not follow the active theme.");
            quickTab.IsSelected = true;
            quickTab.ApplyTemplate();
            var quickCaption = (TextBlock?)quickTab.Template.FindName(
                "TabCaption", quickTab);
            if (quickCaption?.Foreground is not SolidColorBrush quickBrush ||
                quickBrush.Color != editorTextColor)
                throw new Exception("Unselected tab caption does not follow the active theme.");
            lightTab.IsSelected = true;
            if (window.FindName("EditUndoOptionsMenuItem") is not null ||
                window.FindName("DatabaseManagementMenuItem") is not MenuItem ||
                window.FindName("ExternalEditorsOptionsMenuItem") is not MenuItem)
                throw new Exception("Storage settings must be consolidated under database management.");
            // Reuse the already-resolved top-level menus from the initial
            // smoke assertions, rather than redeclaring names in this scope.
            if (editMenu.Items.OfType<MenuItem>().Any(item =>
                    item.Name == "EditUndoOptionsMenuItem") ||
                !optionsMenu.Items.OfType<MenuItem>().Any(item =>
                    item.Name == "ExternalEditorsOptionsMenuItem") ||
                optionsMenu.Items.OfType<MenuItem>().Any(item =>
                    item.Header?.ToString() is "Image editing" or "Bildbearbeitung"))
                throw new Exception("Undo or editor program configuration is in the wrong menu.");
            var normalize=typeof(MainWindow).GetMethod("NormalizeGallerySearch",
                System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
            string Query(string value,bool names)=>(string)normalize.Invoke(null,[value,names])!;
            if(Query("_ ",true)!="_ "||Query("\"_ \"",true)!="_ "||Query(" _",true)!=" _"||
                Query(" tag ",false)!="tag"||"IMG_001.jpg".Contains(Query("_ ",true))||
                !"IMG_ 001.jpg".Contains(Query("_ ",true)))
                throw new Exception("Filename search lost literal whitespace or underscore.");
            // Startup and refresh load a full local catalog index. Their potentially
            // costly folder sort runs on the foreground catalog-read
            // worker, but the publication must reject stale tree order or
            // a sort setting changed while SQLite was being read.
            var startupSortGuard = typeof(PCasa.App.MainWindow).GetMethod(
                "CanReuseReadOrdering",
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Catalog sort publication guard missing.");
            var startupOrderBefore = new Dictionary<long, int>
            {
                [30] = 0, [20] = 1
            };
            var startupOrderEqual = new Dictionary<long, int>
            {
                [20] = 1, [30] = 0
            };
            var startupOrderReversed = new Dictionary<long, int>
            {
                [30] = 1, [20] = 0
            };
            bool ReuseStartup(
                IReadOnlyDictionary<long, int>? previous,
                IReadOnlyDictionary<long, int> published,
                GallerySortOptions priorSort, GallerySortOptions actualSort) =>
                (bool)startupSortGuard.Invoke(null,
                    [previous, published, priorSort, actualSort])!;
            if (!ReuseStartup(startupOrderBefore, startupOrderEqual,
                    GallerySortOptions.Default, GallerySortOptions.Default) ||
                ReuseStartup(startupOrderBefore, startupOrderReversed,
                    GallerySortOptions.Default, GallerySortOptions.Default) ||
                ReuseStartup(startupOrderBefore, startupOrderEqual,
                    GallerySortOptions.Default,
                    new GallerySortOptions(GallerySortField.Captured, false)) ||
                ReuseStartup(startupOrderBefore,
                    new Dictionary<long, int> { [20] = 1 },
                    GallerySortOptions.Default, GallerySortOptions.Default) ||
                ReuseStartup(null, startupOrderEqual,
                    GallerySortOptions.Default, GallerySortOptions.Default))
                throw new Exception(
                    "Background sort reused a stale WPF tree/sort snapshot.");
            Console.WriteLine(
                "PASS: Background sort accepts only current folder order and sort choice.");

            // Slideshow Play belongs permanently at the LEFT edge of the
            // search toolbar; horizontal search scrolling may not displace it.
            var slideshowPlay = window.FindName("SlideshowStartButton") as Button
                ?? throw new Exception("Slideshow Play button missing.");
            var searchScroller = (ScrollViewer)window.FindName(
                "SearchToolbarScrollViewer")!;
            for (DependencyObject? ancestor = slideshowPlay;
                 ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                if (ReferenceEquals(ancestor, searchScroller))
                    throw new Exception("Slideshow Play scrolls away with search controls.");
            var slideshowOptions = window.FindName("SlideshowOptionsMenuItem") as MenuItem
                ?? throw new Exception("Slideshow options menu missing.");
            var slideshowMenuItems = optionsMenu.Items.Cast<object>().ToList();
            var slideshowMenuPosition = slideshowMenuItems.IndexOf(slideshowOptions);
            var taskMenuPosition = slideshowMenuItems.IndexOf(
                window.FindName("TaskManagerMenuItem"));
            var separatorPosition = slideshowMenuItems.FindLastIndex(x => x is Separator);
            if (slideshowMenuPosition < 0 || separatorPosition <= slideshowMenuPosition ||
                taskMenuPosition <= separatorPosition)
                throw new Exception("Slideshow and Task Manager options have wrong menu grouping.");
            var slideshowDefaults = new SlideshowSettings();
            if (slideshowDefaults.BackgroundMode != "gallery" ||
                slideshowDefaults.DisplayMode != "gallery" ||
                slideshowDefaults.Transition != "fade" ||
                slideshowDefaults.IntervalSeconds != 5 ||
                slideshowDefaults.TransitionMilliseconds != 700 ||
                !slideshowDefaults.PreloadNext)
                throw new Exception("Kodi-like slideshow defaults or inherited gallery texture changed.");
            var normalizedSlideshow = new SlideshowSettings
            {
                IntervalSeconds = -42,
                Transition = "unknown",
                BackgroundMode = "invalid"
            }.Normalize();
            if (normalizedSlideshow.IntervalSeconds != 1 ||
                normalizedSlideshow.Transition != "fade" ||
                normalizedSlideshow.BackgroundMode != "gallery")
                throw new Exception("Slideshow settings normalization is unsafe.");
            foreach (var mode in new[] { "projector", "cube", "cards", "zoomfade",
                "wipe-left", "wipe-right", "wipe-up", "wipe-down" })
                if (new SlideshowSettings { Transition = mode }.Normalize().Transition != mode)
                    throw new Exception("A GPU transition was discarded: " + mode);
            Console.WriteLine(
                "PASS: Left-anchored slideshow Play, all GPU transitions and inherited gallery texture.");

            // The original tone sliders had no direction markings.
            // Each axis must display its endpoint meaning immediately below
            // the track, with language-aware, non-hit-testing captions.
            foreach (var (toneName, low, high) in new[]
            {
                ("BrightnessSlider", "−", "+"),
                ("HighlightsSlider", "−", "+"),
                ("ShadowsSlider", "−", "+"),
                ("ContrastSlider", "−", "+"),
                ("TemperatureSlider", "Kühler", "Wärmer"),
                ("TintSlider", "Grün", "Magenta"),
                ("SaturationSlider", "Weniger", "Mehr"),
                ("DenoiseLumaSlider", "Weniger", "Mehr"),
                ("DenoiseChromaSlider", "Weniger", "Mehr"),
                ("SharpenSlider", "Weniger", "Mehr"),
                ("SharpenRadiusSlider", "Klein", "Groß"),
                ("SharpenDetailSlider", "Weniger", "Mehr")
            })
            {
                if (window.FindName(toneName) is not Slider tone ||
                    window.FindName(toneName + "Axis") is not Grid axis ||
                    axis.Children.OfType<TextBlock>().Count() != (toneName == "BrightnessSlider" ? 2 : 3) ||
                    axis.Children.OfType<TextBlock>().Single(label => label.HorizontalAlignment == HorizontalAlignment.Left).Text != UiLanguage.T(low) ||
                    axis.Children.OfType<TextBlock>().Single(label => label.HorizontalAlignment == HorizontalAlignment.Right).Text != UiLanguage.T(high) ||
                    (toneName != "BrightnessSlider" && !axis.Children.OfType<TextBlock>().Any(label =>
                        label.HorizontalAlignment == HorizontalAlignment.Center &&
                        label.GetBindingExpression(TextBlock.TextProperty) is not null)) ||
                    axis.IsHitTestVisible ||
                    axis.Children.OfType<TextBlock>().Any(label =>
                        label.FontSize > 10) ||
                    tone.Parent != axis.Parent)
                    throw new Exception(
                        "Tone slider axis lacks thin language-aware direction labels: " + toneName);
            }
            Console.WriteLine("PASS: Light/Color/Details tone axes show localized directions.");
            var brightness = (Slider)window.FindName("BrightnessSlider")!;
            var highlights = (Slider)window.FindName("HighlightsSlider")!;
            if (brightness.Minimum != -2 || brightness.Maximum != 2 ||
                !double.IsNaN(highlights.Width) || highlights.SmallChange > .01)
                throw new Exception("Light sliders lack fine adjustments.");
            var leftCropTools = window.FindName("ViewerOnImageToolsBar") as Border;
            if (leftCropTools is null || !LogicalTreeHelper.GetChildren(editPanel)
                .OfType<DependencyObject>().Any(child => Contains(child, leftCropTools)))
                throw new Exception("Crop controls are not located in the left editor pane.");
            static bool Contains(DependencyObject node, DependencyObject target) =>
                ReferenceEquals(node, target) ||
                LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()
                    .Any(child => Contains(child, target));
            quickTab.IsSelected = true;
            if (detailPanel.Visibility != Visibility.Collapsed ||
                !quickTab.IsSelected ||
                window.FindName("ExternalEditorToolsList") is not WrapPanel ||
                window.FindName("ExternalEditQuickButton") is not null)
                throw new Exception("Quick must show configured program icons, not a dropdown.");
            var topazPhoto = new ExternalEditorProgram("Topaz Photo",
                @"C:\Topaz\Photo.exe", "photo");
            var topazVideo = new ExternalEditorProgram("Topaz Video",
                @"C:\Topaz\Video.exe", "video");
            var topazGigapixel = new ExternalEditorProgram("Topaz Gigapixel",
                @"C:\Topaz\Gigapixel.exe", ".jpg;.png;.arw");
            if (!topazPhoto.Matches("image.jpg") ||
                topazPhoto.Matches("clip.mp4") ||
                !topazVideo.Matches("clip.mp4") ||
                topazVideo.Matches("image.jpg") ||
                !topazGigapixel.Matches("image.png") ||
                topazGigapixel.Matches("clip.mov"))
                throw new Exception("Configured external programs ignore their media formats.");
            var emptyProgram = new ExternalEditorProgram("Unconfigured", "", "photo");
            if (emptyProgram.Matches("image.jpg"))
                throw new Exception("An unconfigured editor became executable.");
            // No RAW file can be sent to any external editor, not even by a
            // wildcard, a configured RAW extension, or the photo category.
            foreach (var rawExtension in new[] { ".arw", ".nef", ".nrw",
                ".cr2", ".cr3", ".dng", ".raf", ".rw2", ".orf", ".pef",
                ".srw", ".crw" })
            {
                var rawFile = "photo" + rawExtension;
                if (topazPhoto.Matches(rawFile) ||
                    new ExternalEditorProgram("Any", "editor.exe", "*").Matches(rawFile) ||
                    new ExternalEditorProgram("Explicit", "editor.exe",
                        rawExtension).Matches(rawFile))
                    throw new Exception("RAW was offered for external editing.");
            }
            if (new ExternalEditorSettings
                {
                    Programs = [new ExternalEditorProgram("Any", "editor.exe", "*")]
                }.ForFile("image.nef").Count != 0)
                throw new Exception("RAW editor slipped through the settings filter.");
            // Icons are generated from the real executable path.
            // The menu order and 74x49 button geometry must match Crop.
            var configuredField = typeof(PCasa.App.MainWindow).GetField(
                "_externalEditors", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!;
            var originalSettings = configuredField.GetValue(window);
            var aiToolEnabledField=typeof(MainWindow).GetField("_aiEnabled",System.Reflection.BindingFlags.NonPublic|
                System.Reflection.BindingFlags.Instance)!;
            var originalAiToolEnabled=aiToolEnabledField.GetValue(window);
            var refreshCards = typeof(PCasa.App.MainWindow).GetMethod(
                "RefreshExternalEditorToolButtons",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!;
            var externalCards = (WrapPanel)window.FindName("ExternalEditorToolsList")!;
            var runningExecutable = Environment.ProcessPath
                ?? throw new Exception("Test process has no executable path.");
            try
            {
                aiToolEnabledField.SetValue(window,false);
                configuredField.SetValue(window, new ExternalEditorSettings
                {
                    Programs =
                    [
                        new("Topaz Photo", runningExecutable, "photo"),
                        new("Topaz Video", runningExecutable, "video"),
                        new("Topaz Gigapixel", runningExecutable, ".jpg;.png")
                    ]
                });
                refreshCards.Invoke(window, [1001L, "picture.jpg"]);
                if (externalCards.Children.Count != 2)
                    throw new Exception("External program cards did not filter by image type.");
                var cards = externalCards.Children.Cast<StackPanel>().ToArray();
                var cardButtons = cards.Select(card => card.Children.OfType<Button>()
                    .Single()).ToArray();
                var titles = cards.Select(card =>
                    card.Children.OfType<TextBlock>().Single().Text).ToArray();
                if (!titles.SequenceEqual(new[] { "Topaz Photo", "Topaz Gigapixel" }) ||
                    cardButtons.Any(btn => btn.Width != 64 || btn.Height != 43 ||
                        btn.Content is not FrameworkElement) ||
                    cards.Any(card => card.Width != 80))
                    throw new Exception("External editor cards are not icon/caption tools.");
                refreshCards.Invoke(window, [1002L, "movie.mp4"]);
                if (externalCards.Children.Count != 1 ||
                    ((StackPanel)externalCards.Children[0]).Children
                        .OfType<TextBlock>().Single().Text != "Topaz Video")
                    throw new Exception("Video editor cards showed photo applications.");
                // The AI card is independent of external programs; it belongs
                // beside automatic Color and obeys the global feature toggle.
                aiToolEnabledField.SetValue(window,true);
                refreshCards.Invoke(window,[1001L,"picture.jpg"]);
                var updateAi=typeof(MainWindow).GetMethod("UpdateAiTool",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
                updateAi.Invoke(window,[true,true]);
                if(externalCards.Children.Count!=2||automaticTools.Children[3] is not StackPanel aiCard||
                    aiCard.Visibility!=Visibility.Visible||
                    aiCard.Children.OfType<TextBlock>().Single().Text!=UiLanguage.T("KI")||
                    !Equals(aiCard.Children.OfType<Button>().Single().ToolTip,UiLanguage.T("KI-Bildbearbeitung")))
                    throw new Exception("Enabled AI tool is not next to automatic Color.");
                aiToolEnabledField.SetValue(window,false);
                updateAi.Invoke(window,[true,true]);
                if(aiCard.Visibility!=Visibility.Collapsed)throw new Exception("Global AI disable did not hide tool.");
                configuredField.SetValue(window,new ExternalEditorSettings());
                refreshCards.Invoke(window,[1001L,"picture.jpg"]);
                if(externalCards.Children.Count!=0||((StackPanel)window.FindName("ExternalEditorsEmpty")!).Visibility!=Visibility.Visible)
                    throw new Exception("Empty external program setup link is missing.");
            }
            finally
            {
                aiToolEnabledField.SetValue(window,originalAiToolEnabled);
                configuredField.SetValue(window, originalSettings);
                refreshCards.Invoke(window, [0L, "none.jpg"]);
            }
            // The external editor setup dialog must not regress to its
            // squeezed 120-px list, template buttons or decorative headings.
            var externalSettingsDialog = new ExternalEditorsWindow(
                new ExternalEditorSettings());
            try
            {
                if (externalSettingsDialog.Content is not Grid editorRoot ||
                    editorRoot.ColumnDefinitions[0].Width.Value < 290 ||
                    editorRoot.Children.OfType<Grid>().Any())
                    throw new Exception("External editor list is too narrow.");
                static IEnumerable<DependencyObject> Descendants(DependencyObject node)
                {
                    foreach (var child in LogicalTreeHelper.GetChildren(node)
                                 .OfType<DependencyObject>())
                    {
                        yield return child;
                        foreach (var descendant in Descendants(child))
                            yield return descendant;
                    }
                }
                var editorText = Descendants(editorRoot)
                    .OfType<TextBlock>().Select(label => label.Text).ToArray();
                if (editorText.Any(label => label is
                    "Topaz templates (then choose the executable):" or
                    "Applications (menu order)" or "Editing application" or
                    "Applications start only when you explicitly select th…62742 tokens truncated…s broad root.");
                leftChild.IsChecked = true;
                Flush(manager);
                var narrowedRoots = manager.SelectedConfiguration.Roots;
                if (narrowedRoots.Count != 1 ||
                    !string.Equals(narrowedRoots[0].LocalPath,
                        cataloguedChild, StringComparison.OrdinalIgnoreCase))
                    throw new Exception(
                        "Left-tree selection failed to replace the root without rescanning.");
                Console.WriteLine(
                    "PASS: One-level expansion and left-tree-only catalog-preserving root replacement.");
            }
            finally
            {
                manager?.Close();
                try { Directory.Delete(fixtureDirectory, recursive: true); }
                catch (IOException) { }
            }

            // A fullscreen round trip is a change of viewport, not an
            // implicit Fit->percentage conversion. Use a synthetic image
            // description and the real WPF viewer windows, without file IO.
            var viewerType = typeof(PCasa.App.MainWindow);
            var reflectFlags = System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance;
            var viewerOpenField = viewerType.GetField("_viewerOpen", reflectFlags)!;
            var viewerInfoField = viewerType.GetField("_viewerImageInfo", reflectFlags)!;
            var viewerRefinedField = viewerType.GetField("_viewerHasOriginal", reflectFlags)!;
            var previousRefined = viewerRefinedField.GetValue(window);
            // The synthetic photo is not in the catalog. Isolate its
            // viewer state from any real photo sequence created by an
            // earlier smoke fixture: delayed Fit refinement must not
            // start ShowViewerImage and clear the synthetic image info.
            var viewerSequenceForFixture = viewerType.GetField("_viewerSequence", reflectFlags)!;
            var previousViewerSequence = viewerSequenceForFixture.GetValue(window);
            var fitField = viewerType.GetField("_viewerFitToScreen", reflectFlags)!;
            var zoomField = viewerType.GetField("_viewerZoomPercent", reflectFlags)!;
            var fullscreenField = viewerType.GetField("_viewerFullscreenWindow", reflectFlags)!;
            var toggleFullscreen = viewerType.GetMethod("ViewerToggleFullscreen", reflectFlags)!;
            var leaveFullscreen = viewerType.GetMethod("LeaveViewerFullscreen", reflectFlags)!;
            var applyLayout = viewerType.GetMethod("ApplyViewerImageLayout", reflectFlags)!;
            var panel = (FrameworkElement?)window.FindName("PhotoViewerPanel")
                ?? throw new Exception("Viewer panel missing.");
            var viewerScroller = (ScrollViewer?)window.FindName("PhotoViewerScroller")
                ?? throw new Exception("Viewer scroller missing.");
            var viewerImage = (Image?)window.FindName("PhotoViewerImage")
                ?? throw new Exception("Viewer image missing.");
            var viewerPanelGrid = (Grid)panel;
            var comparisonPanel = (Grid?)window.FindName("ComparisonPanel")
                ?? throw new Exception("Comparison panel missing.");
            var galleryViewerBackground = ((ScrollViewer)window.FindName("BrowseScrollViewer")!).Background;
            if (!ReferenceEquals(viewerPanelGrid.Background, galleryViewerBackground) ||
                !ReferenceEquals(comparisonPanel.Background, galleryViewerBackground))
                throw new Exception("Viewer and comparison empty areas must use the real gallery background.");
            Console.WriteLine("PASS: Viewer and comparison use gallery background without fixed black bars.");
            try
            {
                viewerSequenceForFixture.SetValue(window, null);
                viewerOpenField.SetValue(window, true);
                viewerRefinedField.SetValue(window, true); // Synthetic bitmap represents a completed refined decode.
                viewerInfoField.SetValue(window, new PhotoViewerImageInfo(
                    999, @"C:\synthetic\no-file.jpg", "no-file.jpg", 4000, 1000));
                panel.Visibility = Visibility.Visible;
                // A durable image save must NEVER block gallery navigation.
                // Alpha.163 separates the pre-commit acceptance state from
                // the accepted job. Exercise both, with an actual edit draft.
                var editPending = viewerType.GetField("_cropSavePending", reflectFlags)!;
                var acceptedEdits = (HashSet<long>)viewerType.GetField(
                    "_pendingEditImageIds", reflectFlags)!.GetValue(window)!;
                var pendingReturn = viewerType.GetField(
                    "_returnToGalleryAfterEditAdmission", reflectFlags)!;
                var draftField = viewerType.GetField("_photoEditSession", reflectFlags)!;
                var confirmEditorExit = viewerType.GetMethod("ConfirmCropExit", reflectFlags)!;
                var closeAfterSave = viewerType.GetMethod("ClosePhotoViewer", reflectFlags)!;
                var oldDraft = draftField.GetValue(window);
                // PhotoEditSession.Render requires at least 16 pixels on each
                // axis; use an opaque, valid image to exercise the real editor.
                const int draftSize = 32;
                var draftBytes = Enumerable.Repeat((byte)128, draftSize * draftSize * 4).ToArray();
                for (var i = 3; i < draftBytes.Length; i += 4) draftBytes[i] = 255;
                var draftPixels = BitmapSource.Create(draftSize, draftSize, 96, 96,
                    PixelFormats.Bgra32, null, draftBytes, draftSize * 4);
                var pendingDraft = new PhotoEditSession(999, draftPixels);
                pendingDraft.CommitDraft(new PhotoEditStep("brightness", Amount: .2));
                if (!pendingDraft.HasChanges)
                    throw new Exception("Save-navigation fixture failed to create an actual edit.");
                draftField.SetValue(window, pendingDraft);
                editPending.SetValue(window, true);
                try
                {
                    if ((bool)confirmEditorExit.Invoke(window, null)! ||
                        !ReferenceEquals(draftField.GetValue(window), pendingDraft))
                        throw new Exception("Unaccepted image save discarded its recoverable draft.");
                    closeAfterSave.Invoke(window, null);
                    if (pendingReturn.GetValue(window) is not true ||
                        viewerOpenField.GetValue(window) is not true ||
                        !ReferenceEquals(draftField.GetValue(window), pendingDraft))
                        throw new Exception("Gallery return during admission was not retained safely.");
                    // Model the actual accepted state, not the preflight flag.
                    // Keep the original assertion that a running write cannot
                    // prevent viewer-to-gallery navigation.
                    editPending.SetValue(window, false);
                    acceptedEdits.Add(999);
                    if (!(bool)confirmEditorExit.Invoke(window, null)! ||
                        draftField.GetValue(window) is not null)
                        throw new Exception("Gallery navigation is blocked by an accepted image save.");
                }
                finally
                {
                    acceptedEdits.Remove(999);
                    editPending.SetValue(window, false);
                    pendingReturn.SetValue(window, false);
                    draftField.SetValue(window, oldDraft);
                }
                Console.WriteLine(
                    "PASS: Unaccepted edit retains its draft; accepted Save/Copy never blocks gallery navigation.");
                Flush(window);

                // A real before/after is allowed only for an UNSAVED
                // changed editing session. An Undo badge or a previous
                // external session must never enable this toolbar.
                var editStateFixture = viewerType.GetField(
                    "_photoEditSession", reflectFlags)!;
                var oldEditSessionFixture = editStateFixture.GetValue(window);
                var oldViewerInfo = viewerInfoField.GetValue(window);
                var oldViewerPixels = viewerImage.Source;
                var originalData = new byte[120 * 80 * 4];
                for (var i = 0; i < originalData.Length; i += 4)
                {
                    originalData[i] = originalData[i + 1] = originalData[i + 2] = (byte)(32 + (i / 4) % 192);
                    originalData[i + 3] = 255;
                }
                var originalPixels = BitmapSource.Create(120, 80, 96, 96,
                    PixelFormats.Bgra32, null, originalData, 120 * 4);
                bool SameComparisonPixels(ImageSource? left, ImageSource? right)
                {
                    if (left is not BitmapSource l || right is not BitmapSource r ||
                        l.PixelWidth != r.PixelWidth || l.PixelHeight != r.PixelHeight) return false;
                    var stride = l.PixelWidth * 4;
                    var lp = new byte[stride * l.PixelHeight];
                    var rp = new byte[lp.Length];
                    new FormatConvertedBitmap(l, PixelFormats.Bgra32, null, 0).CopyPixels(lp, stride, 0);
                    new FormatConvertedBitmap(r, PixelFormats.Bgra32, null, 0).CopyPixels(rp, stride, 0);
                    return lp.SequenceEqual(rp);
                }
                var editedPixels = BitmapSource.Create(121, 81, 96, 96,
                    PixelFormats.Bgra32, null, new byte[121 * 81 * 4], 121 * 4);
                var showComparison = viewerType.GetMethod(
                    "ShowEditComparisonAsync", reflectFlags)!;
                var resetComparison = viewerType.GetMethod(
                    "ResetEditComparison", reflectFlags)!;
                var updateComparison = viewerType.GetMethod(
                    "UpdateEditComparisonAvailability", reflectFlags)!;
                var compareMode = viewerType.GetNestedType("EditCompareMode",
                    System.Reflection.BindingFlags.NonPublic)!;
                var side = (Grid)window.FindName("EditCompareSidePanel")!;
                var swipe = (Grid)window.FindName("EditCompareSwipePanel")!;
                var beforeImage = (Image)window.FindName("EditCompareSwipeOriginal")!;
                var afterImage = (Image)window.FindName("EditCompareSwipeEdited")!;
                var compareSide = (Button)window.FindName("EditCompareSideButton")!;
                var compareSplit = (Button)window.FindName("EditCompareSplitButton")!;
                var compareSingle = (Button)window.FindName("EditCompareSingleButton")!;
                var editControls = viewerType.GetMethod("UpdateEditControls", reflectFlags)!;
                var internalTabs = (TabControl)window.FindName("EditorToolTabs")!;
                var internalTools = (WrapPanel)window.FindName("ViewerToolsList")!;
                var internalAuto = (StackPanel)window.FindName("ViewerAutoToolsList")!;
                var externalTools = (WrapPanel)window.FindName("ExternalEditorToolsList")!;
                try
                {
                    // Noneditable PSD still offers configured external apps,
                    // but NO ghosted internal tools. Switching back to an
                    // editable JPEG restores them without restarting PCasa.
                    viewerInfoField.SetValue(window, new PhotoViewerImageInfo(
                        999, @"C:\synthetic\portrait.psd", "portrait.psd", 120, 180));
                    editControls.Invoke(window, null);
                    if (internalTabs.Visibility != Visibility.Collapsed ||
                        internalTools.Visibility != Visibility.Collapsed ||
                        internalAuto.Visibility != Visibility.Collapsed ||
                        externalTools.Visibility == Visibility.Collapsed)
                        throw new Exception(
                            "Unsupported PSD displayed disabled internal editor tools.");
                    viewerInfoField.SetValue(window, oldViewerInfo);
                    viewerRefinedField.SetValue(window, false);
                    editControls.Invoke(window, null);
                    if (internalTabs.IsEnabled || ((StackPanel)window.FindName("ViewerPanelLight")!).IsEnabled)
                        throw new Exception("Thumbnail-only preview allowed image editing.");
                    viewerRefinedField.SetValue(window, true);
                    editControls.Invoke(window, null);
                    if (internalTabs.Visibility != Visibility.Visible ||
                        internalTools.Visibility != Visibility.Visible ||
                        internalAuto.Visibility != Visibility.Visible)
                        throw new Exception(
                            "Editable JPEG failed to show internal editor tools again.");
                    Console.WriteLine(
                        "PASS: Internal edit tools vanish for PSD and return for editable JPEG.");
                    // A Topaz transaction must not hide tabs or the tools
                    // while an editable JPEG remains the current picture.
                    var externalField = viewerType.GetField(
                        "_externalEditReview", reflectFlags)!;
                    var externalType = viewerType.GetNestedType(
                        "ExternalEditReview",
                        System.Reflection.BindingFlags.NonPublic)!;
                    var externalCtor = externalType.GetConstructors(
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance).Single();
                    var originalExternal = externalField.GetValue(window);
                    try
                    {
                        var snapshot = new ExternalEditSnapshot(
                            Guid.NewGuid(), @"C:\synthetic\photo.jpg",
                            @"C:\synthetic\topaz-work\photo.jpg",
                            "", 1024, DateTime.UtcNow, DateTime.UtcNow, []);
                        var review = externalCtor.Invoke(
                            [snapshot, 999L, "Topaz", false]);
                        externalField.SetValue(window, review);
                        editControls.Invoke(window, null);
                        if (internalTabs.Visibility != Visibility.Visible ||
                            internalTools.Visibility != Visibility.Visible ||
                            internalAuto.Visibility != Visibility.Visible ||
                            internalTabs.IsEnabled)
                            throw new Exception(
                                "Topaz launch hid JPEG edit tools or allowed conflicting edits.");
                        // After a real external result has arrived and PCasa
                        // has displayed those pixels, Crop and other internal
                        // tools must edit that PENDING result before Save/Copy.
                        // A missing preview must not edit the old original.
                        var resultProp = externalType.GetProperty("ResultPath")!;
                        var readyProp = externalType.GetProperty("Ready")!;
                        var previewProp = externalType.GetProperty("PreviewReady")!;
                        var busyProp = externalType.GetProperty("Busy")!;
                        resultProp.SetValue(review, @"C:\synthetic\topaz-work\result.jpg");
                        readyProp.SetValue(review, true);
                        editControls.Invoke(window, null);
                        if (internalTabs.IsEnabled)
                            throw new Exception(
                                "An unrendered Topaz result unlocked internal edits on the old original.");
                        previewProp.SetValue(review, true);
                        editControls.Invoke(window, null);
                        if (!internalTabs.IsEnabled)
                            throw new Exception(
                                "A displayed Topaz result failed to unlock internal crop.");
                        busyProp.SetValue(review, true);
                        editControls.Invoke(window, null);
                        if (internalTabs.IsEnabled)
                            throw new Exception(
                                "Busy external Save allowed conflicting internal changes.");
                        externalField.SetValue(window, null);
                        editControls.Invoke(window, null);
                        if (internalTabs.Visibility != Visibility.Visible ||
                            internalTools.Visibility != Visibility.Visible ||
                            !internalTabs.IsEnabled)
                            throw new Exception(
                                "Returning from Topaz failed to restore JPEG edit tools.");
                        // Exercise the real discard action on a private external
                        // workspace while the single-image viewer remains open.
                        var stopRoot=Path.Combine(Path.GetTempPath(),"pcasa-stop-relaunch-"+Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(stopRoot);
                        var refreshOwner=viewerType.GetField("_externalReviewRefreshOwner",reflectFlags)!;
                        var releaseRefresh=viewerType.GetMethod("ReleaseExternalReviewRefresh",reflectFlags)!;
                        var refreshing=viewerType.GetProperty("_externalReviewRefreshing",reflectFlags)!;
                        var oldRefreshOwner=refreshOwner.GetValue(window);
                        try
                        {
                            using var exchange=ExternalEditTransaction.UseTestDirectory(Path.Combine(stopRoot,"exchange"));
                            var originalPath=Path.Combine(stopRoot,"same.jpg");
                            using(var output=File.Create(originalPath))
                            {
                                var encoder=new JpegBitmapEncoder();
                                encoder.Frames.Add(BitmapFrame.Create(originalPixels));
                                encoder.Save(output);
                            }
                            var stopFixtureOriginalBytes=File.ReadAllBytes(originalPath);
                            var live=ExternalEditTransaction.Begin(originalPath);
                            var liveReview=externalCtor.Invoke([live,999L,"Topaz",false]);
                            externalType.GetProperty("Combined")!.SetValue(liveReview,true);
                            readyProp.SetValue(liveReview,true);
                            externalField.SetValue(window,liveReview);
                            refreshOwner.SetValue(window,liveReview); // old activation still unwinding
                            var originalInfo=viewerInfoField.GetValue(window);
                            editStateFixture.SetValue(window,new PhotoEditSession(999,originalPixels));
                            viewerImage.Source=editedPixels;
                            var discard=(Task<bool>)viewerType.GetMethod("DiscardExternalSessionAsync",reflectFlags)!
                                .Invoke(window,[live.Id,false])!;
                            Until(window,()=>discard.IsCompleted,"External stop waited on an unrelated catalog refresh.");
                            if(!discard.GetAwaiter().GetResult() || externalField.GetValue(window) is not null ||
                               refreshing.GetValue(window) is true || viewerRefinedField.GetValue(window) is not true ||
                               !ReferenceEquals(viewerInfoField.GetValue(window),originalInfo) ||
                               !SameComparisonPixels(viewerImage.Source,originalPixels) ||
                               !stopFixtureOriginalBytes.SequenceEqual(File.ReadAllBytes(originalPath)) ||
                               ExternalEditTransaction.FindPending() is not null)
                                throw new Exception("Stop failed to restore the current original and release the external workspace.");
                            // The identical source may now be staged again. An
                            // old activation completion cannot unlock/clear
                            // the new review's independent refresh ownership.
                            var next=ExternalEditTransaction.Begin(originalPath);
                            try
                            {
                                var nextReview=externalCtor.Invoke([next,999L,"Topaz",false]);
                                externalField.SetValue(window,nextReview);
                                refreshOwner.SetValue(window,nextReview);
                                releaseRefresh.Invoke(window,[liveReview]);
                                if(refreshing.GetValue(window) is not true)
                                    throw new Exception("Retired external activation corrupted the new session.");
                            }
                            finally
                            {
                                ExternalEditTransaction.Commit(next,null,ExternalEditDecision.Cancel);
                                externalField.SetValue(window,null);
                            }
                        }
                        finally
                        {
                            refreshOwner.SetValue(window,oldRefreshOwner);
                            externalField.SetValue(window,null);
                            editStateFixture.SetValue(window,null);
                            try { Directory.Delete(stopRoot,true); } catch(IOException) { }
                        }
                        Console.WriteLine("PASS: Real external discard retains viewer original and permits immediate same-source relaunch.");
                    }
                    finally
                    {
                        externalField.SetValue(window, originalExternal);
                        editControls.Invoke(window, null);
                    }
                    Console.WriteLine(
                        "PASS: Topaz does not hide internal tools and restores access after return.");

                    // The splitter's vertical marker extends ABOVE and
                    // BELOW its enclosing rectangle, unlike the adjacent
                    // two-pane symbol. WPF path bounds are checked directly.
                    var splitCanvas = (Canvas)compareSplit.Content;
                    var glyph = splitCanvas.Children.OfType<System.Windows.Shapes.Path>().Single();
                    if (glyph.Data.Bounds.Top >= 3.5 ||
                        glyph.Data.Bounds.Bottom <= 16.5)
                        throw new Exception(
                            "Slider icon divider does not extend outside its frame.");
                    editStateFixture.SetValue(window, null);
                    updateComparison.Invoke(window, null);
                    if (compareSingle.IsEnabled || compareSide.IsEnabled ||
                        compareSplit.IsEnabled ||
                        compareSingle.Visibility != Visibility.Collapsed ||
                        compareSide.Visibility != Visibility.Collapsed ||
                        compareSplit.Visibility != Visibility.Collapsed)
                        throw new Exception(
                            "A saved image must HIDE every comparison icon outside a pending edit.");
                    var edit = new PhotoEditSession(999, originalPixels);
                    // PhotoEditSession intentionally DECOUPLES its original
                    // pixels from the source BitmapSource/decoder. The split
                    // must use that immutable session source, not the same
                    // object reference that created the session.
                    var actualBefore = edit.Original;
                    var originalBytes = new byte[originalPixels.PixelWidth *
                        originalPixels.PixelHeight * 4];
                    var beforeBytes = new byte[actualBefore.PixelWidth *
                        actualBefore.PixelHeight * 4];
                    originalPixels.CopyPixels(originalBytes,
                        originalPixels.PixelWidth * 4, 0);
                    actualBefore.CopyPixels(beforeBytes,
                        actualBefore.PixelWidth * 4, 0);
                    if (actualBefore.PixelWidth != originalPixels.PixelWidth ||
                        actualBefore.PixelHeight != originalPixels.PixelHeight ||
                        !originalBytes.SequenceEqual(beforeBytes))
                        throw new Exception(
                            "Edit session detached the wrong original pixels.");
                    // Exercise actual slider and button events, not a direct
                    // UpdateEditControls invocation after changing the draft.
                    // Both Save variants must be enabled BEFORE Apply.
                    {
                        var beginStraighten = viewerType.GetMethod("BeginStraighten", reflectFlags)!;
                        var leaveStraighten = viewerType.GetMethod("LeaveStraighten", reflectFlags)!;
                        var straightenActive = viewerType.GetField("_straightenActive", reflectFlags)!;
                        var angleSlider = (Slider)window.FindName("StraightenAngleSlider")!;
                        var applyDraft = (Button)window.FindName("CropApplyButton")!;
                        var cancelDraft = (Button)window.FindName("ViewerToolCancelButton")!;
                        var saveDraft = (Button)window.FindName("CropSaveButton")!;
                        var copyDraft = (Button)window.FindName("CropSaveCopyButton")!;
                        var quarterTurn = (Button)window.FindName("StraightenRightButton")!;
                        var rotationEdit = new PhotoEditSession(999, originalPixels);
                        editStateFixture.SetValue(window, rotationEdit);
                        viewerImage.Source = originalPixels;
                        bool AllEnabled() => applyDraft.IsEnabled && cancelDraft.IsEnabled &&
                            saveDraft.IsEnabled && copyDraft.IsEnabled;
                        bool AllDisabled() => !applyDraft.IsEnabled && !cancelDraft.IsEnabled &&
                            !saveDraft.IsEnabled && !copyDraft.IsEnabled;
                        try
                        {
                            beginStraighten.Invoke(window, null);
                            if (!AllDisabled())
                                throw new Exception("Unchanged straighten draft enabled write actions.");
                            if(angleSlider.Minimum!=-45||angleSlider.Maximum!=45)
                                throw new Exception("Full straighten range must be available by default.");
                            angleSlider.Value = 45;
                            if(viewerType.GetField("_straightenAngle",reflectFlags)!.GetValue(window) is not double fullAngle||fullAngle!=-45)
                                throw new Exception("Full straighten range was clamped.");
                            angleSlider.Value = 31.5;
                            if (viewerType.GetField("_straightenAngle",reflectFlags)!.GetValue(window) is not double previewAngle||previewAngle!=-10)
                                throw new Exception("Straighten slider direction is not reversed in the live preview.");
                            if (!AllEnabled() || rotationEdit.HasChanges || !compareSplit.IsEnabled)
                                throw new Exception("Straighten slider did not unlock live decisions.");
                            angleSlider.Value = 0;
                            if (!AllDisabled() || compareSplit.IsEnabled)
                                throw new Exception("Zero straighten angle left stale draft decisions.");
                            quarterTurn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (!AllEnabled())
                                throw new Exception("Quarter-turn did not unlock live decisions.");
                            cancelDraft.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (straightenActive.GetValue(window) is not true ||
                                angleSlider.Value != 0 || rotationEdit.HasChanges || !AllDisabled())
                                throw new Exception("Cancel did not reset straighten while retaining its tool.");
                            angleSlider.Value = -45;
                            applyDraft.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (rotationEdit.AppliedSteps.Count != 1 ||
                                rotationEdit.AppliedSteps[0].Degrees != 45 ||
                                applyDraft.IsEnabled || cancelDraft.IsEnabled ||
                                !saveDraft.IsEnabled || !copyDraft.IsEnabled)
                                throw new Exception("Straighten Apply did not commit exactly one rotation and unlock Save/Copy.");
                        }
                        finally
                        {
                            if (straightenActive.GetValue(window) is true)
                                leaveStraighten.Invoke(window, null);
                            editStateFixture.SetValue(window, null);
                            viewerImage.Source = originalPixels;
                            editControls.Invoke(window, null);
                        }
                        Console.WriteLine("PASS: Straighten slider and quarter turns update all decision buttons; Cancel stays in tool and Apply commits once.");
                    }
                    // A real-time adjustment is already comparable before
                    // it is accepted into Undo history or saved to disk.
                    var advancedActive = viewerType.GetField(
                        "_advancedToneActive", reflectFlags)!;
                    var leaveTone = viewerType.GetMethod("LeaveAdvancedTone", reflectFlags)!;
                    var light = (Slider)window.FindName("BrightnessSlider")!;
                    var shadow = (Slider)window.FindName("ShadowsSlider")!;
                    var detail = (Slider)window.FindName("DenoiseLumaSlider")!;
                    var applyTone = (Button)window.FindName("CropApplyButton")!;
                    var cancelTone = (Button)window.FindName("ViewerToolCancelButton")!;
                    var toneDraft = new PhotoEditSession(999, originalPixels);
                    try
                    {
                        editStateFixture.SetValue(window, toneDraft);
                        viewerImage.Source = originalPixels;
                        light.Value = 1.5;
                        shadow.Value = .25;
                        detail.Value = .35;
                        if (light.Value != 1.5 || shadow.Value != .25 || detail.Value != .35 ||
                            !applyTone.IsEnabled || toneDraft.HasChanges)
                            throw new Exception("Changing tone sliders discarded another slider or committed prematurely.");
                        updateComparison.Invoke(window, null);
                        if (!compareSplit.IsEnabled || compareSplit.Visibility != Visibility.Visible)
                            throw new Exception("Live grouped tone draft had no comparison.");
                        var liveTask = (Task)showComparison.Invoke(window,
                            [Enum.Parse(compareMode, "Split")])!;
                        Until(window, () => liveTask.IsCompleted, "Live grouped comparison did not render.");
                        liveTask.GetAwaiter().GetResult();
                        Flush(window);
                        if (swipe.Visibility != Visibility.Visible || afterImage.Source is null)
                            throw new Exception("Live grouped comparison lost its before/after pair.");
                        resetComparison.Invoke(window, null);
                        applyTone.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (toneDraft.AppliedSteps.Count != 1 ||
                            toneDraft.AppliedSteps[0].ToneSteps?.Length != 3 ||
                            light.Value != 0 || shadow.Value != 0 || detail.Value != 0)
                            throw new Exception("Apply did not commit all tone sliders as one step.");
                        light.Value = -.5;
                        shadow.Value = .2;
                        cancelTone.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (light.Value != 0 || shadow.Value != 0 || toneDraft.AppliedSteps.Count != 1)
                            throw new Exception("Cancel changed committed tone history.");
                    }
                    finally
                    {
                        if (advancedActive.GetValue(window) is true) leaveTone.Invoke(window, null);
                        editStateFixture.SetValue(window, edit);
                        viewerImage.Source = originalPixels;
                    }
                    Console.WriteLine("PASS: Combined tone sliders, live comparison, one Apply and Cancel.");

                    // The initial crop uses the full extent; switching aspect
                    // orientation twice must restore a manually adjusted mask.
                    var beginCropDraft = viewerType.GetMethod("BeginCrop", reflectFlags)!;
                    var endCropDraft = viewerType.GetMethod("EndCrop", reflectFlags)!;
                    var maskField = viewerType.GetField("_cropRect", reflectFlags)!;
                    var cropActiveField = viewerType.GetField("_cropActive", reflectFlags)!;
                    var ratioButtons = (Panel)window.FindName("CropAspectButtons")!;
                    var horizontalCrop = (Button)window.FindName("CropHorizontalButton")!;
                    var verticalCrop = (Button)window.FindName("CropVerticalButton")!;
                    try
                    {
                        editStateFixture.SetValue(window, new PhotoEditSession(999, originalPixels));
                        viewerImage.Source = originalPixels;
                        beginCropDraft.Invoke(window, null);
                        if ((Rect)maskField.GetValue(window)! != new Rect(0, 0, 1, 1))
                            throw new Exception("Initial crop does not include the entire image.");
                        var wideCrop = ratioButtons.Children.OfType<Button>()
                            .Single(button => Equals(button.Tag, "16:9"));
                        wideCrop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var wideMask = (Rect)maskField.GetValue(window)!;
                        var sourceAspect = originalPixels.PixelWidth / (double)originalPixels.PixelHeight;
                        if (Math.Abs(wideMask.Width / wideMask.Height * sourceAspect - 16d / 9) > .000001 ||
                            Math.Abs(Math.Max(wideMask.Width, wideMask.Height) - 1) > .000001)
                            throw new Exception("Fixed-aspect crop is not maximal.");
                        var adjustedMask = new Rect(.1, .1, wideMask.Width * .7, wideMask.Height * .7);
                        maskField.SetValue(window, adjustedMask);
                        verticalCrop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var verticalMask = (Rect)maskField.GetValue(window)!;
                        if (Math.Abs(verticalMask.Width / verticalMask.Height * sourceAspect - 9d / 16) > .000001 ||
                            Math.Abs(Math.Max(verticalMask.Width, verticalMask.Height) - 1) > .000001)
                            throw new Exception("Initial portrait crop is not maximal.");
                        horizontalCrop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if ((Rect)maskField.GetValue(window)! != adjustedMask)
                            throw new Exception("Crop orientation did not restore the exact adjusted mask.");
                        verticalCrop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if ((Rect)maskField.GetValue(window)! != verticalMask)
                            throw new Exception("Crop orientation did not restore the portrait mask.");
                    }
                    finally
                    {
                        if (cropActiveField.GetValue(window) is true) endCropDraft.Invoke(window, null);
                        editStateFixture.SetValue(window, edit);
                        viewerImage.Source = originalPixels;
                        editControls.Invoke(window, null);
                    }
                    Console.WriteLine("PASS: Maximal crop and exact orientation round trip.");


                    edit.Apply(new PhotoEditStep("contrast", Amount: 0.25));
                    editStateFixture.SetValue(window, edit);
                    var expectedEdited = edit.Render();
                    if (SameComparisonPixels(expectedEdited, actualBefore))
                        throw new Exception("Comparison fixture did not change any pixels.");
                    // Deliberately inject a stale, differently sized viewer bitmap.
                    // Comparison must prefer the authoritative edit history.
                    viewerImage.Source = editedPixels;
                    updateComparison.Invoke(window, null);
                    if (!compareSide.IsEnabled || !compareSplit.IsEnabled ||
                        compareSingle.Visibility != Visibility.Visible ||
                        compareSide.Visibility != Visibility.Visible ||
                        compareSplit.Visibility != Visibility.Visible)
                        throw new Exception("Actual unsaved edit did not SHOW comparison icons.");
                    // Alpha.47 computes the geometrically aligned original on
                    // a worker. Blocking this STA dispatcher on GetResult()
                    // deadlocks the UI continuation and times out CI.
                    var initialSplitTask = (Task)showComparison.Invoke(window,
                        [Enum.Parse(compareMode, "Split")])!;
                    Until(window, () => initialSplitTask.IsCompleted,
                        "Split comparison did not finish rendering.");
                    initialSplitTask.GetAwaiter().GetResult();
                    Flush(window);
                    if (side.Visibility != Visibility.Collapsed ||
                        swipe.Visibility != Visibility.Visible ||
                        swipe.ActualWidth < 50 ||
                        !ReferenceEquals(beforeImage.Source, actualBefore) ||
                        !SameComparisonPixels(afterImage.Source, expectedEdited))
                        throw new Exception(
                            "Split mode silently switched to side-by-side or loaded incorrect pixels.");
                    var thumb = (System.Windows.Controls.Primitives.Thumb)
                        window.FindName("EditCompareSplitHandle")!;
                    if (thumb.Width < 20 || thumb.Width > 28 ||
                        thumb.Cursor != System.Windows.Input.Cursors.SizeWE)
                        throw new Exception(
                            "Split divider must expose a narrow invisible hit zone with the native horizontal resize cursor, not a separate visible grip.");
                    var pointerToFraction = viewerType.GetMethod(
                        "SplitFractionForPointer",
                        reflectFlags | System.Reflection.BindingFlags.Static)!;
                    double FromPointer(double pointerX, double grab,
                        double viewport, double image, double zoom, double pan) =>
                        (double)pointerToFraction.Invoke(null,
                            [pointerX, grab, viewport, image, zoom, pan])!;
                    if (Math.Abs(FromPointer(390, 10, 1000, 600, 1, 0) - .30) > .001 ||
                        Math.Abs(FromPointer(270, 10, 1000, 600, 2, 0) - .30) > .001 ||
                        Math.Abs(FromPointer(-1000, 0, 1000, 600, 1, 0) - .02) > .001 ||
                        Math.Abs(FromPointer(2000, 0, 1000, 600, 1, 0) - .98) > .001)
                        throw new Exception(
                            "Captured splitter coordinates must be normalized in the IMAGE, never the viewport.");
                    var dividerFraction = viewerType.GetField(
                        "_editCompareSplitFraction", reflectFlags)!;
                    dividerFraction.SetValue(window, .37d);
                    fitField.SetValue(window, true);
                    var recomputeGeometry = viewerType.GetMethod(
                        "UpdateEditComparisonZoom", reflectFlags)!;
                    recomputeGeometry.Invoke(window, null);
                    Flush(window);
                    var dividerFitX = Canvas.GetLeft(thumb);
                    var fitPercent = (double)viewerType.GetField(
                        "_editCompareFitPercent", reflectFlags)!.GetValue(window)!;
                    var currentZoom = (double)viewerType.GetMethod(
                        "CurrentViewerZoomPercent", reflectFlags)!
                        .Invoke(window, null)!;
                    if (Math.Abs(fitPercent - currentZoom) > .001)
                        throw new Exception(
                            "Comparison Fit zoom incorrectly used the hidden single-view scroller.");
                    var fitFrameWidth = ((Grid)window.FindName(
                        "EditCompareImageFrame")!).Width;
                    var fitClip = beforeImage.Clip as RectangleGeometry;
                    if (fitClip is null ||
                        Math.Abs(fitClip.Rect.Width - .37 * fitFrameWidth) > .5)
                        throw new Exception("Fitted picture clip is not in image coordinates.");
                    fitField.SetValue(window, false);
                    zoomField.SetValue(window, 220d);
                    recomputeGeometry.Invoke(window, null);
                    Flush(window);
                    var dividerZoomX = Canvas.GetLeft(thumb);
                    var zoomClip = beforeImage.Clip as RectangleGeometry;
                    var currentFactor = (double)viewerType.GetField(
                        "_editCompareZoomFactor", reflectFlags)!.GetValue(window)!;
                    var panX = (double)viewerType.GetField(
                        "_editComparePanX", reflectFlags)!.GetValue(window)!;
                    var expectedScreenX = swipe.ActualWidth / 2 + panX +
                        (.37 - .5) * fitFrameWidth * currentFactor - thumb.Width / 2;
                    if (zoomClip is null ||
                        Math.Abs(zoomClip.Rect.Width - .37 * fitFrameWidth) > .5 ||
                        Math.Abs(dividerZoomX - expectedScreenX) > .5 ||
                        Math.Abs(dividerZoomX - dividerFitX) < 1 ||
                        dividerZoomX < -thumb.Width ||
                        dividerZoomX > swipe.ActualWidth + thumb.Width ||
                        thumb.Height > swipe.ActualHeight + 1)
                        throw new Exception(
                            "Zoom moved the divider away from its image coordinate or hid its handle.");
                    fitField.SetValue(window, true);
                    recomputeGeometry.Invoke(window, null);
                    Flush(window);
                    if (Math.Abs(Canvas.GetLeft(thumb) - dividerFitX) > .5 ||
                        Math.Abs((double)dividerFraction.GetValue(window)! - .37d) > .001)
                        throw new Exception(
                            "Returning to Fit changed the picture-relative splitter position.");
                    Console.WriteLine(
                        "PASS: Splitter follows photo X through Fit/zoom/pan and stays reachable.");
                    // Side-by-side must not let a zoomed original paint over
                    // the edited image: each image has a separately clipped
                    // half-width visual parent.
                    var sideBySideTask = (Task)showComparison.Invoke(window,
                        [Enum.Parse(compareMode, "SideBySide")])!;
                    Until(window, () => sideBySideTask.IsCompleted,
                        "Side-by-side comparison did not finish rendering.");
                    sideBySideTask.GetAwaiter().GetResult();
                    Flush(window);
                    var sideBefore = (Image)window.FindName("EditCompareSideOriginal")!;
                    var sideAfter = (Image)window.FindName("EditCompareSideEdited")!;
                    if (side.Visibility != Visibility.Visible ||
                        swipe.Visibility != Visibility.Collapsed ||
                        sideBefore.Source is null || sideAfter.Source is null ||
                        sideBefore.Parent is not Grid originalHalf ||
                        sideAfter.Parent is not Grid editedHalf ||
                        !originalHalf.ClipToBounds || !editedHalf.ClipToBounds ||
                        originalHalf.ActualWidth <= 0 || editedHalf.ActualWidth <= 0)
                        throw new Exception(
                            "Side-by-side shows only one image or allows either image to cover its neighbor.");
                    var returnSplitTask = (Task)showComparison.Invoke(window,
                        [Enum.Parse(compareMode, "Split")])!;
                    Until(window, () => returnSplitTask.IsCompleted,
                        "Returning to split comparison did not finish rendering.");
                    returnSplitTask.GetAwaiter().GetResult();
                    Flush(window);
                    var firstBounds = beforeImage.TransformToAncestor(swipe)
                        .TransformBounds(new Rect(new Point(0, 0), beforeImage.RenderSize));
                    var secondBounds = afterImage.TransformToAncestor(swipe)
                        .TransformBounds(new Rect(new Point(0, 0), afterImage.RenderSize));
                    if (Math.Abs(firstBounds.Left - secondBounds.Left) > 0.5 ||
                        Math.Abs(firstBounds.Top - secondBounds.Top) > 0.5 ||
                        Math.Abs(firstBounds.Width - secondBounds.Width) > 0.5 ||
                        Math.Abs(firstBounds.Height - secondBounds.Height) > 0.5)
                        throw new Exception(
                            $"Split frames diverged in WPF layout: before={firstBounds}; " +
                            $"after={secondBounds}; viewport={swipe.ActualWidth}x{swipe.ActualHeight}.");
                    if (beforeImage.Clip is not RectangleGeometry clip ||
                        clip.Rect.Width <= 0 || clip.Rect.Width >= swipe.ActualWidth)
                        throw new Exception(
                            "Split did not expose the original with a clipped divider.");
                    // Undo keeps zoom while there are accepted edits.
                    // Undo of the LAST effect exits comparison to single
                    // view and hides its icons; Redo re-enables them.
                    var comparePanXField = viewerType.GetField(
                        "_editComparePanX", reflectFlags)!;
                    var comparePanYField = viewerType.GetField(
                        "_editComparePanY", reflectFlags)!;
                    var updateCompareZoom = viewerType.GetMethod(
                        "UpdateEditComparisonZoom", reflectFlags)!;
                    comparePanXField.SetValue(window, 135d);
                    comparePanYField.SetValue(window, -240d);
                    fitField.SetValue(window, true);
                    updateCompareZoom.Invoke(window, null);
                    Flush(window);
                    if (Math.Abs((double)comparePanXField.GetValue(window)!) > .01 ||
                        Math.Abs((double)comparePanYField.GetValue(window)!) > .01)
                        throw new Exception(
                            "Fit-to-window retained stale pan translation in split comparison.");
                    var editModeField = viewerType.GetField(
                        "_editCompareMode", reflectFlags)!;
                    var splitFractionField = viewerType.GetField(
                        "_editCompareSplitFraction", reflectFlags)!;
                    var moveHistory = viewerType.GetMethod(
                        "MoveEditHistory", reflectFlags)!;
                    fitField.SetValue(window, false);
                    zoomField.SetValue(window, 175d);
                    splitFractionField.SetValue(window, .32d);
                    edit.Apply(new PhotoEditStep("brightness", Amount: .2));
                    viewerImage.Source = edit.Render();
                    editControls.Invoke(window, null);
                    Flush(window);
                    moveHistory.Invoke(window, [-1]);
                    Flush(window);
                    if (Convert.ToString(editModeField.GetValue(window)) != "Split" ||
                        swipe.Visibility != Visibility.Visible ||
                        Math.Abs((double)zoomField.GetValue(window)! - 175d) > .01 ||
                        Math.Abs((double)splitFractionField.GetValue(window)! - .32d) > .001 ||
                        !SameComparisonPixels(afterImage.Source, viewerImage.Source))
                        throw new Exception(
                            "Undo changed zoom/split mode or retained stale After pixels.");
                    moveHistory.Invoke(window, [-1]);
                    Flush(window);
                    if (edit.HasChanges ||
                        Convert.ToString(editModeField.GetValue(window)) != "Single" ||
                        swipe.Visibility != Visibility.Collapsed ||
                        compareSplit.Visibility != Visibility.Collapsed ||
                        Math.Abs((double)zoomField.GetValue(window)! - 175d) > .01)
                        throw new Exception(
                            "Undo of last effect must close comparison and hide its buttons.");
                    moveHistory.Invoke(window, [1]);
                    Flush(window);
                    if (Convert.ToString(editModeField.GetValue(window)) != "Single" ||
                        compareSplit.Visibility != Visibility.Visible ||
                        afterImage.Source is not null ||
                        !SameComparisonPixels(viewerImage.Source, edit.Render()))
                        throw new Exception(
                            "Redo must show comparison controls without reviving an old mode.");
                    Console.WriteLine(
                        "PASS: Undo to original hides comparison; Redo restores icons in single view.");
                    editStateFixture.SetValue(window, null); // Save/Cancel completion.
                    updateComparison.Invoke(window, null);
                    if (compareSingle.IsEnabled || compareSide.IsEnabled ||
                        compareSplit.IsEnabled || swipe.Visibility != Visibility.Collapsed ||
                        compareSingle.Visibility != Visibility.Collapsed ||
                        compareSide.Visibility != Visibility.Collapsed ||
                        compareSplit.Visibility != Visibility.Collapsed)
                        throw new Exception(
                            "Save/Cancel failed to HIDE all compare icons and restore single view.");
                    Console.WriteLine(
                        "PASS: True WPF split alignment, active-only comparison, disabled after Save.");
                }
                finally
                {
                    resetComparison.Invoke(window, null);
                    editStateFixture.SetValue(window, oldEditSessionFixture);
                    viewerInfoField.SetValue(window, oldViewerInfo);
                    viewerImage.Source = oldViewerPixels;
                }
                // Restore has its OWN pair of photos, independent of any
                // editing/Undo marker in the main viewer. Exercise all
                // comparison modes as actual measured WPF layouts.
                var restoreFolder = Path.Combine(Path.GetTempPath(),
                    "PCasa-RestoreSplit-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(restoreFolder);
                try
                {
                    var currentFile = Path.Combine(restoreFolder, "current.jpg");
                    var restoreFile = Path.Combine(restoreFolder, "saved.jpg");
                    void SaveFixture(string file, byte channel)
                    {
                        var pixels = new byte[96 * 64 * 4];
                        for (var pixel = 0; pixel < pixels.Length; pixel += 4)
                        { pixels[pixel] = channel; pixels[pixel+3] = 255; }
                        var image = BitmapSource.Create(96, 64, 96, 96,
                            PixelFormats.Bgra32, null, pixels, 96 * 4);
                        var encoder = new JpegBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using var output = File.Create(file);
                        encoder.Save(output);
                    }
                    SaveFixture(currentFile, 60);
                    SaveFixture(restoreFile, 200);
                    var version = new UndoVersion(Guid.NewGuid(), currentFile,
                        restoreFile, DateTimeOffset.UtcNow, 1, "synthetic");
                    var restoreType = typeof(PCasa.App.MainWindow).Assembly
                        .GetType("PCasa.App.UndoCompareWindow")
                        ?? throw new Exception("Restore comparison dialog missing.");
                    var constructor = restoreType.GetConstructors(
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance)
                        .Single();
                    var dialog = (Window)constructor.Invoke([
                        window, currentFile, new UndoVersion[] { version }]);
                    try
                    {
                        dialog.Show();
                        var setMode = restoreType.GetMethod("SetCompareMode", reflectFlags)!;
                        var splitPanel = (Grid)restoreType.GetField(
                            "_splitPanel", reflectFlags)!.GetValue(dialog)!;
                        var candidateImage = (Image)restoreType.GetField(
                            "_splitCandidate", reflectFlags)!.GetValue(dialog)!;
                        setMode.Invoke(dialog, [2]);
                        Flush(window);
                        if (splitPanel.Visibility != Visibility.Visible ||
                            candidateImage.Source is null ||
                            candidateImage.Clip is not RectangleGeometry section ||
                            section.Rect.Width <= 0 ||
                            section.Rect.Width >= splitPanel.ActualWidth)
                            throw new Exception(
                                "Restore split did not display a clipped candidate on the current image.");
                        setMode.Invoke(dialog, [0]);
                        Flush(window);
                        setMode.Invoke(dialog, [1]);
                        Flush(window);
                        Console.WriteLine(
                            "PASS: Restore dialog has independently selectable Single/Side/Split modes.");
                    }
                    finally { dialog.Close(); }
                }
                finally { Directory.Delete(restoreFolder, true); }

                fitField.SetValue(window, true);
                zoomField.SetValue(window, 100d);
                applyLayout.Invoke(window, null);
                Flush(window);
                // Alpha.28 regression: replacing an edit preview at 200%
                // must NOT reinterpret its 1000px width as the original
                // physical 4000px width or recenter the visible photo.
                var editStateField = viewerType.GetField(
                    "_photoEditSession", reflectFlags)!;
                var oldEditState = editStateField.GetValue(window);
                var oldViewerSource = viewerImage.Source;
                try
                {
                    var editPixels = BitmapSource.Create(1000, 250, 96, 96,
                        PixelFormats.Bgra32, null,
                        new byte[1000 * 250 * 4], 1000 * 4);
                    var editState = new PhotoEditSession(999, editPixels);
                    editStateField.SetValue(window, editState);
                    viewerImage.Source = editPixels;
                    fitField.SetValue(window, false);
                    zoomField.SetValue(window, 200d);
                    applyLayout.Invoke(window, null);
                    Flush(window);
                    var widthBeforeSlider = viewerImage.Width;
                    var preview = PhotoEditSession.Render(editPixels,
                        [new PhotoEditStep("contrast", Amount: .25)]);
                    viewerImage.Source = preview;
                    applyLayout.Invoke(window, null);
                    Flush(window);
                    if ((bool)fitField.GetValue(window)! ||
                        Math.Abs((double)zoomField.GetValue(window)! - 200) > .01 ||
                        Math.Abs(widthBeforeSlider - viewerImage.Width) > 1)
                        throw new Exception(
                            "Alpha.28 filter preview reset zoom from the original pixels.");
                    Console.WriteLine(
                        "PASS: WPF 200% edit-preview replacement retains physical zoom.");
                }
                finally
                {
                    editStateField.SetValue(window, oldEditState);
                    viewerImage.Source = oldViewerSource;
                    fitField.SetValue(window, true);
                    zoomField.SetValue(window, 100d);
                    applyLayout.Invoke(window, null);
                    Flush(window);
                }
                // Exercise a real measured sidebar transition while the
                // picture viewer is active, without invoking network/GPS IO.
                var sidebarModeField = viewerType.GetField("_sidebarMode", reflectFlags)!;
                var relayoutWorkspace = viewerType.GetMethod(
                    "UpdateWorkspaceLayoutPreservingGallery", reflectFlags)!;
                var previousMode = sidebarModeField.GetValue(window);
                try
                {
                    sidebarModeField.SetValue(window, null);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    var fullWidth = viewerScroller.ViewportWidth;
                    var fullImageWidth = viewerImage.Width;
                    sidebarModeField.SetValue(window, "GPS");
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    var narrowedWidth = viewerScroller.ViewportWidth;
                    var narrowedImageWidth = viewerImage.Width;
                    if (narrowedWidth >= fullWidth - 50 ||
                        narrowedImageWidth >= fullImageWidth - 20 ||
                        narrowedImageWidth > narrowedWidth + 2)
                        throw new Exception("GPS sidebar did not refit the open viewer.");
                    sidebarModeField.SetValue(window, null);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    if (viewerScroller.ViewportWidth <= narrowedWidth + 50 ||
                        viewerImage.Width <= narrowedImageWidth + 20 ||
                        viewerImage.Width > viewerScroller.ViewportWidth + 2 ||
                        !(bool)fitField.GetValue(window)!)
                        throw new Exception("Closing GPS did not fill the restored Fit viewport.");

                    fitField.SetValue(window, false);
                    zoomField.SetValue(window, 135d);
                    applyLayout.Invoke(window, null);
                    Flush(window);
                    var manualWidth = viewerImage.Width;
                    sidebarModeField.SetValue(window, "GPS");
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    sidebarModeField.SetValue(window, null);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    if ((bool)fitField.GetValue(window)! ||
                        Math.Abs((double)zoomField.GetValue(window)! - 135d) > .01 ||
                        Math.Abs(viewerImage.Width - manualWidth) > 2)
                        throw new Exception("Sidebar switch changed manual zoom percentage.");
                    Console.WriteLine(
                        "PASS: GPS toggle refits Fit and preserves explicit zoom.");
                }
                finally
                {
                    sidebarModeField.SetValue(window, previousMode);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    fitField.SetValue(window, true);
                    zoomField.SetValue(window, 100d);
                    applyLayout.Invoke(window, null);
                    Flush(window);
                }
                // GPS fullscreen is an overlay on the MAP, not a request to
                // close the map and expand the two-column photo layout.
                // Use the active synthetic viewer photo, with no map/network IO.
                var gpsFullscreenFlag = viewerType.GetField("_gpsFullscreen", reflectFlags)!;
                var gpsFullscreenClick = viewerType.GetMethod("GpsFullscreen_Click", reflectFlags)!;
                var gpsPhotoShow = viewerType.GetMethod("ShowGpsFullscreenImage", reflectFlags)!;
                var gpsOverlay = (Grid?)window.FindName("GpsFullscreenImageOverlay")
                    ?? throw new Exception("GPS photo overlay missing.");
                var gpsPhotoFrame = (Border?)window.FindName("GpsFullscreenImageFrame")
                    ?? throw new Exception("Floating photo frame missing.");
                var workspace = (Grid?)window.FindName("BrowseWorkspaceGrid")
                    ?? throw new Exception("Workspace grid missing.");
                var gpsSidebar = (Border?)window.FindName("InfoSidebarPanel")
                    ?? throw new Exception("GPS sidebar missing.");
                var previousGpsMode = sidebarModeField.GetValue(window);
                // A filmstrip double-click requires a photo represented in
                // the GPS points or in the actual gallery selection.
                var fullscreenPointField = viewerType.GetField("_gpsPoints", reflectFlags)!;
                var previousFullscreenPoints = fullscreenPointField.GetValue(window);
                var fullscreenSelectedIds = (HashSet<long>)viewerType.GetField(
                    "_selectedImageIds", reflectFlags)!.GetValue(window)!;
                var hadFullscreenSelectedId = fullscreenSelectedIds.Contains(999L);
                var fullscreenPointType = viewerType.GetNestedType("GpsPoint",
                    System.Reflection.BindingFlags.NonPublic)!;
                var fullscreenPoint = Activator.CreateInstance(fullscreenPointType,
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic,
                    null, new object[] { 999L, "synthetic-viewer-photo.jpg",
                        28.416d, -16.567d, true }, null)!;
                var fullscreenPointArray = Array.CreateInstance(fullscreenPointType, 1);
                fullscreenPointArray.SetValue(fullscreenPoint, 0);
                try
                {
                    sidebarModeField.SetValue(window, "GPS");
                    fullscreenPointField.SetValue(window, fullscreenPointArray);
                    fullscreenSelectedIds.Add(999L);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                    gpsFullscreenClick.Invoke(window, new object[] {
                        window, new RoutedEventArgs(Button.ClickEvent) });
                    Flush(window);
                    if (!(bool)gpsFullscreenFlag.GetValue(window)! ||
                        gpsOverlay.Visibility != Visibility.Visible ||
                        Grid.GetColumn(gpsOverlay) != 0 ||
                        Grid.GetColumnSpan(gpsOverlay) != 5 ||
                        Panel.GetZIndex(gpsOverlay) <= Panel.GetZIndex(gpsSidebar) ||
                        Math.Abs(gpsPhotoFrame.ActualWidth - workspace.ActualWidth) > 2 ||
                        Math.Abs(gpsPhotoFrame.ActualHeight - workspace.ActualHeight) > 2)
                        throw new Exception(
                            "The fullscreen photo does not cover the entire GPS workspace. " +
                            $"GpsFullscreen={(bool)gpsFullscreenFlag.GetValue(window)!}; " +
                            $"Overlay={gpsOverlay.Visibility}; " +
                            $"GridColumn={Grid.GetColumn(gpsOverlay)}; " +
                            $"GridSpan={Grid.GetColumnSpan(gpsOverlay)}; " +
                            $"OverlayZ={Panel.GetZIndex(gpsOverlay)}; " +
                            $"SidebarZ={Panel.GetZIndex(gpsSidebar)}; " +
                            $"Frame={gpsPhotoFrame.ActualWidth:F2}x{gpsPhotoFrame.ActualHeight:F2}; " +
                            $"OverlaySize={gpsOverlay.ActualWidth:F2}x{gpsOverlay.ActualHeight:F2}; " +
                            $"Workspace={workspace.ActualWidth:F2}x{workspace.ActualHeight:F2}; " +
                            $"Sidebar={gpsSidebar.ActualWidth:F2}x{gpsSidebar.ActualHeight:F2}");
                    // A real filmstrip double-click (not only the image
                    // loader method) must reopen the floating window while
                    // preserving the fullscreen GPS mode.
                    viewerType.GetMethod("CloseGpsFullscreenImage", reflectFlags)!
                        .Invoke(window, null);
                    var filmstripList = (ListBox?)window.FindName("GpsFilmstripList")
                        ?? throw new Exception("GPS filmstrip list missing.");
                    // Use a synthetic GPS-valid point without an actual photo file.
                    // Suppress the real selection-triggered catalog request
                    // while preparing this isolated double-click fixture.
                    var stripUpdating = viewerType.GetField("_gpsFilmstripUpdating", reflectFlags)!;
                    stripUpdating.SetValue(window, true);
                    try
                    {
                        filmstripList.ItemsSource = new[] {
                            new PCasa.App.MainWindow.GpsFilmstripEntry {
                                Id = 999, Name = "synthetic-viewer-photo.jpg"
                            }
                        };
                        filmstripList.SelectedIndex = 0;
                    }
                    finally
                    {
                        stripUpdating.SetValue(window, false);
                    }
                    // A preceding asynchronous GPS catalog refresh can
                    // replace the synthetic point fixture between UI flushes.
                    // Reestablish its selected identity at the actual click
                    // boundary, not while unrelated catalog work is running.
                    fullscreenPointField.SetValue(window, fullscreenPointArray);
                    fullscreenSelectedIds.Add(999L);
                    if (filmstripList.SelectedItem is not
                        PCasa.App.MainWindow.GpsFilmstripEntry { Id: 999L })
                        throw new Exception("Synthetic filmstrip selection was replaced before double-click.");
                    var filmstripDblClick = viewerType.GetMethod(
                        "GpsFilmstrip_MouseDoubleClick", reflectFlags)!;
                    // This is a SYNCHRONOUS MouseDoubleClick handler.
                    // Assert its immediate visible result BEFORE pumping
                    // unrelated dispatcher work. The synthetic ID 999 is
                    // deliberately absent from SQLite: a pending real GPS
                    // catalog refresh can (correctly) remove that phantom
                    // selection and its point during Flush(window). That
                    // would test a background catalog reconciliation rather
                    // than filmstrip double-click behavior.
                    filmstripDblClick.Invoke(window, new object[] {
                        filmstripList,
                        new System.Windows.Input.MouseButtonEventArgs(
                            System.Windows.Input.Mouse.PrimaryDevice, 0,
                            System.Windows.Input.MouseButton.Left)
                    });
                    if (!(bool)gpsFullscreenFlag.GetValue(window)! ||
                        gpsOverlay.Visibility != Visibility.Visible ||
                        gpsOverlay.Tag is not long shownId || shownId != 999L)
                        throw new Exception(
                            "Filmstrip double-click exited fullscreen or failed to show the photo." +
                            $" Fullscreen={gpsFullscreenFlag.GetValue(window)};" +
                            $" Mode={sidebarModeField.GetValue(window)};" +
                            $" Overlay={gpsOverlay.Visibility}; Tag={gpsOverlay.Tag};" +
                            $" SelectedItem={(filmstripList.SelectedItem as PCasa.App.MainWindow.GpsFilmstripEntry)?.Id};" +
                            $" Selected999={fullscreenSelectedIds.Contains(999L)};" +
                            $" GpsPoint999={((System.Collections.IEnumerable)fullscreenPointField.GetValue(window)!).Cast<object>().Any(point => (long)point.GetType().GetProperty("Id")!.GetValue(point)! == 999L)}");
                    filmstripList.ItemsSource = null;
                    gpsFullscreenClick.Invoke(window, new object[] {
                        window, new RoutedEventArgs(Button.ClickEvent) });
                    Flush(window);
                    if ((bool)gpsFullscreenFlag.GetValue(window)! ||
                        gpsOverlay.Visibility == Visibility.Visible ||
                        !panel.IsVisible)
                        throw new Exception(
                            "Exiting GPS fullscreen did not restore the open viewer.");
                    Console.WriteLine(
                        "PASS: GPS fullscreen overlays photo without changing map mode.");
                }
                finally
                {
                    if ((bool)gpsFullscreenFlag.GetValue(window)!)
                        gpsFullscreenClick.Invoke(window, new object[] {
                            window, new RoutedEventArgs(Button.ClickEvent) });
                    if (!hadFullscreenSelectedId) fullscreenSelectedIds.Remove(999L);
                    fullscreenPointField.SetValue(window, previousFullscreenPoints);
                    sidebarModeField.SetValue(window, previousGpsMode);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                }

                // A large selected set must fit its camera FIRST, then
                // cluster at that exact zoom. Previously the map clustered
                // at its old zoom, overpainting Europe with black marker
                // borders until a manual zoom forced a fresh projection.
                var parseGpsMessage = viewerType.GetMethod(
                    "ParseGpsJavascriptMessage",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static)
                    ?? throw new Exception("Static GPS bridge parser missing.");
                const string fitAckJson =
                    "{\"type\":\"gps-fit-ready\",\"version\":47,\"zoom\":1.25}";
                var fitAck = parseGpsMessage.Invoke(null, new object[] { fitAckJson })
                    ?? throw new Exception("GPS camera-fit acknowledgment not parsed.");
                var fitAckType = fitAck.GetType();
                if (!Equals(fitAckType.GetProperty("Kind")?.GetValue(fitAck), "gps-fit-ready") ||
                    !Equals(fitAckType.GetProperty("Id")?.GetValue(fitAck), 47L) ||
                    fitAckType.GetProperty("Zoom")?.GetValue(fitAck) is not double fittedZoom ||
                    Math.Abs(fittedZoom - 1.25) > .001 ||
                    parseGpsMessage.Invoke(null, new object[] {
                        "{\"type\":\"gps-fit-ready\",\"version\":47,\"zoom\":25}"
                    }) is not null)
                    throw new Exception("GPS camera fit bridge accepts stale/invalid zoom.");

                var viewportAck = parseGpsMessage.Invoke(null, new object[] {
                    "{\"type\":\"viewport\",\"lat\":53.5,\"lon\":10,\"zoom\":1.25,\"fitVersion\":47,\"cameraRevision\":8}"
                }) ?? throw new Exception("GPS fit viewport not parsed.");
                if (!Equals(viewportAck.GetType().GetProperty("Version")?.GetValue(viewportAck), 47L) ||
                    !Equals(viewportAck.GetType().GetProperty("CameraRevision")?.GetValue(viewportAck), 8L))
                    throw new Exception("GPS fit viewport lost camera ordering or fit identity.");
                var staleTransfer = parseGpsMessage.Invoke(null, new object[] {
                    "{\"type\":\"gps-projection-stale\",\"version\":71,\"zoom\":1.1,\"cameraRevision\":9}"
                }) ?? throw new Exception("GPS stale transfer callback not parsed.");
                if (!Equals(staleTransfer.GetType().GetProperty("Id")?.GetValue(staleTransfer), 71L) ||
                    !Equals(staleTransfer.GetType().GetProperty("CameraRevision")?.GetValue(staleTransfer), 9L))
                    throw new Exception("GPS stale transfer missing revision or camera ordering.");

                using (var gpsHtmlStream = typeof(PCasa.App.MainWindow).Assembly
                    .GetManifestResourceStream("PCasa.App.Resources.gps-map.html"))
                {
                    if (gpsHtmlStream is null)
                        throw new Exception("GPS map HTML resource missing.");
                    using var gpsHtmlReader = new System.IO.StreamReader(gpsHtmlStream);
                    var gpsHtml = gpsHtmlReader.ReadToEnd();
                    var prepare = gpsHtml.IndexOf("window.pcasaPrepareGpsExtent",
                        StringComparison.Ordinal);
                    var fitCallOffset = gpsHtml.IndexOf("map.fitBounds(", prepare,
                        StringComparison.Ordinal);
                    var ack = gpsHtml.IndexOf("type:'gps-fit-ready'", prepare,
                        StringComparison.Ordinal);
                    if (prepare < 0 || fitCallOffset < prepare || ack < fitCallOffset ||
                        (!gpsHtml.Contains("fitVersion:latestFitQueryVersion", StringComparison.Ordinal) ||
                         gpsHtml.Contains("window.pcasaFitGpsExtent=", StringComparison.Ordinal)))
                        throw new Exception("Map draws clusters before fitting selection viewport.");
                }

                // Many image identities spanning continents are ALWAYS
                // retained. A smaller fitted map zoom collapses more of
                // the same GPS data than the previous (stale) zoom.
                var worldwide = Enumerable.Range(0, 16000).Select(i =>
                    new GpsPhotoPosition(i + 1L,
                        (i % 8) * 10d - 35 + (i % 31) * 0.15,
                        (i % 16) * 17d - 130 + (i % 29) * 0.2)).ToArray();
                var atWorldZoom = GpsGeographicClusterer.Cluster(worldwide, 1.1);
                var atOldZoom = GpsGeographicClusterer.Cluster(worldwide, 7.5);
                if (atWorldZoom.Count >= atOldZoom.Count ||
                    atWorldZoom.Sum(g => g.ImageIds.Count) != worldwide.Length ||
                    atWorldZoom.SelectMany(g => g.ImageIds).Distinct().Count()
                        != worldwide.Length)
                    throw new Exception("World-scale cluster radius or image identities are wrong.");
                // The map badge measures 27 px plus outline and shadow.
                // Every cluster center must therefore have at least the
                // required screen-space spacing, including at high latitudes
                // and across the International Date Line.
                static (double X, double Y) Mercator(GpsPhotoCluster g, double zoom)
                {
                    var scale = 512d * Math.Pow(2d, zoom);
                    var lat = Math.Clamp(g.Latitude, -85.0511287798066,
                        85.0511287798066) * Math.PI / 180d;
                    var sine = Math.Sin(lat);
                    return ((g.Longitude + 180d) / 360d * scale,
                        (0.5d - Math.Log((1 + sine) / (1 - sine)) /
                            (4d * Math.PI)) * scale);
                }

                var pixelWorld = 512d * Math.Pow(2d, 1.1d);
                for (var i = 0; i < atWorldZoom.Count; i++)
                for (var j = i + 1; j < atWorldZoom.Count; j++)
                {
                    var a = Mercator(atWorldZoom[i], 1.1);
                    var b = Mercator(atWorldZoom[j], 1.1);
                    var horizontal = Math.Abs(a.X - b.X);
                    horizontal = Math.Min(horizontal, pixelWorld - horizontal);
                    var vertical = a.Y - b.Y;
                    if (Math.Sqrt(horizontal * horizontal + vertical * vertical) <
                        GpsGeographicClusterer.MinimumMarkerSpacingPixels - .01)
                        throw new Exception("World-scale GPS markers overlap on the initial frame.");
                }
                var dateLinePhotos = new[] {
                    new GpsPhotoPosition(800001, 35.1, 179.995),
                    new GpsPhotoPosition(800002, 35.1, -179.995),
                    new GpsPhotoPosition(800003, 35.1, 20)
                };
                var dateLineClusters = GpsGeographicClusterer.Cluster(
                    dateLinePhotos, 5);
                if (dateLineClusters.Count != 2 ||
                    !dateLineClusters.Any(g => g.ImageIds.Count == 2 &&
                        g.ImageIds.Contains(800001) && g.ImageIds.Contains(800002)) ||
                    !dateLineClusters.Any(g => g.ImageIds.Count == 1 &&
                        g.ImageIds[0] == 800003 && g.Latitude == 35.1 &&
                        g.Longitude == 20))
                    throw new Exception("GPS dateline merge or singleton original coordinates broken.");
                Console.WriteLine(
                    "PASS: GPS first-frame 16,000-photo cluster spacing, photo membership and dateline.");

                // Provider-neutral map click must resolve real photo IDs in
                // the existing WPF filmstrip, never just zoom without photos.
                var clusterClick = viewerType.GetMethod(
                    "ShowGpsClusterById", reflectFlags)!;
                var clusterField = viewerType.GetField(
                    "_gpsPresentedClusters", reflectFlags)!;
                var catalogField = viewerType.GetField(
                    "_browseIndex", reflectFlags)!;
                var versionField = viewerType.GetField(
                    "_gpsMapTransferRevision", reflectFlags)!;
                var savedClusters = clusterField.GetValue(window);
                var savedCatalog = catalogField.GetValue(window);
                var savedVersion = versionField.GetValue(window);
                var gpsPointsField = viewerType.GetField("_gpsPoints", reflectFlags)!;
                var savedGpsPoints = gpsPointsField.GetValue(window);
                var gpsPointType = viewerType.GetNestedType("GpsPoint",
                    System.Reflection.BindingFlags.NonPublic)!;
                var syntheticPoint = Activator.CreateInstance(gpsPointType,
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic,
                    null, new object[] { 1003L, "synthetic.jpg",
                        28.416d, -16.567d, true }, null)!;
                var gpsPointArray = Array.CreateInstance(gpsPointType, 1);
                gpsPointArray.SetValue(syntheticPoint, 0);
                var savedGpsMode = sidebarModeField.GetValue(window);
                var strip = (ListBox?)window.FindName("GpsFilmstripList")
                    ?? throw new Exception("GPS filmstrip missing.");
                var stripToggle = (ToggleButton?)window.FindName("GpsFilmstripToggle")
                    ?? throw new Exception("GPS filmstrip toggle missing.");
                var savedToggle = stripToggle.IsChecked;
                try
                {
                    sidebarModeField.SetValue(window, "GPS");
                    // The GPS Filmstrip now admits only geotagged sources.
                    // Make all four synthetic map-marker images GPS-valid,
                    // rather than using the generic non-GPS gallery fixture.
                    var gpsSourceCatalog = synthetic.Select(image =>
                        image.ImageId is >= 1000 and <= 1003
                            ? image with { HasGps = true } : image).ToArray();
                    catalogField.SetValue(window, gpsSourceCatalog);
                    gpsPointsField.SetValue(window, gpsPointArray);
                    versionField.SetValue(window, 77L);
                    clusterField.SetValue(window,
                        new[] { new GpsPhotoCluster(1000, 28.415, -16.568,
                            new long[] { 1000, 1001, 1002 }) });
                    clusterClick.Invoke(window, new object[] { 1000L, 77L });
                    var immediateClusterCount = strip.Items.Count;
                    var immediatePointGroup = viewerType.GetField("_gpsFilmstripPointIds",
                        reflectFlags)!.GetValue(window) as HashSet<long>;
                    var immediatePointGroupCount = immediatePointGroup?.Count ?? -1;
                    // The click synchronously updates ItemsSource. A later
                    // unrelated asynchronous gallery refresh is tested
                    // separately and must not mutate this synthetic fixture.
                    if (strip.Items.Count != 3 ||
                        !strip.Items.Cast<PCasa.App.MainWindow.GpsFilmstripEntry>()
                            .Select(x => x.Id).Order()
                            .SequenceEqual(new long[] { 1000, 1001, 1002 }))
                        throw new Exception("Cluster click did not show its three photos: " +
                            $"actual={string.Join(",", strip.Items.Cast<PCasa.App.MainWindow.GpsFilmstripEntry>().Select(x => x.Id))}; " +
                            $"immediate={immediateClusterCount}; pointGroupBeforeFlush={immediatePointGroupCount}; " +
                            $"pointGroupAfterFlush={(viewerType.GetField("_gpsFilmstripPointIds", reflectFlags)!.GetValue(window) as HashSet<long>)?.Count ?? -1}; " +
                            $"revision={versionField.GetValue(window)}; clusterCount={((IReadOnlyList<GpsPhotoCluster>)clusterField.GetValue(window)!).Count}; " +
                            $"toggle={stripToggle.IsChecked}; visible={strip.IsVisible}; " +
                            $"frozen={viewerType.GetField("_gpsFilmstripFrozen", reflectFlags)!.GetValue(window)}; " +
                            $"mode={sidebarModeField.GetValue(window)}; " +
                            $"indexGps={string.Join(",", gpsSourceCatalog.Take(4).Select(x => $"{x.ImageId}:{x.HasGps}"))}");
                    clusterClick.Invoke(window, new object[] { 1000L, 76L });
                    if (strip.Items.Count != 3)
                        throw new Exception("Stale cluster click changed photo group.");
                    clusterField.SetValue(window,
                        new[] { new GpsPhotoCluster(1003, 28.416, -16.567,
                            new long[] { 1003 }) });
                    // The map click is synchronous. Verify immediately
                    // before pumping unrelated dispatcher callbacks: the
                    // synthetic ID 1003 is deliberately absent from SQLite,
                    // so pending real catalog refreshes may remove it.
                    clusterClick.Invoke(window, new object[] { 1003L, 77L });
                    var gpsMarkerPopup = (FrameworkElement?)window.FindName("GpsPhotoPopup")
                        ?? throw new Exception("GPS popup missing.");
                    if (strip.Items.Count != 1 ||
                        gpsMarkerPopup.Tag is not long popupId || popupId != 1003 ||
                        gpsMarkerPopup.Visibility != Visibility.Visible)
                        throw new Exception(
                            "Single-marker click failed to show its photo immediately. " +
                            $"Filmstrip={string.Join(",", strip.Items.Cast<PCasa.App.MainWindow.GpsFilmstripEntry>().Select(x => x.Id))}; " +
                            $"PopupTag={gpsMarkerPopup.Tag}; PopupVisibility={gpsMarkerPopup.Visibility}; " +
                            $"MapVersion={versionField.GetValue(window)}; " +
                            $"Fullscreen={viewerType.GetField("_gpsFullscreen", reflectFlags)!.GetValue(window)}");
                    Console.WriteLine(
                        "PASS: Map cluster clicks show photo IDs; singles open preview.");

                    // The old no-selection code silently queried 5,000
                    // unrelated photo locations. A folder change with no
                    // gallery selection must synchronously EMPTY the map,
                    // stale cluster projection and photo strip, without
                    // entering the scheduler or waiting for a NAS scan.
                    var idsField = viewerType.GetField("_selectedImageIds",
                        reflectFlags)!;
                    var originalSelection = ((HashSet<long>)idsField.GetValue(window)!)
                        .ToArray();
                    try
                    {
                        ((HashSet<long>)idsField.GetValue(window)!).Clear();
                        var refreshGps = viewerType.GetMethod(
                            "RefreshGpsMapAsync", reflectFlags)!;
                        ((Task)refreshGps.Invoke(window, null)!).GetAwaiter()
                            .GetResult();
                        if (((System.Collections.IEnumerable)gpsPointsField
                                .GetValue(window)!).Cast<object>().Any() ||
                            ((System.Collections.IEnumerable)clusterField
                                .GetValue(window)!).Cast<object>().Any() ||
                            strip.Items.Count != 0 ||
                            gpsCoords.Text != "Keine Fotos ausgewählt")
                            throw new Exception(
                                "Zero photo selection retained stale GPS points, clusters or filmstrip.");
                        Console.WriteLine(
                            "PASS: No-selection folder change immediately clears all GPS context.");
                    }
                    finally
                    {
                        ((HashSet<long>)idsField.GetValue(window)!)
                            .UnionWith(originalSelection);
                    }
                }
                finally
                {
                    clusterField.SetValue(window, savedClusters);
                    catalogField.SetValue(window, savedCatalog);
                    versionField.SetValue(window, savedVersion);
                    gpsPointsField.SetValue(window, savedGpsPoints);
                    if (stripToggle.IsChecked != savedToggle)
                        stripToggle.IsChecked = savedToggle;
                    sidebarModeField.SetValue(window, savedGpsMode);
                    relayoutWorkspace.Invoke(window, null);
                    Flush(window);
                }

                toggleFullscreen.Invoke(window, null);
                Flush(window);
                if (fullscreenField.GetValue(window) is not Window)
                    throw new Exception("Fullscreen viewer did not open.");
                if (!(bool)fitField.GetValue(window)! ||
                    Math.Abs((double)zoomField.GetValue(window)! - 100d) > .01)
                    throw new Exception("Entering fullscreen changed Fit or percentage.");
                leaveFullscreen.Invoke(window, null);
                Flush(window);
                if (!(bool)fitField.GetValue(window)! ||
                    Math.Abs((double)zoomField.GetValue(window)! - 100d) > .01 ||
                    fullscreenField.GetValue(window) is not null ||
                    viewerImage.Width > viewerScroller.ViewportWidth + 2 ||
                    viewerImage.Height > viewerScroller.ViewportHeight + 2)
                    throw new Exception("Leaving fullscreen no longer fits the entire image.");

                // A user-selected percentage must remain unchanged as well.
                fitField.SetValue(window, false);
                zoomField.SetValue(window, 135d);
                applyLayout.Invoke(window, null);
                Flush(window);
                toggleFullscreen.Invoke(window, null);
                Flush(window);
                leaveFullscreen.Invoke(window, null);
                Flush(window);
                if ((bool)fitField.GetValue(window)! ||
                    Math.Abs((double)zoomField.GetValue(window)! - 135d) > .01)
                    throw new Exception("Fullscreen changed explicit 135% zoom.");

                // Alt+F4 closes the WPF window directly, not via the
                // right-click method. Both exit routes retain Fit.
                fitField.SetValue(window, true);
                zoomField.SetValue(window, 100d);
                applyLayout.Invoke(window, null);
                Flush(window);
                toggleFullscreen.Invoke(window, null);
                Flush(window);
                (fullscreenField.GetValue(window) as Window)?.Close();
                Flush(window);
                if (!(bool)fitField.GetValue(window)! ||
                    fullscreenField.GetValue(window) is not null ||
                    viewerImage.Width > viewerScroller.ViewportWidth + 2 ||
                    viewerImage.Height > viewerScroller.ViewportHeight + 2)
                    throw new Exception("Closing fullscreen via window event lost Fit.");
                Console.WriteLine("PASS: Fullscreen round trip retains Fit/explicit zoom through both exits.");
            }
            finally
            {
                if (fullscreenField.GetValue(window) is Window stillOpen)
                    stillOpen.Close();
                viewerOpenField.SetValue(window, false);
                viewerInfoField.SetValue(window, null);
                viewerRefinedField.SetValue(window, previousRefined);
                viewerSequenceForFixture.SetValue(window, previousViewerSequence);
                panel.Visibility = Visibility.Collapsed;
            }

            // Exercise the REAL shutdown lifecycle with one busy background
            // worker. Closing must return immediately to the dispatcher,
            // display progress and wait for the single scheduler's disposal.
            var closingScheduler = (PCasaScheduler)typeof(PCasa.App.MainWindow)
                .GetField("_scheduler", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            var startedShutdownWorker = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var working = closingScheduler.EnqueueAsync("test:shutdown-cancellation",
                SchedulerPriority.Background, async token =>
                {
                    startedShutdownWorker.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                });
            var enteredDeadline = DateTime.UtcNow.AddSeconds(12);
            while (!startedShutdownWorker.Task.IsCompleted &&
                DateTime.UtcNow < enteredDeadline)
                Flush(window);
            if (!startedShutdownWorker.Task.IsCompleted)
                throw new Exception("Shutdown test worker never started.");
            // A network directory query may ignore cancellation indefinitely.
            // Only idle/background I/O is simulated: no native writer or P0.
            // Closing the app must not wait for this unrelated kernel read.
            var stalledStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStalledRead = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var stalledRead = closingScheduler.EnqueueAsync(
                "test:shutdown-stalled-read", SchedulerPriority.Background,
                async token =>
                {
                    stalledStarted.TrySetResult();
                    await releaseStalledRead.Task; // deliberately ignores token
                }, workKind: SchedulerWorkKind.SourceProbe);
            var stalledDeadline = DateTime.UtcNow.AddSeconds(8);
            while (!stalledStarted.Task.IsCompleted && DateTime.UtcNow < stalledDeadline)
                Flush(window);
            if (!stalledStarted.Task.IsCompleted)
                throw new Exception("Shutdown test source read never started.");
            var interactiveReadStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInteractiveRead = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var stuckInteractiveRead = closingScheduler.EnqueueAsync(
                "test:shutdown-stalled-catalog-read", SchedulerPriority.Interactive,
                async token =>
                {
                    interactiveReadStarted.TrySetResult();
                    await releaseInteractiveRead.Task; // simulates blocked SMB read
                }, workKind: SchedulerWorkKind.CatalogRead);
            var interactiveDeadline = DateTime.UtcNow.AddSeconds(8);
            while (!interactiveReadStarted.Task.IsCompleted &&
                DateTime.UtcNow < interactiveDeadline)
                Flush(window);
            if (!interactiveReadStarted.Task.IsCompleted)
                throw new Exception("Shutdown interactive read never started.");
            var shuttingDownAt = DateTime.UtcNow;
            window.Close();
            var progress = Application.Current.Windows
                .OfType<PCasa.App.ShutdownProgressWindow>().SingleOrDefault();
            var mainLayout = (Grid?)window.FindName("MainLayout");
            if (!window.IsVisible || !window.IsEnabled ||
                mainLayout is null || mainLayout.IsHitTestVisible ||
                progress is null || !progress.IsVisible)
                throw new Exception(
                    "Shutdown failed to block interaction without washing out the main UI.");
            // Repeated Close does not create another shutdown or dialog.
            window.Close();
            if (Application.Current.Windows
                    .OfType<PCasa.App.ShutdownProgressWindow>().Count() != 1)
                throw new Exception("Repeated Close started a duplicate shutdown.");
            var exitDeadline = DateTime.UtcNow.AddSeconds(18);
            while (window.IsVisible && DateTime.UtcNow < exitDeadline)
                Flush(window);
            if (window.IsVisible || !working.IsCompleted ||
                Application.Current.Windows
                    .OfType<PCasa.App.ShutdownProgressWindow>().Any(w => w.IsVisible) ||
                ExifToolKeywordWriter.HasLiveSessions ||
                (DateTime.UtcNow - shuttingDownAt) > TimeSpan.FromSeconds(8))
                throw new Exception("Shutdown waited for a canceled but blocked background read.");
            if (stalledRead.IsCompleted || stuckInteractiveRead.IsCompleted)
                throw new Exception("Shutdown test did not keep network reads blocked.");
            releaseStalledRead.TrySetResult();
            releaseInteractiveRead.TrySetResult();
            Console.WriteLine("PASS: Shutdown cancels normal scans and does not wait for stalled noncritical source reads.");
            window = null;
            Console.WriteLine("RESULT: Window smoke checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: Real WPF window smoke test: " + ex);
            return 1;
        }
        finally
        {
            if (window is not null)
            {
                try { window.Close(); }
                catch (Exception closeError)
                {
                    Console.Error.WriteLine("Window close: " + closeError);
                }
            }
        }
    }

    // Pump the real WPF dispatcher while waiting for async startup to
    // publish the gallery. A bounded wait makes a broken startup fail the
    // smoke test rather than hanging a GitHub Actions runner indefinitely.
    private static void Until(Window window, Func<bool> condition, string failureMessage)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new Exception(failureMessage);
            Flush(window);
            System.Threading.Thread.Sleep(20);
        }
    }

    private static void Flush(Window window)
    {
        window.UpdateLayout();
        // Process WPF's deferred Loaded/ContextIdle layout restorations instead
        // of running an Invoke directly on the current STA thread.
        var frame = new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child))
                yield return descendant;
        }
    }
}

public sealed class FolderLayoutSmokeTag
{
    public string FullPath { get; init; } = "";
    public long? PhotoFolderId { get; init; }
    public string StatusCode { get; init; } = "Unknown";
}




