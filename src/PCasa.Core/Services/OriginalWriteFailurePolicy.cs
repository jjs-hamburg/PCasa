namespace PCasa.App.Services;

// A rejected local candidate never reaches the original. Unlike a generic
// IOException this is an integrity failure, not NAS readiness.
internal sealed class MetadataIntegrityException(string phase,Exception inner)
    : IOException(phase+": "+inner.Message,inner);

// Missing original is only permanent after positive absence evidence.
// A missing ExifTool executable or scratch file is different.
internal sealed class MissingOriginalWriteException(string path,Exception inner)
    : IOException("Originaldatei nachweislich nicht vorhanden: "+path,inner);

internal enum OriginalWriteDisposition { Park, DeferSource, Retry }

internal static class OriginalWriteFailurePolicy
{
    internal static bool IsPermanent(Exception error)
        => error is NotSupportedException or ExifToolStructuralException or
            MetadataIntegrityException or MissingOriginalWriteException;

    // Existing journal uses MaximumAttempts as the parked sentinel.
    // Keep historical records readable without migration or reactivation.
    internal static bool IsRecordedPermanent(string error)
        => error.StartsWith(nameof(NotSupportedException)+":",StringComparison.Ordinal) ||
           error.StartsWith(nameof(ExifToolStructuralException)+":",StringComparison.Ordinal) ||
           error.StartsWith(nameof(MetadataIntegrityException)+":",StringComparison.Ordinal) ||
           error.StartsWith(nameof(MissingOriginalWriteException)+":",StringComparison.Ordinal);

    internal static (OriginalWriteDisposition Disposition,Exception Error) Classify(
        Exception error,string? originalPath,SourceAvailabilityGate sources,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(IsPermanent(error))return (OriginalWriteDisposition.Park,error);
        if(!string.IsNullOrWhiteSpace(originalPath) &&
            (error is IOException or UnauthorizedAccessException or TimeoutException))
        {
            if(SourceAvailabilityGate.IsTransientNetworkError(error))
            {
                if (SourceAvailabilityGate.IsNetworkPath(originalPath))
                    sources.MarkUnavailable(originalPath);
                return (OriginalWriteDisposition.DeferSource,error);
            }
            if (error is TimeoutException && SourceAvailabilityGate.IsNetworkPath(originalPath))
            {
                sources.MarkUnavailable(originalPath);
                return (OriginalWriteDisposition.DeferSource,error);
            }
            if(!sources.CheckAfterSourceError(originalPath,token))
                return (OriginalWriteDisposition.DeferSource,error);
            if(error is FileNotFoundException &&
                SourceFilePresence.Probe(originalPath)==FilePresence.ConfirmedMissing)
                return (OriginalWriteDisposition.Park,new MissingOriginalWriteException(originalPath,error));
        }
        // Unknown/temporary failures retain the bounded retry budget.
        // Scheduler cancellation is decided by its actual token, not type.
        return (OriginalWriteDisposition.Retry,error);
    }
}
