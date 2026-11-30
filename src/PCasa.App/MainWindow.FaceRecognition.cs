using PCasa.App.Data;
using PCasa.App.Services;
using System.IO;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly FaceCatalogRepository _faceCatalog;
    private readonly LazyFaceTensors _faceTensors;
    private readonly FaceAnalysisScheduler _faceJobs;
    private readonly bool _faceRuntimeAvailable;
    private bool _faceAdmissionRunning;
    private bool _preferFaceIdle = true;
    private long _lastFaceRootId;

    private async Task AdmitFaceIdleAsync(string directory)
    {
        if (_faceAdmissionRunning || !_faceRuntimeAvailable || _shutdownStarted)
            return;
        _faceAdmissionRunning = true;
        try
        {
            // Admission does SQLite work off Dispatcher; the actual analysis
            // is exclusively a recipe of the existing scheduler.
            var token = _backgroundLifetime?.Token ?? default;
            await Task.Run(() => _faceJobs.EnqueueAsync(directory, true, false, token), token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Face.IdleAdmission", ex); }
        finally
        {
            _faceAdmissionRunning = false;
            if (!_shutdownStarted && !_backgroundMonitorClosing && !Dispatcher.HasShutdownStarted)
                RefreshBackgroundMonitor();
        }
    }

    private sealed class PCasaFaceRuntimeInference(bool available, IFaceInference inner) : IFaceInference
    {
        public FaceInferenceResult Analyze(FaceCatalogRepository.AnalysisTicket source,
            CancellationToken token)
        {
            EnsureAvailable();
            return inner.Analyze(source, token);
        }

        public bool AnalyzeAndPublish(FaceCatalogRepository.AnalysisTicket source,
            Func<FaceInferenceResult,bool> publish, CancellationToken token)
        {
            EnsureAvailable();
            return inner.AnalyzeAndPublish(source, publish, token);
        }

        private void EnsureAvailable()
        {
            if (!available)
                throw new InvalidOperationException("Face runtime is not installed.");
        }
    }
}
