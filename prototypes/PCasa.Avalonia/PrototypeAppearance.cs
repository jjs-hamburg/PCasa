using System.Text.Json;

namespace PCasa.AvaloniaPrototype;

// Read visual preferences from the existing profile, never persist changes.
// A missing/invalid settings file leaves the prototype defaults in force.
internal sealed record PrototypeAppearance(double Size=190,double Spacing=10,int CaptionSize=10,bool FileNames=true,bool Bold=false,bool StatusIcons=true,string Shadow="Dezent")
{
    public static PrototypeAppearance Read(string dataRoot)
    {
        try
        {
            using var stream=new FileStream(Path.Combine(dataRoot,"appearance.json"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var doc=JsonDocument.Parse(stream);var j=doc.RootElement;
            double Number(string key,double fallback)=>j.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out var n)&&double.IsFinite(n)?n:fallback;
            bool Flag(string key,bool fallback)=>j.TryGetProperty(key,out var v)&&v.ValueKind is JsonValueKind.True or JsonValueKind.False?v.GetBoolean():fallback;
            string Text(string key,string fallback)=>j.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??fallback:fallback;
            var caption=(int)Number("ThumbnailFilenameFontSize",10);if(caption is not (10 or 12 or 14))caption=10;
            var shadow=Flag("ShowThumbnailShadows",true)?Text("ThumbnailShadowStrength","Dezent"):"Aus";
            return new(Math.Clamp(Number("ThumbnailWidth",190),72,600),Math.Clamp(Number("ThumbnailSpacing",10),0,160),caption,Flag("ShowThumbnailFileNames",true),Flag("BoldThumbnailFileNames",false),Flag("ShowThumbnailIcons",true),shadow);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException){return new();}
    }
}
