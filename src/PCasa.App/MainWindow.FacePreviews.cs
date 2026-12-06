using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const string FacePreviewRecipe="face-preview-v3";
    private const string LegacyFacePreviewRecipe="face-preview-v2";
    // Visible requests are derived presentation reads, like thumbnails:
    // they use the existing bounded independent scheduler capacity and
    // are not catalog mutations. The local files are their durable receipt.
    private readonly Dictionary<long,DateTimeOffset> _visiblePreviewRetry=new();
    private readonly HashSet<long> _visiblePreviewPending=new();
    private readonly HashSet<long> _visiblePreviewActive=new();
    private bool _visiblePreviewRunning,_facePreviewBackfillStarted;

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

    private SchedulerTaskPackage BuildFacePreviewPackage(string key,string payload)
        =>BuildFacePreviewPackageCore(key,payload,1);
    // Preserve the exact step layout of persisted Alpha.123 recipes.
    private SchedulerTaskPackage BuildLegacyFacePreviewPackage(string key,string payload)
        =>BuildFacePreviewPackageCore(key,payload,8);
    private SchedulerTaskPackage BuildFacePreviewPackageCore(string key,string payload,int stepSize)
    {
        var ids=JsonSerializer.Deserialize<long[]>(payload)??throw new InvalidDataException("Invalid face preview package.");
        var package=new SchedulerTaskPackage(key);
        int done=0;
        foreach(var batch in ids.Chunk(stepSize))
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
        if(!FaceRecognitionEnabled||_facePreviewBackfillStarted||_shutdownStarted)return;
        _facePreviewBackfillStarted=true;
        try
        {
            if(_scheduler.HasActiveDurablePackageType(FacePreviewRecipe))return;
            var ids=await Task.Run(()=>
            {
                using var reader=new FacePreviewReader(_database);
                var missing=reader.MissingImages(default).ToHashSet();
                // Existing v2 packages retain their durable checkpoint.
                // Do not admit their remaining images into a second package.
                foreach(var pending in new DurablePackageJournal(_database).Pending()
                    .Where(row=>row.Type==LegacyFacePreviewRecipe))
                {
                    var legacy=JsonSerializer.Deserialize<long[]>(pending.Payload)??Array.Empty<long>();
                    missing.ExceptWith(legacy.Skip(pending.CompletedSteps*8));
                }
                return missing.Order().ToArray();
            });
            if(ids.Length==0||_shutdownStarted||!FaceRecognitionEnabled)return;
            await _scheduler.EnqueueDurableRecipeAsync("face:preview-backfill:"+Guid.NewGuid().ToString("N"),
                FacePreviewRecipe,JsonSerializer.Serialize(ids),SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreviewBackfill",ex);}
    }

    private void RequestVisibleFacePreviews(long[] images)
    {
        if(_shutdownStarted||!FaceRecognitionEnabled)return;
        var now=DateTimeOffset.UtcNow;
        foreach(var id in images)
            if(!_visiblePreviewActive.Contains(id)&&(!_visiblePreviewRetry.TryGetValue(id,out var next)||next<=now))
                _visiblePreviewPending.Add(id);
        if(!_visiblePreviewRunning&&_visiblePreviewPending.Count>0)_=RunVisibleFacePreviewsAsync();
    }

    private async Task RunVisibleFacePreviewsAsync()
    {
        _visiblePreviewRunning=true;
        try
        {
            while(FaceRecognitionEnabled&&!_shutdownStarted&&_visiblePreviewPending.Count>0)
            {
                // Prioritize the most recently requested viewport. Only
                // one small derived-preview package owns the read lane.
                var ids=_visiblePreviewPending.Reverse().Take(4).ToArray();
                _visiblePreviewPending.ExceptWith(ids);_visiblePreviewActive.UnionWith(ids);
                var success=new HashSet<long>();
                try
                {
                    await _scheduler.EnqueueAsync("face:preview-visible:"+Guid.NewGuid().ToString("N"),
                        SchedulerPriority.Interactive,token=>
                        {
                            foreach(var id in ids)
                            {
                                token.ThrowIfCancellationRequested();
                                if(TryPrepareFacePreviews(id,token))success.Add(id);
                            }
                            return Task.CompletedTask;
                        },workKind:SchedulerWorkKind.FacePreviewRead);
                }
                finally
                {
                    _visiblePreviewActive.ExceptWith(ids);
                    foreach(var id in ids)
                    {
                        // Failures remain retryable without a tight loop.
                        // Successful crops can also be requested again if
                        // a new analysis invalidates their local receipt.
                        _visiblePreviewRetry[id]=DateTimeOffset.UtcNow.AddSeconds(success.Contains(id)?5:45);
                    }
                }
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.PreviewVisible",ex);}
        finally
        {
            _visiblePreviewRunning=false;
            if(FaceRecognitionEnabled&&!_shutdownStarted&&_visiblePreviewPending.Count>0)_=RunVisibleFacePreviewsAsync();
        }
    }
}
