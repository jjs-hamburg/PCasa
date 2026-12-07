using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Shapes;
using PCasa.App.Services;
using PCasa.App.Data;

namespace PCasa.App;

internal static class PersonPhotoPreview
{
    // Encode only the final crop, flattening alpha onto white as before.
    public static byte[] EncodeCrop(BitmapSource source,ContactPhotoCrop crop,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        BitmapSource selected=new CroppedBitmap(source,new Int32Rect(crop.X,crop.Y,crop.Width,crop.Height));
        double scale=Math.Min(1,512d/Math.Max(selected.PixelWidth,selected.PixelHeight));
        if(scale<1)selected=new TransformedBitmap(selected,new ScaleTransform(scale,scale));
        var pixels=new FormatConvertedBitmap(selected,PixelFormats.Pbgra32,null,0);
        int width=pixels.PixelWidth,height=pixels.PixelHeight;
        var rgba=new byte[checked(width*height*4)];pixels.CopyPixels(rgba,width*4,0);
        var rgb=new byte[checked(width*height*3)];
        for(int i=0,j=0;i<rgba.Length;i+=4,j+=3)
        {
            int white=255-rgba[i+3];
            rgb[j]=(byte)Math.Min(255,rgba[i]+white);
            rgb[j+1]=(byte)Math.Min(255,rgba[i+1]+white);
            rgb[j+2]=(byte)Math.Min(255,rgba[i+2]+white);
        }
        var opaque=BitmapSource.Create(width,height,96,96,PixelFormats.Bgr24,null,rgb,width*3);
        var encoder=new JpegBitmapEncoder{QualityLevel=90};encoder.Frames.Add(BitmapFrame.Create(opaque));
        using var output=new MemoryStream();encoder.Save(output);
        token.ThrowIfCancellationRequested();return output.ToArray();
    }
    public static BitmapSource? Load(byte[]? bytes)
    {
        if(bytes is null)return null;
        try
        {
            using var stream=new MemoryStream(bytes,false);
            var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
            var frame=decoder.Frames[0];
            frame.Freeze();return frame;
        }
        catch(Exception ex) when(ex is NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException)
        {return null;}
    }
}

