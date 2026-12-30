namespace PCasa.App.Services;

// Same source revision rule for inventory and import. Network creation
// times are not reliable revision evidence. A missing legacy local
// creation time is backfilled without re-decoding a healthy image.
internal static class SourceRevisionPolicy
{
    // A metadata-only edit is still a new physical file revision. Preserve
    // creation time, but never silently retain the preceding write stamp.
    internal static DateTime NextWriteTime(DateTime previous)
    {
        var now=DateTime.UtcNow;
        return now>previous?now:previous.AddMilliseconds(1);
    }

    internal static void MarkWritten(string path,DateTime previous)
    {
        File.SetLastWriteTimeUtc(path,NextWriteTime(previous));
        // Some shares round to coarse ticks. Confirm an observable revision.
        if(File.GetLastWriteTimeUtc(path)==previous)
            File.SetLastWriteTimeUtc(path,previous.AddSeconds(2));
        if(File.GetLastWriteTimeUtc(path)==previous)
            throw new IOException("File modification timestamp did not change: "+path);
    }

    internal static bool CreationChanged(bool network,long? indexed,long actual,bool requireKnown=false)
        => !network && (requireKnown ? indexed!=actual : indexed is >0 && indexed!=actual);

    internal static bool Matches(bool network,long indexedSize,long indexedModified,long? indexedCreated,
        long size,long modified,long created,bool requireKnownCreation=false)
        => indexedSize==size && indexedModified==modified &&
           !CreationChanged(network,indexedCreated,created,requireKnownCreation);
}
