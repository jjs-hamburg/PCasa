using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PCasa.App.Controls;

public sealed partial class BrowseGallerySurface
{
    private Point? _rectangleOrigin;
    private Point _rectangleEnd;
    private HashSet<long>? _rectangleOriginal;
    private bool _rectangleAdditive, _rectangleActive;
    private ScrollViewer? _rectangleScroller;
    private DispatcherTimer? _rectangleTimer;
    internal Func<bool>? RectangleSelectionAllowed { get; set; }
    internal event Action<IReadOnlySet<long>>? RectangleSelectionCommitted;
    private static readonly Brush RectangleSelectionFill=new SolidColorBrush(Color.FromArgb(48,37,164,244));
    private static readonly Pen RectangleSelectionOutline=new(new SolidColorBrush(Color.FromRgb(37,164,244)),1);

    private bool BeginRectangleSelection(Point origin,ModifierKeys modifiers)
    {
        if(!CaptureMouse())return false;
        Focus();
        _rectangleOrigin=origin;
        _rectangleEnd=origin;
        _rectangleOriginal=new HashSet<long>(_selectedImageIds);
        _rectangleAdditive=modifiers.HasFlag(ModifierKeys.Control);
        for(DependencyObject? parent=VisualTreeHelper.GetParent(this);parent is not null;parent=VisualTreeHelper.GetParent(parent))
            if(parent is ScrollViewer scroll){_rectangleScroller=scroll;break;}
        _rectangleTimer??=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(30)};
        _rectangleTimer.Tick-=RectangleScrollTick;
        _rectangleTimer.Tick+=RectangleScrollTick;
        _rectangleTimer.Start();
        return true;
    }

    private void RectangleScrollTick(object? sender,EventArgs e)
    {
        if(_rectangleOrigin is null||Mouse.LeftButton!=MouseButtonState.Pressed||
            RectangleSelectionAllowed?.Invoke()!=true){CancelRectangleSelection();return;}
        if(!_rectangleActive||_rectangleScroller is not { } scroll)return;
        var pointer=Mouse.GetPosition(scroll);
        var delta=MainWindow.FolderDragScrollDelta(Math.Clamp(pointer.Y,0,scroll.ViewportHeight),scroll.ViewportHeight);
        if(delta!=0)
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset+delta,0,scroll.ScrollableHeight));
        UpdateRectangleSelection(Mouse.GetPosition(this));
    }

    internal HashSet<long> RectangleHits(Rect rectangle)
    {
        EnsureLayout();
        var result=new HashSet<long>();
        if(DuplicateMode||rectangle.IsEmpty)return result;
        foreach(var section in SectionsIntersecting(rectangle.Top,rectangle.Bottom))
        {
            if(section.ImageCount<=0||rectangle.Bottom<section.ImagesTop)continue;
            int first=RowAt(section,rectangle.Top-section.ImagesTop);
            int last=RowAt(section,rectangle.Bottom-section.ImagesTop);
            for(int row=first;row<=last;row++)
            for(int col=0;col<section.ColumnCount;col++)
            {
                int relative=row*section.ColumnCount+col;
                if(relative>=section.ImageCount)break;
                var entry=_index[section.StartImageIndex+relative];
                var box=new Rect(ImageColumnLeft(section,col),section.ImagesTop+section.RowOffsets[row],
                    _thumbnailWidth,section.RowImageHeights[row]);
                int turns=_previewRotations.GetValueOrDefault(entry.ImageId);
                var actual=FitInto(box,(turns&1)==0?entry.PixelWidth:entry.PixelHeight,
                    (turns&1)==0?entry.PixelHeight:entry.PixelWidth);
                if(rectangle.IntersectsWith(actual))result.Add(entry.ImageId);
            }
        }
        return result;
    }

    private void UpdateRectangleSelection(Point pointer)
    {
        if(_rectangleOrigin is not Point origin)return;
        pointer=new Point(Math.Clamp(pointer.X,0,Math.Max(0,ActualWidth)),
            Math.Clamp(pointer.Y,0,Math.Max(0,_totalHeight)));
        if(!_rectangleActive&&!PassedDragThreshold(origin,pointer))return;
        if(_rectangleActive&&pointer==_rectangleEnd)return;
        _rectangleActive=true;_rectangleEnd=pointer;
        var hits=RectangleHits(new Rect(origin,pointer));
        if(_rectangleAdditive&&_rectangleOriginal is not null)hits.UnionWith(_rectangleOriginal);
        SetSelection(hits);
        base.InvalidateVisual();
    }

    private bool FinishRectangleSelection(Point end)
    {
        if(_rectangleOrigin is null)return false;
        UpdateRectangleSelection(end);
        var selection=_rectangleActive?new HashSet<long>(_selectedImageIds):null;
        bool additive=_rectangleAdditive;
        EndRectangleSelection();
        if(selection is not null)RectangleSelectionCommitted?.Invoke(selection);
        else if(!additive)EmptyAreaClicked?.Invoke(this,EventArgs.Empty);
        return true;
    }

    private void EndRectangleSelection()
    {
        _rectangleOrigin=null;_rectangleOriginal=null;_rectangleActive=false;
        _rectangleScroller=null;_rectangleTimer?.Stop();
        if(IsMouseCaptured)ReleaseMouseCapture();
        base.InvalidateVisual();
    }

    private void CancelRectangleSelection()
    {
        if(_rectangleOrigin is null)return;
        if(_rectangleOriginal is { } initial)SetSelection(initial);
        EndRectangleSelection();
    }

    private void DrawRectangleSelection(DrawingContext dc)
    {
        if(_rectangleActive&&_rectangleOrigin is Point start)
            dc.DrawRectangle(RectangleSelectionFill,RectangleSelectionOutline,new Rect(start,_rectangleEnd));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {CancelRectangleSelection();base.OnLostMouseCapture(e);}

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if(e.Key==Key.Escape&&_rectangleOrigin is not null)
        {CancelRectangleSelection();e.Handled=true;return;}
        base.OnPreviewKeyDown(e);
    }
}
