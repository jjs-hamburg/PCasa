namespace PCasa.App.Services;

// A single portable value for an embedded photograph in vCard 3 and 4.
// External URIs and unknown encodings are preserved but never fetched.
public static class ContactPhoto
{
    private const int MaxBytes=2*1024*1024;
    private static string? MediaType(byte[] bytes)
    {
        if(bytes.Length>=3&&bytes[0]==0xff&&bytes[1]==0xd8&&bytes[2]==0xff)return "jpeg";
        if(bytes.Length>=8&&bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))return "png";
        if(bytes.Length>=6&&(bytes.AsSpan(0,6).SequenceEqual("GIF87a"u8)||bytes.AsSpan(0,6).SequenceEqual("GIF89a"u8)))return "gif";
        if(bytes.Length>=12&&bytes.AsSpan(0,4).SequenceEqual("RIFF"u8)&&bytes.AsSpan(8,4).SequenceEqual("WEBP"u8))return "webp";
        if(bytes.Length>=2&&bytes[0]==66&&bytes[1]==77)return "bmp";
        return null;
    }
    public static ContactValue Create(byte[] bytes)
    {
        if(bytes.Length>MaxBytes||MediaType(bytes) is not string type)
            throw new InvalidDataException("Unsupported or oversized contact photo.");
        return new("PHOTO",new[]{"data:image/"+type+";base64,"+Convert.ToBase64String(bytes)});
    }
    private static byte[]? Decode(string encoded)
    {
        if(encoded.Length>MaxBytes*2)return null;
        try
        {
            var bytes=Convert.FromBase64String(encoded);
            return bytes.Length<=MaxBytes&&MediaType(bytes) is not null?bytes:null;
        }
        catch(FormatException){return null;}
    }
    public static ContactValue FromVCard(string prefix,string value)
    {
        byte[]? bytes=null;
        if(value.StartsWith("data:image/",StringComparison.OrdinalIgnoreCase))
        {
            int comma=value.IndexOf(',');
            if(comma>0&&value[..comma].EndsWith(";base64",StringComparison.OrdinalIgnoreCase))
                bytes=Decode(value[(comma+1)..]);
        }
        else if(prefix.Split(';').Any(p=>p.Equals("ENCODING=b",StringComparison.OrdinalIgnoreCase)||
            p.Equals("ENCODING=BASE64",StringComparison.OrdinalIgnoreCase)))bytes=Decode(value);
        return bytes is null?new(prefix,new[]{value}):Create(bytes);
    }
    public static byte[]? Read(ContactValue? value)
    {
        if(value is null||value.Prefix!="PHOTO"||value.Parts.Length!=1)return null;
        var data=value.Parts[0];var comma=data.IndexOf(',');
        return data.StartsWith("data:image/",StringComparison.Ordinal)&&comma>0?Decode(data[(comma+1)..]):null;
    }
    public static byte[]? Read(IReadOnlyDictionary<string,ContactValue[]> values)
        =>ContactProfile.Get(values,"PHOTO").Select(Read).FirstOrDefault(b=>b is not null);
    public static string WriteVCard(ContactValue value,string version)
    {
        var bytes=Read(value)??throw new InvalidDataException("Only embedded supported photos can be written.");
        var type=MediaType(bytes)!;
        return version=="3.0"
            ?"PHOTO;ENCODING=b;TYPE="+type.ToUpperInvariant()+":"+Convert.ToBase64String(bytes)
            :"PHOTO:"+Create(bytes).Parts[0];
    }
}

// UI-independent 3:4 crop geometry. Sliders describe available travel,
// not raw coordinates, so the complete crop always stays inside the image.
public readonly record struct ContactPhotoCrop(int X,int Y,int Width,int Height)
{
    public static ContactPhotoCrop Fit(int width,int height,double zoom,double horizontal,double vertical)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        zoom=Math.Clamp(zoom,1,8);
        double h=Math.Min(height,width*4.0/3.0)/zoom;
        int w=Math.Clamp((int)Math.Round(h*.75),1,width);
        int ch=Math.Clamp((int)Math.Round(h),1,height);
        int x=(int)Math.Round((width-w)*Math.Clamp(horizontal,0,1));
        int y=(int)Math.Round((height-ch)*Math.Clamp(vertical,0,1));
        return new(x,y,w,ch);
    }
}