internal sealed class PersonPhotoCropWindow : Window
{
    private BitmapSource _source;
    private BitmapSource? _pendingSource;
    private bool _edited;
    private readonly Canvas _surface=new(){ClipToBounds=true,Background=Brushes.Transparent};
    private readonly Image _photo=new(){Stretch=Stretch.Fill,IsHitTestVisible=false};
    private readonly Image _preview=new(){Stretch=Stretch.Uniform};
    private readonly Rectangle _frame=new(){Stroke=Brushes.White,StrokeThickness=2,Fill=Brushes.Transparent,IsHitTestVisible=false};
    private readonly Rectangle[] _handles=Enumerable.Range(0,4).Select(_=>new Rectangle{Width=10,Height=10,Fill=Brushes.White,Stroke=Brushes.Black,StrokeThickness=1,IsHitTestVisible=false}).ToArray();
    private readonly Rectangle[] _shade=Enumerable.Range(0,4).Select(_=>new Rectangle{Fill=new SolidColorBrush(Color.FromArgb(120,0,0,0)),IsHitTestVisible=false}).ToArray();
    private Rect _imageRect,_crop,_startCrop;
    private Point _start;
    private int _corner=-1;
    private bool _drag;
    public ContactPhotoCrop Crop{get;private set;}
    public PersonPhotoCropWindow(BitmapSource source,FacePersonOperations.Face? initialFace=null)
    {
        _source=source;Title=UiLanguage.T("Bildausschnitt");Width=900;Height=690;MinWidth=480;MinHeight=400;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=new Button{Content=UiLanguage.T("Übernehmen"),MinWidth=90,IsDefault=true};
        var cancel=new Button{Content=UiLanguage.T("Abbrechen"),MinWidth=90,IsCancel=true,Margin=new Thickness(8,0,0,0)};
        ok.Click+=(_,_)=>DialogResult=true;footer.Children.Add(ok);footer.Children.Add(cancel);
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var views=new Grid{Margin=new Thickness(0,0,0,10)};
        views.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(3,GridUnitType.Star)});
        views.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        _surface.Children.Add(_photo);
        foreach(var r in _shade)_surface.Children.Add(r);
        _surface.Children.Add(_frame);
        foreach(var h in _handles)_surface.Children.Add(h);
        views.Children.Add(_surface);
        _preview.Margin=new Thickness(12,0,0,0);Grid.SetColumn(_preview,1);views.Children.Add(_preview);root.Children.Add(views);
        _photo.Source=source;
        var fit=ContactPhotoCrop.Fit(source.PixelWidth,source.PixelHeight,1,.5,.5);
        _crop=new Rect(fit.X,fit.Y,fit.Width,fit.Height);
        ApplyInitialFace(initialFace);
        _surface.SizeChanged+=(_,_)=>Refresh();
        _surface.MouseLeftButtonDown+=BeginDrag;
        _surface.MouseMove+=MoveDrag;
        _surface.MouseLeftButtonUp+=(_,_)=>{_drag=false;_surface.ReleaseMouseCapture();ApplyPendingSource();};
        _surface.LostMouseCapture+=(_,_)=>{_drag=false;ApplyPendingSource();};
        _surface.MouseWheel+=(_,e)=>{_edited=true;SetCrop(_crop.X+_crop.Width/2,_crop.Y+_crop.Height/2,_crop.Width*Math.Pow(1.12,-e.Delta/120.0));Refresh();e.Handled=true;};
        Refresh();
    }
    public void ApplyInitialFace(FacePersonOperations.Face? face)
    {
        if(face is null||_edited)return;
        double w=Math.Max(face.Width*_source.PixelWidth*1.7,face.Height*_source.PixelHeight*1.7*.75);
        SetCrop((face.X+face.Width/2)*_source.PixelWidth,(face.Y+face.Height/2)*_source.PixelHeight,w);
        Refresh();
    }

    private Rect ProjectCrop(BitmapSource next)
    {
        double cx=(_crop.X+_crop.Width/2)/_source.PixelWidth*next.PixelWidth;
        double cy=(_crop.Y+_crop.Height/2)/_source.PixelHeight*next.PixelHeight;
        double max=Math.Min(next.PixelWidth,next.PixelHeight*.75);
        double w=Math.Clamp(_crop.Width/_source.PixelWidth*next.PixelWidth,Math.Min(1,max),max);
        double h=w/.75;
        return new Rect(Math.Clamp(cx-w/2,0,Math.Max(0,next.PixelWidth-w)),Math.Clamp(cy-h/2,0,Math.Max(0,next.PixelHeight-h)),w,h);
    }
    public void ReplaceSource(BitmapSource next)
    {
        if(ReferenceEquals(next,_source))return;
        if(_drag){_pendingSource=next;return;}
        _crop=ProjectCrop(next);_source=next;_photo.Source=next;Refresh();
    }
    private void ApplyPendingSource()
    {
        if(_pendingSource is not { } next)return;
        _pendingSource=null;ReplaceSource(next);
    }
    public ContactPhotoCrop CropFor(BitmapSource next)
    {
        var rect=ReferenceEquals(_source,next)?_crop:ProjectCrop(next);
        int x=Math.Clamp((int)Math.Round(rect.X),0,next.PixelWidth-1);
        int y=Math.Clamp((int)Math.Round(rect.Y),0,next.PixelHeight-1);
        return new ContactPhotoCrop(x,y,Math.Clamp((int)Math.Round(rect.Width),1,next.PixelWidth-x),
            Math.Clamp((int)Math.Round(rect.Height),1,next.PixelHeight-y));
    }
    private double MinimumCropWidth=>Math.Max(1,24d*Math.Max(_source.PixelWidth,_source.PixelHeight)/2400);
    private double Scale=>_imageRect.Width/_source.PixelWidth;
    private void SetCrop(double cx,double cy,double width)
    {
        double max=Math.Min(_source.PixelWidth,_source.PixelHeight*.75);
        width=Math.Clamp(width,Math.Min(MinimumCropWidth,max),max);double height=width/0.75;
        _crop=new Rect(Math.Clamp(cx-width/2,0,Math.Max(0,_source.PixelWidth-width)),
            Math.Clamp(cy-height/2,0,Math.Max(0,_source.PixelHeight-height)),width,height);
    }
    private Rect DisplayCrop()=>new(_imageRect.X+_crop.X*Scale,_imageRect.Y+_crop.Y*Scale,_crop.Width*Scale,_crop.Height*Scale);
    private static Point[] Corners(Rect r)=>new[]{r.TopLeft,r.TopRight,r.BottomLeft,r.BottomRight};
    private void BeginDrag(object sender,MouseButtonEventArgs e)
    {
        if(Scale<=0)return;
        _edited=true;
        _start=e.GetPosition(_surface);_startCrop=_crop;
        var corners=Corners(DisplayCrop());_corner=Array.FindIndex(corners,p=>(p-_start).Length<=13);
        if(_corner<0&&!DisplayCrop().Contains(_start))
        {
            SetCrop((_start.X-_imageRect.X)/Scale,(_start.Y-_imageRect.Y)/Scale,_crop.Width);
            _startCrop=_crop;Refresh();
        }
        _drag=_surface.CaptureMouse();e.Handled=true;
    }
    private void MoveDrag(object sender,MouseEventArgs e)
    {
        if(Scale<=0)return;
        var p=e.GetPosition(_surface);
        if(!_drag)
        {
            int i=Array.FindIndex(Corners(DisplayCrop()),c=>(c-p).Length<=13);
            _surface.Cursor=i==0||i==3?Cursors.SizeNWSE:i>=0?Cursors.SizeNESW:DisplayCrop().Contains(p)?Cursors.SizeAll:Cursors.Arrow;
            return;
        }
        if(_corner<0)
        {
            var d=(p-_start)/Scale;
            SetCrop(_startCrop.X+_startCrop.Width/2+d.X,_startCrop.Y+_startCrop.Height/2+d.Y,_startCrop.Width);
        }
        else
        {
            var anchor=Corners(_startCrop)[3-_corner];
            double x=(p.X-_imageRect.X)/Scale,y=(p.Y-_imageRect.Y)/Scale;
            int sx=_corner%2==0?-1:1,sy=_corner<2?-1:1;
            double maxW=Math.Min(sx<0?anchor.X:_source.PixelWidth-anchor.X,(sy<0?anchor.Y:_source.PixelHeight-anchor.Y)*.75);
            double w=Math.Clamp(Math.Max((x-anchor.X)*sx,(y-anchor.Y)*sy*.75),Math.Min(MinimumCropWidth,maxW),maxW);
            SetCrop(anchor.X+sx*w/2,anchor.Y+sy*w/.75/2,w);
        }
        Refresh();e.Handled=true;
    }
    private static void Place(FrameworkElement element,Rect r)
    {Canvas.SetLeft(element,r.X);Canvas.SetTop(element,r.Y);element.Width=Math.Max(0,r.Width);element.Height=Math.Max(0,r.Height);}
    private void Refresh()
    {
        int x=Math.Clamp((int)Math.Round(_crop.X),0,_source.PixelWidth-1),y=Math.Clamp((int)Math.Round(_crop.Y),0,_source.PixelHeight-1);
        Crop=new ContactPhotoCrop(x,y,Math.Clamp((int)Math.Round(_crop.Width),1,_source.PixelWidth-x),Math.Clamp((int)Math.Round(_crop.Height),1,_source.PixelHeight-y));
        _preview.Source=new CroppedBitmap(_source,new Int32Rect(Crop.X,Crop.Y,Crop.Width,Crop.Height));
        double scale=Math.Min(_surface.ActualWidth/_source.PixelWidth,_surface.ActualHeight/_source.PixelHeight);
        if(scale<=0)return;
        double w=_source.PixelWidth*scale,h=_source.PixelHeight*scale;
        _imageRect=new Rect((_surface.ActualWidth-w)/2,(_surface.ActualHeight-h)/2,w,h);
        Place(_photo,_imageRect);var r=DisplayCrop();Place(_frame,r);
        Place(_shade[0],new Rect(_imageRect.Left,_imageRect.Top,w,Math.Max(0,r.Top-_imageRect.Top)));
        Place(_shade[1],new Rect(_imageRect.Left,r.Bottom,w,Math.Max(0,_imageRect.Bottom-r.Bottom)));
        Place(_shade[2],new Rect(_imageRect.Left,r.Top,Math.Max(0,r.Left-_imageRect.Left),r.Height));
        Place(_shade[3],new Rect(r.Right,r.Top,Math.Max(0,_imageRect.Right-r.Right),r.Height));
        var corners=Corners(r);
        for(int i=0;i<4;i++){Canvas.SetLeft(_handles[i],corners[i].X-5);Canvas.SetTop(_handles[i],corners[i].Y-5);}
    }
}
