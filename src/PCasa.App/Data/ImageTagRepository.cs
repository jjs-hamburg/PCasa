namespace PCasa.App.Data;

// Windows composition adapter. Native metadata reads and transactions are
// owned by the shared portable catalog service.
public sealed class ImageTagRepository : TagCatalogOperations
{
    public ImageTagRepository(LocalDatabase database) : base(database) { }

    public static string? ReadKeywords(string path)
        => ReadNativeKeywords(path);
}
