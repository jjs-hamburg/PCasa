namespace PCasa.App.Services;

/// <summary>
/// One authority for deciding whether asynchronous Info results may update
/// the sidebar. A request snapshots the complete selection, not just its
/// single-photo projection. Success and failure use the same identity.
/// </summary>
public sealed class SidebarInfoRequestGate
{
    public readonly record struct Request(int Revision,string Mode,long[] ImageIds);
    private int _revision;

    public Request Begin(string mode,IReadOnlyCollection<long> selectedImageIds)
    {
        ArgumentNullException.ThrowIfNull(selectedImageIds);
        return new Request(++_revision,mode,selectedImageIds.ToArray());
    }

    public void Invalidate()=>++_revision;

    public static bool Matches(IReadOnlyCollection<long> expected,IReadOnlyCollection<long> current)
        =>expected.Count==current.Count&&expected.All(current.Contains);

    public bool IsCurrent(Request request,string? mode,IReadOnlyCollection<long> selectedImageIds)
        =>request.Revision==_revision&&string.Equals(request.Mode,mode,StringComparison.Ordinal)&&
          request.ImageIds is {Length:>0}&&Matches(request.ImageIds,selectedImageIds);
}
