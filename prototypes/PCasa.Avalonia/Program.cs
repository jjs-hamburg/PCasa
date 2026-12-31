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
