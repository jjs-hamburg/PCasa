using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace PCasa.AvaloniaPrototype;

internal static class Program
{
    // One content root for the flat development/Windows package and the
    // standard macOS app bundle, without duplicating resource files.
    internal static string ContentRoot
    {
        get
        {
            var binaryDirectory=Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if(OperatingSystem.IsMacOS()&&Path.GetFileName(binaryDirectory)=="MacOS"&&
                Directory.GetParent(binaryDirectory) is { } contents&&
                File.Exists(Path.Combine(contents.FullName,"Info.plist")))
                return Path.Combine(contents.FullName,"Resources");
            return binaryDirectory;
        }
    }

    private static void VerifyScrolling(string path)
    {
        var reports=new List<(int Step,TimeSpan Elapsed)>();
        var catalog=new LiveCatalog(path,CancellationToken.None,offlineReadOnly:true,
            progress:(step,_,elapsed)=>reports.Add((step,elapsed)));
        if(!reports.Select(r=>r.Step).SequenceEqual(Enumerable.Range(1,LiveCatalog.LoadPhaseCount))||
            !reports.Select(r=>r.Elapsed).SequenceEqual(reports.Select(r=>r.Elapsed).Order()))
            throw new InvalidDataException("Catalog progress did not report every phase in order.");

        // Actual gallery worker and SQLite/packed reader, with the first
        // network-equivalent read held while rapid viewport events arrive.
        using var started=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        int reads=0,cancelled=0;
        var first=catalog.Images[0].ImageId;var last=catalog.Images[^1].ImageId;
        using var surface=new GallerySurface((source,entries,token)=>
        {
            if(Interlocked.Increment(ref reads)==1)
            {
                if(entries[0].ImageId!=first)throw new InvalidDataException("Visible thumbnail did not receive first priority.");
                started.Set();
                try{release.Wait(token);}catch(OperationCanceledException){Interlocked.Increment(ref cancelled);throw;}
            }
            return source.ReadPreviews(entries,token);
        });
        try
        {
            surface.SetViewport(210,0,100);
            surface.SetData(catalog,catalog.Images,catalog.Folders);
            Until(()=>started.IsSet,"Gallery never issued first viewport request.");
            for(int i=1;i<=30;i++)surface.SetViewport(210,(surface.Height-100)*i/30,100);
            Dispatcher.UIThread.RunJobs();
            if(Volatile.Read(ref reads)!=1||Volatile.Read(ref cancelled)!=0)
                throw new InvalidDataException("Rapid scrolling cancelled or duplicated an active read.");
            release.Set();
            Until(()=>surface.IsDecodedForCapture(first)&&surface.IsDecodedForCapture(last)&&surface.VisibleDecodedForCapture(),
                "Rapid scroll did not publish the retained first batch and latest visible thumbnail.");
            surface.SetViewport(210,0,100);
            if(!surface.IsDecodedForCapture(first))throw new InvalidDataException("Returning to a recent viewport discarded its bitmap.");
            surface.SetData(catalog,catalog.Images.Reverse().ToArray(),catalog.Folders);
            if(!surface.IsDecodedForCapture(first))throw new InvalidDataException("Reordering the same read-only catalog discarded cached pixels.");
            Console.WriteLine("PASS: rapid viewport changes, visible priority, retained pixels and catalog progress.");
        }
        finally{release.Set();surface.Dispose();Dispatcher.UIThread.RunJobs();}

        static void Until(Func<bool> ready,string error)
        {
            var limit=DateTime.UtcNow.AddSeconds(15);
            while(!ready())
            {
                Dispatcher.UIThread.RunJobs();
                if(DateTime.UtcNow>=limit)throw new InvalidDataException(error);
                Thread.Sleep(10);
            }
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--capture")
        {
            AppBuilder.Configure<App>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            Directory.CreateDirectory(args[1]);
            var gallery = new MainWindow(demoOnly:true);
            gallery.Show();
            Capture(gallery, "gallery.png");
            gallery.ShowSelectedImage();
            Capture(gallery, "viewer.png");
            var prompts = new PromptWindow();
            prompts.Show();
            Capture(prompts, "prompts.png");
            prompts.Close();
            using var fixture=new CatalogFixture();
            VerifyScrolling(fixture.CatalogPath);
            gallery.LoadCatalogForCapture(fixture.CatalogPath);
            Capture(gallery, "catalog-gallery.png");
            gallery.VerifyChromeForCapture();
            gallery.LoadViewerForCapture();
            Capture(gallery, "catalog-viewer.png");
            gallery.ShowInfoForCapture();
            Capture(gallery,"catalog-sidebar.png");
            gallery.Close();
            fixture.VerifyUnchanged();
            return 0;

            void Capture(Avalonia.Controls.Window window, string name)
            {
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame()
                    ?? throw new InvalidOperationException("No rendered frame: " + name);
                frame.Save(Path.Combine(args[1], name));
            }
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }
}
