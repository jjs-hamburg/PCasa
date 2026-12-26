using System.IO;
using System.Windows;
using System.Windows.Media;

namespace PCasa.App.Services;

public static class PngTransparency
{
    public static bool IsPng(string? name) =>
        string.Equals(Path.GetExtension(name),".png",StringComparison.OrdinalIgnoreCase);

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
