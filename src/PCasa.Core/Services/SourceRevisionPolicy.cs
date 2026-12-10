namespace PCasa.App.Services;

// Same source revision rule for inventory and import. Network creation
// times are not reliable revision evidence. A missing legacy local
// creation time is backfilled without re-decoding a healthy image.
internal static class SourceRevisionPolicy
{
    internal static bool CreationChanged(bool network,long? indexed,long actual,bool requireKnown=false)
        => !network && (requireKnown ? indexed!=actual : indexed is >0 && indexed!=actual);

    internal static bool Matches(bool network,long indexedSize,long indexedModified,long? indexedCreated,
        long size,long modified,long created,bool requireKnownCreation=false)
        => indexedSize==size && indexedModified==modified &&
           !CreationChanged(network,indexedCreated,created,requireKnownCreation);
}
