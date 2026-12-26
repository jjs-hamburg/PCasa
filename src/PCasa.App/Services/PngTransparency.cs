using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.CompilerServices;

namespace PCasa.App.Services;

public static class PngTransparency
{
    public static bool IsPng(string? name) =>
        string.Equals(Path.GetExtension(name),".png",StringComparison.OrdinalIgnoreCase);

    private sealed record Transparency(bool Value);
    private static readonly ConditionalWeakTable<BitmapSource,Transparency> Alpha=new();

    public static bool HasTransparency(BitmapSource bitmap)=>Alpha.GetValue(bitmap,source=>
    {
        var format=source.Format;
        if(source.Palette is { } palette&&!palette.Colors.Any(c=>c.A<255))
            return new Transparency(false);
        if(source.Palette is null&&format!=PixelFormats.Bgra32&&format!=PixelFormats.Pbgra32&&
            format!=PixelFormats.Rgba64&&format!=PixelFormats.Prgba64&&
            format!=PixelFormats.Rgba128Float&&format!=PixelFormats.Prgba128Float)
            return new Transparency(false);
        var rgba=new FormatConvertedBitmap(source,PixelFormats.Bgra32,null,0);
        int stride=checked(rgba.PixelWidth*4);
        var bytes=new byte[checked(stride*rgba.PixelHeight)];
        rgba.CopyPixels(bytes,stride,0);
        for(int i=3;i<bytes.Length;i+=4)if(bytes[i]<255)return new Transparency(true);
        return new Transparency(false);
    }).Value;

    public static DrawingBrush Pattern { get; } = Create();

    private static DrawingBrush Create()
    {
        var group=new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(190,190,190)),null,new RectangleGeometry(new Rect(0,0,16,16))));
        var dark=new SolidColorBrush(Color.FromRgb(143,143,143));
        group.Children.Add(new GeometryDrawing(dark,null,new RectangleGeometry(new Rect(0,0,8,8))));
        group.Children.Add(new GeometryDrawing(dark,null,new RectangleGeometry(new Rect(8,8,8,8))));
        var brush=new DrawingBrush(group){TileMode=TileMode.Tile,ViewportUnits=BrushMappingMode.Absolute,Viewport=new Rect(0,0,16,16),Stretch=Stretch.Fill};
        brush.Freeze();
        return brush;
    }
}
