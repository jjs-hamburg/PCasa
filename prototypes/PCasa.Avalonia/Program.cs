using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace PCasa.AvaloniaPrototype;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--capture")
        {
            AppBuilder.Configure<App>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            Directory.CreateDirectory(args[1]);
            var gallery = new MainWindow();
            gallery.Show();
            Capture(gallery, "gallery.png");
            gallery.ShowSelectedImage();
            Capture(gallery, "viewer.png");
            var prompts = new PromptWindow();
            prompts.Show();
            Capture(prompts, "prompts.png");
            prompts.Close();
            using var fixture=new BackupFixture();
            gallery.LoadBackupForCapture(fixture.Archive);
            Capture(gallery, "backup-gallery.png");
            gallery.ShowSelectedImage();
            Capture(gallery, "backup-viewer.png");
            gallery.Close();
            fixture.VerifyArchiveUnchanged();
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
