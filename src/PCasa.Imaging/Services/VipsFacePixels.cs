using NetVips;

namespace PCasa.App.Services;

// Shared orientation, colour, alpha and resolution contract for import
// and backfill. No additional image cache, and no source modification.
internal static class VipsFacePixels
{
    internal const int MaxEdge=3200;
    internal static Image Load(string renderedPath,string originalPath,CancellationToken token,int maxEdge=MaxEdge)
    {
        using var decoded=VipsImageSource.LoadDisplayThumbnail(renderedPath,
            originalPath,maxEdge,maxEdge,token);
        using var color=decoded.Colourspace(Enums.Interpretation.Srgb);
        using var flat=color.HasAlpha()
            ? color.Flatten(background:new[]{255.0,255.0,255.0}) : color.Copy();
        using var bytes=flat.Cast(Enums.BandFormat.Uchar,shift:true);
        bytes.SetProgress(new Progress<int>(_=>{}),token);
        token.ThrowIfCancellationRequested();
        var resident=bytes.CopyMemory();
        try
        {
            token.ThrowIfCancellationRequested();
            if(resident.Bands!=3||Math.Max(resident.Width,resident.Height)>maxEdge)
                throw new InvalidDataException("Invalid upright face RGB dimensions.");
            return resident;
        }
        catch { resident.Dispose();throw; }
    }
}
