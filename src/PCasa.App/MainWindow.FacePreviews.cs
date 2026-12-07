using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Recipe names retained only for upgrade cancellation.
    private const string FacePreviewRecipe="face-preview-v3";
    private const string LegacyFacePreviewRecipe="face-preview-v2";

    private void PrepareFacePreviews(long imageId,CancellationToken token)
        =>TryPrepareFacePreviews(imageId,token);

    private bool TryPrepareFacePreviews(long imageId,CancellationToken token)
    {
        try
        {
            using var reader=new FacePreviewReader(_database);
            bool prepared=reader.PrepareImage(imageId,token);
            if(!prepared)
                PCasaDiagnostics.WriteMessage("Face.PreviewDeferred",$"ImageId={imageId}; no current verified crop available.");
            else if(!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(()=>_peopleRegister?.FacePreviewReady(imageId)),DispatcherPriority.Background);
            return prepared;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreparePreview",ex);return false;}
    }

}
