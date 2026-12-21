using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Input;
using System.Globalization;
using PCasa.App.Services;

namespace PCasa.App.Controls;

// Fixed-cell, pixel-scrolled virtual gallery with optional group headers.
 // The native ListBox owns
// selection (including unrealized cells). Only viewport rows and one margin
// are realized, regardless of the number of observations in the selection.
public sealed class FaceReviewWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileSizeProperty=DependencyProperty.Register(
        nameof(TileSize),typeof(double),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata(132d,FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double TileSize {get=>(double)GetValue(TileSizeProperty);set=>SetValue(TileSizeProperty,value);}
    // DynamicResource replacements must invalidate the drawing, not only
    // update WPF controls. DrawingContext retains the previous brush until
    // an AffectsRender property changes.
    public static readonly DependencyProperty GroupTextBrushProperty=DependencyProperty.Register(
        nameof(GroupTextBrush),typeof(Brush),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush,FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush GroupTextBrush {get=>(Brush)GetValue(GroupTextBrushProperty);set=>SetValue(GroupTextBrushProperty,value);}
    public static readonly DependencyProperty GroupDividerBrushProperty=DependencyProperty.Register(
        nameof(GroupDividerBrush),typeof(Brush),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata(SystemColors.ControlDarkBrush,FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush GroupDividerBrush {get=>(Brush)GetValue(GroupDividerBrushProperty);set=>SetValue(GroupDividerBrushProperty,value);}
    public static readonly DependencyProperty GroupHeaderBrushProperty=DependencyProperty.Register(
        nameof(GroupHeaderBrush),typeof(Brush),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata(SystemColors.ControlBrush,FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush GroupHeaderBrush {get=>(Brush)GetValue(GroupHeaderBrushProperty);set=>SetValue(GroupHeaderBrushProperty,value);}
    private double _extent,_viewport,_width,_offset;
    private double _cellWidth=144,_cellHeight=166;
    private int _columns=1;
    private int[]? _groupIndex;
    // One shelf may hold several small groups; a multi-row group occupies
    // the whole shelf width. Item tops remain monotonic in ListBox order.
    private sealed record GroupSpan(int Start,int End,int Column,int Columns,int Row,int Shelf,int Rows,bool IsGroup,bool HeaderSpace,string Name="");
    private GroupSpan[] _groups=[];
    private int _dropGroupStart=-1;
    internal void SetDropGroup(int start)
    {if(_dropGroupStart==start)return;_dropGroupStart=start;InvalidateVisual();}
    private const double HeaderHeight=28,GroupGap=16,GroupRadius=12;
    private Point _headerPress;
    private MainWindow.ManualFaceReviewRow? _headerDragRow;
    public static readonly DependencyProperty ShadowStrengthProperty=DependencyProperty.Register(
        nameof(ShadowStrength),typeof(string),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata("Aus",FrameworkPropertyMetadataOptions.AffectsRender));
    public string ShadowStrength {get=>(string)GetValue(ShadowStrengthProperty);set=>SetValue(ShadowStrengthProperty,value);}
    private FaceReviewListBox? _selectionOwner;

    public FaceReviewWrapPanel()
    {
        Unloaded+=(_,_)=>ObserveSelection(null);
    }
    private void ObserveSelection(FaceReviewListBox? owner)
    {
        if(ReferenceEquals(owner,_selectionOwner))return;
        if(_selectionOwner is not null)_selectionOwner.SelectionChanged-=OwnerSelectionChanged;
        _selectionOwner=owner;
        if(owner is not null)owner.SelectionChanged+=OwnerSelectionChanged;
    }
    private void OwnerSelectionChanged(object sender,SelectionChangedEventArgs e)=>InvalidateVisual();
    private int _layoutCount=-1,_layoutColumns;
    internal void RefreshGeometry(){_layoutCount=-1;_groupIndex=null;_groups=[];InvalidateMeasure();InvalidateVisual();}
    internal (object Item,double RelativeY)? CaptureAnchor()
    {
        if(_selectionOwner is not { } list||_layoutCount<=0||list.Items.Count!=_layoutCount)return null;
        int first=FirstIndexAtHeight(Math.Max(0,_offset-_cellHeight),_layoutCount);
        for(int i=first;i<_layoutCount;i++)
            if(ItemTop(i)+_cellHeight>_offset)return(list.Items[i],ItemTop(i)-_offset);
        return null;
    }
    internal void RestoreAnchor((object Item,double RelativeY) anchor)
    {
        if(_selectionOwner is not { } list||_layoutCount!=list.Items.Count)return;
        int index=list.Items.IndexOf(anchor.Item);
        if(index>=0)SetVerticalOffset(ItemTop(index)-anchor.RelativeY);
    }
    internal int Neighbor(int index,Key key)
    {
        if(index<0||index>=_layoutCount)return -1;
        if(key==Key.Left)return Math.Max(0,index-1);
        if(key==Key.Right)return Math.Min(_layoutCount-1,index+1);
        double y=ItemTop(index),x=ItemLeft(index);int best=index;
        double dy=double.PositiveInfinity,dx=double.PositiveInfinity;
        for(int i=0;i<_layoutCount;i++)
        {
            double d=key==Key.Up?y-ItemTop(i):ItemTop(i)-y;
            if(d<=.01)continue;
            double horizontal=Math.Abs(ItemLeft(i)-x);
            if(d<dy-.01||Math.Abs(d-dy)<.01&&horizontal<dx){best=i;dy=d;dx=horizontal;}
        }
        return best;
    }

    private bool _layoutGrouped;

    // Group geometry is separate from the single native selection and the
    // item generator. Only viewport containers are realized.
    private static GroupSpan[] BuildGroupedLayout(long?[] identities,int columns)
    {
        var groups=new List<GroupSpan>();
        int col=0,row=0,shelf=0;
        for(int start=0;start<identities.Length;)
        {
            int end=start+1;
            // Null is a layout run of loose faces, never a visual group.
            while(end<identities.Length&&identities[end]==identities[start])end++;
            int size=end-start,width=Math.Min(columns,size),height=(size+width-1)/width;
            if(col+width>columns){row++;shelf++;col=0;}
            groups.Add(new GroupSpan(start,end,col,width,row,shelf,height,identities[start].HasValue,identities[start].HasValue));
            col+=width;
            if(col==columns){row+=height;shelf++;col=0;}
            start=end;
        }
        var headerShelves=groups.Where(g=>g.IsGroup).Select(g=>g.Shelf).ToHashSet();
        return groups.Select(g=>g with {HeaderSpace=headerShelves.Contains(g.Shelf)}).ToArray();
    }
    private void EnsureGroupSlots(ItemsControl owner,int count)
    {
        bool grouped=count>0&&owner.Items[0] is MainWindow.ManualFaceReviewRow{Grouped:true};
        if(_layoutCount==count&&_layoutColumns==_columns&&_layoutGrouped==grouped)return;
        _layoutCount=count;_layoutColumns=_columns;_layoutGrouped=grouped;
        if(!grouped){_groupIndex=null;_groups=[];return;}
        var rows=owner.Items.Cast<MainWindow.ManualFaceReviewRow>().ToArray();
        _groups=BuildGroupedLayout(rows.Select(r=>r.DisplayGroupId).ToArray(),_columns)
            .Select(g=>g with {Name=rows[g.Start].DisplayGroupName}).ToArray();
        _groupIndex=new int[count];
        for(int group=0;group<_groups.Length;group++)
            for(int i=_groups[group].Start;i<_groups[group].End;i++)_groupIndex[i]=group;
    }
    private double ItemLeft(int index)
    {
        if(_groupIndex is null)return index%_columns*_cellWidth;
        var g=_groups[_groupIndex[index]];
        return (g.Column+(index-g.Start)%g.Columns)*_cellWidth;
    }
    private double ItemTop(int index)
    {
        if(_groupIndex is null)return index/_columns*_cellHeight;
        var g=_groups[_groupIndex[index]];
        return GroupTop(g)+GroupHeaderSpace(g)+(index-g.Start)/g.Columns*_cellHeight;
    }
    private double GroupTop(GroupSpan g)=>g.Row*_cellHeight+g.Shelf*(HeaderHeight+GroupGap);
    private static double GroupHeaderSpace(GroupSpan g)=>g.HeaderSpace?HeaderHeight:0;
    private double GroupBottom(GroupSpan g)=>GroupTop(g)+GroupHeaderSpace(g)+g.Rows*_cellHeight;
    private double GroupLeft(GroupSpan g)=>g.Column*_cellWidth;
    private double GroupWidth(GroupSpan g)=>g.Columns*_cellWidth;
    private Rect GroupCardRect(GroupSpan g)=>new(GroupLeft(g)+1,GroupTop(g)+1,
        Math.Max(1,GroupWidth(g)-16),Math.Max(1,GroupBottom(g)-GroupTop(g)-10));
    private int FirstGroupAtHeight(double height)
    {
        int lo=0,hi=_groups.Length;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(GroupBottom(_groups[mid])<height)lo=mid+1;else hi=mid;
        }
        return lo;
    }
    private int FirstIndexAtHeight(double height,int count)
    {
        int lo=0,hi=count;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(ItemTop(mid)<height)lo=mid+1;else hi=mid;
        }
        return lo;
    }

    private static Brush GroupCardFill(Brush source)
    {
        if(source is not SolidColorBrush solid)return source;
        var c=solid.Color;
        byte Darken(byte channel)=>(byte)Math.Max(0,channel-Math.Max(2,(int)Math.Round(channel*.03)));
        var brush=new SolidColorBrush(Color.FromArgb(c.A,Darken(c.R),Darken(c.G),Darken(c.B)));
        brush.Freeze();return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if(_selectionOwner is not { } list||_width<12)return;
        // Header and outline occupy only the visible viewport; no extra
        // ListBox items or off-screen WPF containers are created.
        var textBrush=GroupTextBrush;
        var divider=GroupDividerBrush;
        var groupFill=GroupCardFill(GroupHeaderBrush);
        var outline=new Pen(divider,1);
        dc.PushClip(new RectangleGeometry(new Rect(0,0,_width,_viewport)));
        HashSet<object>? selectedItems=null;
        for(int gi=FirstGroupAtHeight(_offset);gi<_groups.Length;gi++)
        {
            var g=_groups[gi];
            double top=GroupTop(g)-_offset;
            if(top>_viewport)break;
            if(!g.IsGroup)continue;
            double left=GroupLeft(g),width=GroupWidth(g);
            if(width<12)continue;
            bool dropTarget=g.Start==_dropGroupStart;
            var headerText=dropTarget?SystemColors.HighlightTextBrush:textBrush;
            var card=GroupCardRect(g);card.Offset(0,-_offset);
            BrowseGallerySurface.DrawThumbnailShadow(dc,card,ShadowStrength,GroupRadius);
            dc.DrawRoundedRectangle(groupFill,dropTarget?new Pen(SystemColors.HighlightBrush,3):outline,card,GroupRadius,GroupRadius);
            if(top+HeaderHeight<0)continue;
            if(dropTarget)dc.DrawRoundedRectangle(SystemColors.HighlightBrush,null,
                new Rect(left+2,top+1,Math.Max(1,width-18),HeaderHeight-1),GroupRadius,GroupRadius);
            var label=UiLanguage.Format("{0} ({1:N0})",g.Name,g.End-g.Start);
            var ft=new FormattedText(label,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
                PcasaTypography.Regular,12,headerText,VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {MaxTextWidth=Math.Max(1,width-48),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            dc.DrawText(ft,new Point(left+27,top+(HeaderHeight-ft.Height)/2));
            selectedItems??=list.SelectedItems.Cast<object>().ToHashSet();
            int selected=0;
            if(selectedItems.Count>0)
                for(int i=g.Start;i<g.End;i++)if(selectedItems.Contains(list.Items[i]))selected++;
            var check=new Rect(left+7,top+(HeaderHeight-14)/2,14,14);
            dc.DrawRectangle(null,new Pen(headerText,1),check);
            if(selected>0)
            {
                var mark=new FormattedText(selected==g.End-g.Start?"✓":"–",CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,PcasaTypography.Regular,12,headerText,VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(mark,new Point(check.X+(check.Width-mark.Width)/2,check.Y+(check.Height-mark.Height)/2));
            }
        }
        if(list.KeyboardItem is { } focused&&list.Items.IndexOf(focused) is int index&&index>=0&&index<_layoutCount)
            dc.DrawRectangle(null,new Pen(GroupTextBrush,1),new Rect(ItemLeft(index)+1,ItemTop(index)-_offset+1,
                Math.Max(0,_cellWidth-18),Math.Max(0,_cellHeight-14)));
        dc.Pop();
    }

    // Hit the complete group rectangle, including unused slots and margins.
    // The panel's geometry is the authority for both feedback and Drop;
    // WPF's recycled tile/OriginalSource is not a reliable drop target.
    internal (bool Inside,int GroupStart,int TileIndex) GroupDropHit(Point point)
    {
        if(point.X<0||point.X>=_width||point.Y<0||point.Y>=_viewport)
            return (false,-1,-1);
        double y=point.Y+_offset;
        for(int i=FirstGroupAtHeight(y);i<_groups.Length;i++)
        {
            var g=_groups[i];double top=GroupTop(g),left=GroupLeft(g);
            if(y<top)break;
            if(y>=GroupBottom(g)||point.X<left||point.X>=left+GroupWidth(g))continue;
            if(g.IsGroup&&!GroupCardRect(g).Contains(new Point(point.X,y)))continue;
            int tile=-1;
            var header=GroupHeaderSpace(g);
            if(y>=top+header)
            {
                int row=(int)((y-top-header)/_cellHeight);
                int column=(int)((point.X-left)/_cellWidth);
                int index=g.Start+row*g.Columns+column;
                if(index>=g.Start&&index<g.End&&
                   (g.IsGroup||new Rect(ItemLeft(index),ItemTop(index),Math.Max(1,_cellWidth-16),_cellHeight-12).Contains(new Point(point.X,y))))tile=index;
            }
            return (true,g.IsGroup?g.Start:-1,tile);
        }
        return (true,-1,-1);
    }

    internal int GroupHeaderAt(Point point)
    {
        double y=point.Y+_offset;
        for(int i=FirstGroupAtHeight(y);i<_groups.Length;i++)
        {
            var g=_groups[i];double top=GroupTop(g);
            if(y<top)break;
            if(g.IsGroup&&y<top+HeaderHeight&&GroupCardRect(g).Contains(new Point(point.X,y)))return g.Start;
        }
        return -1;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if(_selectionOwner is { } list&&_groups.Length>0)
        {
            var point=e.GetPosition(this);
            int start=GroupHeaderAt(point);
            if(start>=0&&list.Items[start] is MainWindow.ManualFaceReviewRow row)
            {
                var g=_groups[_groupIndex![start]];
                list.SelectFaceGroup(g.Start,g.End-g.Start,
                    (Keyboard.Modifiers&ModifierKeys.Control)!=0,
                    (Keyboard.Modifiers&ModifierKeys.Shift)!=0);
                _headerPress=point;
                if(CaptureMouse())_headerDragRow=row;
                e.Handled=true;
                return;
            }
        }
        if(_selectionOwner is { } owner&&e.OriginalSource is DependencyObject source&&
            ItemsControl.ContainerFromElement(owner,source) is null)
        {
            owner.ClearFaceSelection();e.Handled=true;return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }
    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if(_headerDragRow is not { } row)return;
        if(e.LeftButton!=MouseButtonState.Pressed){EndHeaderGesture();return;}
        var p=e.GetPosition(this);
        if(Math.Abs(p.X-_headerPress.X)<SystemParameters.MinimumHorizontalDragDistance&&
           Math.Abs(p.Y-_headerPress.Y)<SystemParameters.MinimumVerticalDragDistance)return;
        EndHeaderGesture();
        e.Handled=true;
        _selectionOwner?.RequestGroupDrag(row);
    }
    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if(_headerDragRow is not null){EndHeaderGesture();e.Handled=true;}
        base.OnPreviewMouseLeftButtonUp(e);
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _headerDragRow=null;
        base.OnLostMouseCapture(e);
    }
    private void EndHeaderGesture()
    {
        _headerDragRow=null;
        if(IsMouseCaptured)ReleaseMouseCapture();
    }
    public bool CanVerticallyScroll {get;set;}=true;
    public bool CanHorizontallyScroll {get;set;}
    public double ExtentWidth=>_width;
    public double ExtentHeight=>_extent;
    public double ViewportWidth=>_width;
    public double ViewportHeight=>_viewport;
    public double HorizontalOffset=>0;
    public double VerticalOffset=>_offset;
    public ScrollViewer? ScrollOwner {get;set;}
    protected override Size MeasureOverride(Size availableSize)
    {
        var owner=ItemsControl.GetItemsOwner(this);
        if(owner is null)return new Size();
        int count=owner.Items.Count;
        var width=double.IsFinite(availableSize.Width)?Math.Max(1,availableSize.Width):Math.Max(1,ActualWidth);
        var height=double.IsFinite(availableSize.Height)?Math.Max(0,availableSize.Height):Math.Max(0,ActualHeight);
        var cell=Math.Clamp(double.IsFinite(TileSize)?TileSize:132,64,300);
        _cellWidth=Math.Min(width,cell+28);_cellHeight=cell+46;
        _columns=Math.Max(1,(int)Math.Floor(width/_cellWidth));
        ObserveSelection(owner as FaceReviewListBox);
        EnsureGroupSlots(owner,count);
        double extent=count==0?0:ItemTop(count-1)+_cellHeight+(_groups.Length>0?GroupGap:0);
        double offset=Math.Clamp(_offset,0,Math.Max(0,extent-height));
        bool changed=_width!=width||_viewport!=height||_extent!=extent||_offset!=offset;
        _width=width;_viewport=height;_extent=extent;_offset=offset;
        if(changed)ScrollOwner?.InvalidateScrollInfo();
        int first=FirstIndexAtHeight(Math.Max(0,_offset-_cellHeight),count);
        int end=FirstIndexAtHeight(_offset+height+_cellHeight,count);
        InvalidateVisual();
        // WPF connects the generator lazily on the FIRST access to
        // InternalChildren. Capture the collection before the generator;
        // otherwise the initial layout retains a null generator reference.
        var children=InternalChildren;
        var gen=ItemContainerGenerator;
        if(gen is null)return new Size(width,height);
        // Remove in reverse generator order to keep indices stable.
        for(int i=children.Count-1;i>=0;i--)
        {
            var pos=new GeneratorPosition(i,0);
            int index=gen.IndexFromGeneratorPosition(pos);
            if(index>=first&&index<end)continue;
            gen.Remove(pos,1);RemoveInternalChildRange(i,1);
        }
        if(first<end)
        {
            var pos=gen.GeneratorPositionFromIndex(first);
            int childIndex=pos.Offset==0?pos.Index:pos.Index+1;
            using(gen.StartAt(pos,GeneratorDirection.Forward,true))
            {
                for(int index=first;index<end;index++,childIndex++)
                {
                    if(gen.GenerateNext(out bool fresh) is not UIElement child)break;
                    if(fresh)
                    {
                        if(childIndex>=InternalChildren.Count)AddInternalChild(child);
                        else InsertInternalChild(childIndex,child);
                        gen.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(Math.Max(1,_cellWidth-16),_cellHeight-12));
                }
            }
        }
        return new Size(width,height);
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        var children=InternalChildren;
        var gen=ItemContainerGenerator;
        if(gen is null)return finalSize;
        for(int i=0;i<children.Count;i++)
        {
            int index=gen.IndexFromGeneratorPosition(new GeneratorPosition(i,0));
            if(index<0)continue;
            children[i].Arrange(new Rect(ItemLeft(index),
                ItemTop(index)-_offset,Math.Max(1,_cellWidth-16),_cellHeight-12));
        }
        return finalSize;
    }
    protected override void OnItemsChanged(object sender,ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender,args);
        _layoutCount=-1;_groupIndex=null;_groups=[];
        if(args.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            if(InternalChildren.Count>0)RemoveInternalChildRange(0,InternalChildren.Count);
        }
        else if(args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove
            or System.Collections.Specialized.NotifyCollectionChangedAction.Replace
            or System.Collections.Specialized.NotifyCollectionChangedAction.Move)
        {
            int index=args.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Move
                ?args.OldPosition.Index:args.Position.Index;
            if(args.ItemUICount>0&&index>=0&&index+args.ItemUICount<=InternalChildren.Count)
                RemoveInternalChildRange(index,args.ItemUICount);
        }
        InvalidateMeasure();
    }
    protected override void BringIndexIntoView(int index)
    {
        if(index<0||index>=_layoutCount)return;
        double top=ItemTop(index);
        if(top<_offset)SetVerticalOffset(top);
        else if(top+_cellHeight>_offset+_viewport)SetVerticalOffset(top+_cellHeight-_viewport);
    }
    public Rect MakeVisible(Visual visual,Rect rectangle)
    {
        var owner=ItemsControl.GetItemsOwner(this);
        if(owner is null)return rectangle;
        var container=ItemsControl.ContainerFromElement(owner,visual);
        int index=container is null?-1:owner.ItemContainerGenerator.IndexFromContainer(container);
        if(index<0)return rectangle;
        BringIndexIntoView(index);
        return new Rect(ItemLeft(index),ItemTop(index)-_offset,_cellWidth,_cellHeight);
    }
    public void SetVerticalOffset(double offset)
    {
        if(!double.IsFinite(offset))return;
        offset=Math.Clamp(offset,0,Math.Max(0,_extent-_viewport));
        if(Math.Abs(offset-_offset)<.01)return;
        _offset=offset;ScrollOwner?.InvalidateScrollInfo();InvalidateMeasure();
    }
    public void SetHorizontalOffset(double offset){}
    public void LineUp()=>SetVerticalOffset(_offset-24);
    public void LineDown()=>SetVerticalOffset(_offset+24);
    public void MouseWheelUp()=>SetVerticalOffset(_offset-24);
    public void MouseWheelDown()=>SetVerticalOffset(_offset+24);
    public void PageUp()=>SetVerticalOffset(_offset-_viewport);
    public void PageDown()=>SetVerticalOffset(_offset+_viewport);
    public void LineLeft(){}
    public void LineRight(){}
    public void MouseWheelLeft(){}
    public void MouseWheelRight(){}
    public void PageLeft(){}
    public void PageRight(){}
}

// The group header changes the same native Extended selection atomically.
// No separate selection store: STRG-click on any individual tile still
// uses the normal WPF behavior, and actions read SelectedItems as before.
public sealed class FaceReviewListBox : ListBox
{
    private object? _gestureAnchor,_keyboardItem;
    public static readonly DependencyProperty ShadowStrengthProperty=DependencyProperty.Register(
        nameof(ShadowStrength),typeof(string),typeof(FaceReviewListBox),new PropertyMetadata("Aus"));
    public string ShadowStrength {get=>(string)GetValue(ShadowStrengthProperty);set=>SetValue(ShadowStrengthProperty,value);}
    internal Action<MainWindow.ManualFaceReviewRow>? GroupDragRequested {get;set;}
    internal void RequestGroupDrag(MainWindow.ManualFaceReviewRow row)=>GroupDragRequested?.Invoke(row);
    private FaceReviewWrapPanel? FacePanel()
    {
        FaceReviewWrapPanel? Find(DependencyObject node)
        {
            if(node is FaceReviewWrapPanel panel)return panel;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                if(Find(VisualTreeHelper.GetChild(node,i)) is { } child)return child;
            return null;
        }
        return Find(this);
    }
    internal (bool Inside,int GroupStart,object? Target,bool IsTile) FaceGroupDropAt(Point point)
    {
        var panel=FacePanel();
        if(panel is null)return (false,-1,null,false);
        var hit=panel.GroupDropHit(TranslatePoint(point,panel));
        int index=hit.TileIndex>=0?hit.TileIndex:hit.GroupStart;
        return (hit.Inside,hit.GroupStart,index>=0&&index<Items.Count?Items[index]:null,hit.TileIndex>=0);
    }
    internal bool ScrollFaceDrag(Point point)
    {
        if(FacePanel() is not { } panel)return false;
        var p=TranslatePoint(point,panel);
        if(p.X<0||p.X>panel.ActualWidth)return false;
        double delta=MainWindow.FolderDragScrollDelta(p.Y,panel.ViewportHeight);
        if(delta==0)return false;
        panel.SetVerticalOffset(panel.VerticalOffset+delta);
        return true;
    }
    internal void HighlightFaceDropGroup(int index)=>FacePanel()?.SetDropGroup(index);
    public void RefreshFaceGeometry()=>FacePanel()?.RefreshGeometry();
    public (object Item,double RelativeY)? CaptureReviewAnchor()=>FacePanel()?.CaptureAnchor();
    public void RestoreReviewAnchor((object Item,double RelativeY) anchor)
    {
        UpdateLayout();FacePanel()?.RestoreAnchor(anchor);
    }
    public double CaptureReviewOffset()=>FacePanel()?.VerticalOffset??0;
    public void RestoreReviewOffset(double offset)
    {
        UpdateLayout();FacePanel()?.SetVerticalOffset(offset);
    }
    public void SelectAfterDecision(object item)
    {
        if(!Items.Contains(item))return;
        _keyboardItem=_gestureAnchor=item;
        SetSelectedItems(new[]{item});
    }
    public void ClearFaceSelection(bool focus=true)
    {
        _gestureAnchor=_keyboardItem=null;UnselectAll();if(focus)Focus();
        FacePanel()?.InvalidateVisual();
    }
    public void RestoreFaceSelection(IEnumerable<object> items)
    {
        var selection=items.ToArray();
        if(selection.Length==Items.Count&&selection.Length>0)SelectAll();
        else SetSelectedItems(selection);
        if(_keyboardItem is not null&&!Items.Contains(_keyboardItem))_keyboardItem=SelectedItem;
        if(_gestureAnchor is not null&&!Items.Contains(_gestureAnchor))_gestureAnchor=SelectedItem;
    }
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if(e.Key==Key.Escape){ClearFaceSelection();e.Handled=true;return;}
        if(Items.Count==0||e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Space))
        {base.OnPreviewKeyDown(e);return;}
        var modifiers=Keyboard.Modifiers;
        bool ctrl=(modifiers&ModifierKeys.Control)!=0,shift=(modifiers&ModifierKeys.Shift)!=0;
        if(e.Key==Key.Space&&!ctrl){base.OnPreviewKeyDown(e);return;}
        int current=_keyboardItem is null?-1:Items.IndexOf(_keyboardItem);
        if(current<0&&SelectedItem is not null)current=Items.IndexOf(SelectedItem);
        if(e.Key is Key.Up or Key.Down)UpdateLayout();
        int next=e.Key switch
        {
            Key.Home=>0,Key.End=>Items.Count-1,Key.Space=>Math.Max(0,current),
            _=>current<0?0:FacePanel()?.Neighbor(current,e.Key)??current
        };
        if(next<0||next>=Items.Count)return;
        var item=Items[next];
        if(!ctrl||shift||e.Key==Key.Space)SelectFaceItem(item,modifiers);
        else _keyboardItem=item;
        ScrollIntoView(item);
        FacePanel()?.InvalidateVisual();
        e.Handled=true;
    }
    public void SelectFaceItem(object item,System.Windows.Input.ModifierKeys modifiers)
    {
        int index=Items.IndexOf(item);
        if(index<0||!IsEnabled)return;
        bool control=(modifiers&System.Windows.Input.ModifierKeys.Control)!=0;
        bool shift=(modifiers&System.Windows.Input.ModifierKeys.Shift)!=0;
        int anchor=_gestureAnchor is null?-1:Items.IndexOf(_gestureAnchor);
        if(anchor<0&&SelectedItem is not null)anchor=Items.IndexOf(SelectedItem);
        var selection=control?SelectedItems.Cast<object>().ToHashSet():new HashSet<object>();
        if(shift&&anchor>=0)
        {
            for(int i=Math.Min(index,anchor);i<=Math.Max(index,anchor);i++)selection.Add(Items[i]);
        }
        else
        {
            if(control&&selection.Contains(item))selection.Remove(item);else selection.Add(item);
            _gestureAnchor=item;
        }
        _keyboardItem=item;
        Focus();
        if(!SelectedItems.Cast<object>().ToHashSet().SetEquals(selection))SetSelectedItems(selection);
        FacePanel()?.InvalidateVisual();
    }

    public void SelectFaceGroup(int start,int count,bool control,bool shift)
    {
        if(start<0||count<=0||start+count>Items.Count||!IsEnabled)return;
        var group=Enumerable.Range(start,count).Select(i=>Items[i]).ToArray();
        if(!shift)_gestureAnchor=group[0];
        _keyboardItem=group[0];
        var selection=control||shift?SelectedItems.Cast<object>().ToHashSet():new HashSet<object>();
        bool remove=control&&group.All(selection.Contains);
        foreach(var item in group)
            if(remove)selection.Remove(item);else selection.Add(item);
        Focus();SetSelectedItems(selection);
        FacePanel()?.InvalidateVisual();
    }
    internal object? KeyboardItem=>IsKeyboardFocusWithin?_keyboardItem:null;
}

// The shadow is drawn before the image itself. No effect is applied to
// the image container, selection icon, or caption.
public sealed class FaceReviewShadowImage : Image
{
    public static readonly DependencyProperty ShadowStrengthProperty=DependencyProperty.Register(
        nameof(ShadowStrength),typeof(string),typeof(FaceReviewShadowImage),
        new FrameworkPropertyMetadata("Aus",FrameworkPropertyMetadataOptions.AffectsRender));
    public string ShadowStrength {get=>(string)GetValue(ShadowStrengthProperty);set=>SetValue(ShadowStrengthProperty,value);}
    public static readonly DependencyProperty HasGroupProperty=DependencyProperty.Register(
        nameof(HasGroup),typeof(bool),typeof(FaceReviewShadowImage),
        new FrameworkPropertyMetadata(false,FrameworkPropertyMetadataOptions.AffectsRender));
    public bool HasGroup {get=>(bool)GetValue(HasGroupProperty);set=>SetValue(HasGroupProperty,value);}
    protected override void OnRender(DrawingContext dc)
    {
        if(!HasGroup&&Source is not null&&RenderSize.Width>0&&RenderSize.Height>0)
            BrowseGallerySurface.DrawThumbnailShadow(dc,new Rect(RenderSize),ShadowStrength);
        base.OnRender(dc);
    }
}
