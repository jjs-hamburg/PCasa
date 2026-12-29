using System.Windows.Threading;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private GifPlayback? _viewerGif;
    private DispatcherTimer? _viewerGifTimer;
    private CancellationTokenSource? _viewerGifCancellation;
    private bool ViewerGifAnimated=>_viewerGif is not null;

    private void StopViewerGif()
    {
        _viewerGifCancellation?.Cancel();
        _viewerGifCancellation=null;
        _viewerGifTimer?.Stop();
        _viewerGif=null;
    }

    private async Task StartViewerGifAsync(PhotoViewerImageInfo info,int size,int version,CancellationToken viewerToken)
    {
        if(!GifPlayback.IsGif(info.LocalPath)||!IsCurrentViewerRequest(version,viewerToken))return;
        StopViewerGif();
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(viewerToken);
        _viewerGifCancellation=cancellation;
        var token=cancellation.Token;
        try
        {
            var playback=await Task.Run(()=>GifPlayback.Load(info.LocalPath,size,96L*1024*1024,token),token);
            if(playback is null||token.IsCancellationRequested||!IsCurrentViewerRequest(version,viewerToken)||
                _photoEditSession is not null||_externalEditReview is not null||HasInteractiveExternalBatch)return;
            _viewerGif=playback;
            _viewerGifTimer??=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(20)};
            _viewerGifTimer.Tick-=ViewerGifTick;_viewerGifTimer.Tick+=ViewerGifTick;
            ViewerGifTick(this,EventArgs.Empty);
            _viewerGifTimer.Start();
            if(_cropToolsReady)UpdateEditControls();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Viewer.GifPlayback",ex);}
        finally
        {
            if(ReferenceEquals(_viewerGifCancellation,cancellation))_viewerGifCancellation=null;
        }
    }

    private void ViewerGifTick(object? sender,EventArgs e)
    {
        if(!_viewerOpen||_shutdownStarted||_viewerGif is not { } playback||
            _photoEditSession is not null||_externalEditReview is not null||HasInteractiveExternalBatch)
        {StopViewerGif();return;}
        var current=playback.Current;
        // Don't rebuild histogram, layout or navigator per animation frame.
        if(!ReferenceEquals(PhotoViewerImage.Source,current))PhotoViewerImage.Source=current;
        if(_viewerFullscreenImage is not null&&!ReferenceEquals(_viewerFullscreenImage.Source,current))
            _viewerFullscreenImage.Source=current;
        if(playback.Finished)_viewerGifTimer?.Stop();
    }
}
