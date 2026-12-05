using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const string FacePreviewRecipe="face-preview-v2";
    // A visible batch can overtake idle backfill. Each image is attempted
    // once per process on demand; an offline source cannot spin the queue.
    private readonly HashSet<long> _visiblePreviewAttempted=new();
    private readonly HashSet<long> _visiblePreviewPending=new();
    private bool _visiblePreviewRunning,_facePreviewBackfillStarted;

    private void PrepareFacePreviews(long imageId,CancellationToken token)
    {
        try
        {
            using var reader=new FacePreviewReader(_database);
            bool prepared=reader.PrepareImage(imageId,token);
            if(prepared&&!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(()=>_peopleRegister?.FacePreviewReady(imageId)),DispatcherPriority.Background);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreparePreview",ex);}
    }

    private SchedulerTaskPackage BuildFacePreviewPackage(string key,string payload)
    {
        var ids=JsonSerializer.Deserialize<long[]>(payload)??throw new InvalidDataException("Invalid face preview package.");
        var package=new SchedulerTaskPackage(key);
        int done=0;
        foreach(var batch in ids.Chunk(8))
        {
            done+=batch.Length;int completed=done;
            package.AddStep(token=>
            {
                foreach(long id in batch)
                {
                    token.ThrowIfCancellationRequested();
                    PrepareFacePreviews(id,token);
                }
                _scheduler.ReportProgress(key,"Gesichtsvorschauen",completed,ids.Length,null);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task AdmitFacePreviewBackfillAsync()
    {
        if(_facePreviewBackfillStarted||_shutdownStarted)return;
        _facePreviewBackfillStarted=true;
        try
        {
            if(_scheduler.HasActiveDurablePackageType(FacePreviewRecipe))return;
            var ids=await Task.Run(()=>
            {
                using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
                cmd.CommandText="SELECT DISTINCT image_id FROM face_observations WHERE assignment_state!=3 ORDER BY image_id";
                var result=new List<long>();using var rows=cmd.ExecuteReader();
                while(rows.Read())result.Add(rows.GetInt64(0));
                return result.ToArray();
            });
            if(ids.Length==0||_shutdownStarted)return;
            await _scheduler.EnqueueDurableRecipeAsync("face:preview-backfill:"+Guid.NewGuid().ToString("N"),
                FacePreviewRecipe,JsonSerializer.Serialize(ids),SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreviewBackfill",ex);}
    }

    private void RequestVisibleFacePreviews(long[] images)
    {
        if(_shutdownStarted)return;
        foreach(var id in images)if(_visiblePreviewAttempted.Add(id))_visiblePreviewPending.Add(id);
        if(!_visiblePreviewRunning&&_visiblePreviewPending.Count>0)_=RunVisibleFacePreviewsAsync();
    }

    private async Task RunVisibleFacePreviewsAsync()
    {
        _visiblePreviewRunning=true;
        try
        {
            while(!_shutdownStarted&&_visiblePreviewPending.Count>0)
            {
                var ids=_visiblePreviewPending.Take(32).ToArray();
                _visiblePreviewPending.ExceptWith(ids);
                await _scheduler.EnqueueDurableRecipeAsync("face:preview-visible:"+Guid.NewGuid().ToString("N"),
                    FacePreviewRecipe,JsonSerializer.Serialize(ids),SchedulerPriority.Interactive,SchedulerWorkKind.CatalogScan);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreviewVisible",ex);}
        finally{_visiblePreviewRunning=false;}
    }
}
