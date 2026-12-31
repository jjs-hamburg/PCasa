using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Avalonia.Threading;

namespace PCasa.AvaloniaPrototype;

// Avalonia equivalent of the Windows 22px gallery joystick. Native scrolling
// remains in ScrollViewer; the speed grip is not a position scrollbar.
internal sealed class GalleryScrollControl : Grid, IDisposable
{
    private readonly ScrollViewer _viewer;
    private readonly GallerySurface _gallery;
    private readonly Grid _track=new(){Background=Ui.B("Panel"),MinHeight=54};
    private readonly Border _grip;
    private readonly TranslateTransform _transform=new();
    private readonly DispatcherTimer _timer=new(){Interval=TimeSpan.FromMilliseconds(16)};
    private bool _dragging,_paging;
    private double _start,_distance,_pageStart,_pageTarget,_elapsed;
    private long _lastTick;
    public GalleryScrollControl(ScrollViewer viewer,GallerySurface gallery)
    {
        _viewer=viewer;_gallery=gallery;Width=22;Background=Ui.B("PanelAlt");RowDefinitions=new RowDefinitions("25,25,*,25,25");
        Arrow(0,"M8,4 L2,11 H14 Z M2,1 H14 V2.8 H2 Z","Eine Seite nach oben",()=>Page(-1));
        Arrow(1,"M8,3 L2,11 H14 Z","Eine Zeile nach oben",()=>Line(-1));
        Arrow(3,"M2,5 H14 L8,13 Z","Eine Zeile nach unten",()=>Line(1));
        Arrow(4,"M2,5 H14 L8,12 Z M2,13.2 H14 V15 H2 Z","Eine Seite nach unten",()=>Page(1));
        Ui.Put(this,_track,2);
        var glyphs=new Grid{IsHitTestVisible=false};
        glyphs.Children.Add(new ShapePath{Data=Geometry.Parse("M6,0 L0,9 H12 Z"),Width=12,Height=9,Stretch=Stretch.Uniform,Fill=Ui.B("MutedText"),VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,12,0,0)});
        glyphs.Children.Add(new ShapePath{Data=Geometry.Parse("M0,0 H12 L6,9 Z"),Width=12,Height=9,Stretch=Stretch.Uniform,Fill=Ui.B("MutedText"),VerticalAlignment=VerticalAlignment.Bottom,HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,0,0,12)});
        _grip=new Border{Height=86,Margin=new Thickness(1,0),VerticalAlignment=VerticalAlignment.Center,CornerRadius=new CornerRadius(4),Background=Ui.B("Selection"),BorderBrush=Ui.B("Divider"),BorderThickness=new Thickness(1),RenderTransform=_transform,Child=glyphs};
        ToolTip.SetTip(_grip,"Ziehen: Scrollgeschwindigkeit steuern");_track.Children.Add(_grip);
        _grip.PointerPressed+=(_,e)=>{if(!e.GetCurrentPoint(_grip).Properties.IsLeftButtonPressed)return;Stop();_dragging=true;_start=e.GetPosition(_track).Y;e.Pointer.Capture(_grip);Start();e.Handled=true;};
        _grip.PointerMoved+=(_,e)=>{if(!_dragging)return;double travel=Math.Max(0,(_track.Bounds.Height-_grip.Bounds.Height)/2);_distance=Math.Clamp(e.GetPosition(_track).Y-_start,-travel,travel);_transform.Y=_distance;e.Handled=true;};
        _grip.PointerReleased+=(_,e)=>{if(_dragging){e.Pointer.Capture(null);Stop();e.Handled=true;}};
        _grip.PointerCaptureLost+=(_,_)=>Stop();
        _track.PointerPressed+=(_,e)=>{if(e.GetCurrentPoint(_track).Properties.IsLeftButtonPressed&&!_dragging){Page(e.GetPosition(_track).Y<_track.Bounds.Height/2?-1:1);e.Handled=true;}};
        _timer.Tick+=(_,_)=>Tick();
    }
    private void Arrow(int row,string geometry,string description,Action invoke)
    {
        var b=new RepeatButton{Height=23,Margin=new Thickness(1),Padding=new Thickness(0),Focusable=false,Content=new ShapePath{Data=Geometry.Parse(geometry),Width=12,Height=12,Stretch=Stretch.Uniform,Fill=Ui.B("MutedText")}};
        b.Classes.Add("chrome");ToolTip.SetTip(b,description);b.Click+=(_,_)=>invoke();Ui.Put(this,b,row);
    }
    private double Extent=>Math.Max(0,_viewer.Extent.Height-_viewer.Viewport.Height);
    private void To(double y){var next=Math.Clamp(y,0,Extent);if(Math.Abs(_viewer.Offset.Y-next)>.01)_viewer.Offset=new Vector(0,next);}
    private void Line(int d){Stop();To(_gallery.AdjacentRow(_viewer.Offset.Y,d));}
    private void Page(int d){Stop();_pageStart=_viewer.Offset.Y;_pageTarget=Math.Clamp(_pageStart+d*Math.Max(1,_viewer.Viewport.Height*.9),0,Extent);_paging=true;_elapsed=0;Start();}
    private void Start(){_lastTick=Stopwatch.GetTimestamp();_timer.Start();}
    public void Stop(){_timer.Stop();_paging=_dragging=false;_distance=0;_transform.Y=0;}
    private void Tick()
    {
        var now=Stopwatch.GetTimestamp();var dt=Math.Clamp((now-_lastTick)/(double)Stopwatch.Frequency,0,.05);_lastTick=now;
        if(_dragging&&Math.Abs(_distance)>=9){var normalized=Math.Clamp((Math.Abs(_distance)-9)/165,0,1);var viewport=Math.Max(1,_viewer.Viewport.Height);To(_viewer.Offset.Y+Math.Sign(_distance)*dt*(.2*viewport+normalized*normalized*Math.Max(10*viewport,.05*Extent)));}
        else if(_paging){_elapsed+=dt;var t=Math.Clamp(_elapsed/.27,0,1);To(_pageStart+(_pageTarget-_pageStart)*(1-Math.Pow(1-t,3)));if(t>=1)Stop();}
    }
    public void Dispose()=>Stop();
}
