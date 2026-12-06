using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace PCasa.App.Controls;

// Flat, fixed-cell, pixel-scrolled virtual gallery. The native ListBox owns
// selection (including unrealized cells). Only viewport rows and one margin
// are realized, regardless of the number of observations in the selection.
public sealed class FaceReviewWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileSizeProperty=DependencyProperty.Register(
        nameof(TileSize),typeof(double),typeof(FaceReviewWrapPanel),
        new FrameworkPropertyMetadata(132d,FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double TileSize {get=>(double)GetValue(TileSizeProperty);set=>SetValue(TileSizeProperty,value);}
    private double _extent,_viewport,_width,_offset;
    private double _cellWidth=144,_cellHeight=166;
    private int _columns=1;
    private int[]? _groupSlots;
    private int _layoutCount=-1,_layoutColumns;
    private bool _layoutGrouped;

    // Preserve the single flat ListBox selection and its virtualization.
    // Known identity runs start on a fresh row and finish before the next
    // group. Single observations may share rows: do not waste a row per
    // ungrouped face. Slots are strictly ascending and cached across scrolls.
    private static int[] BuildGroupedSlots(long?[] identities,int columns)
    {
        var slots=new int[identities.Length];
        int slot=0;
        for(int i=0;i<identities.Length;)
        {
            int end=i+1;
            if(identities[i].HasValue)
                while(end<identities.Length&&identities[end]==identities[i])end++;
            bool multiple=end-i>1;
            if(multiple&&slot%columns!=0)slot+=columns-slot%columns;
            for(;i<end;i++)slots[i]=slot++;
            if(multiple&&slot%columns!=0)slot+=columns-slot%columns;
        }
        return slots;
    }
    private void EnsureGroupSlots(ItemsControl owner,int count)
    {
        bool grouped=count>0&&owner.Items[0] is MainWindow.ManualFaceReviewRow{Grouped:true};
        if(_layoutCount==count&&_layoutColumns==_columns&&_layoutGrouped==grouped)return;
        _layoutCount=count;_layoutColumns=_columns;_layoutGrouped=grouped;
        _groupSlots=grouped?BuildGroupedSlots(owner.Items.Cast<object>().Select(item=>
            item is MainWindow.ManualFaceReviewRow row?row.Face.PersonId:null).ToArray(),_columns):null;
    }
    private int Slot(int index)=>_groupSlots is not null&&index>=0&&index<_groupSlots.Length?_groupSlots[index]:index;
    private int FirstIndexAtSlot(int slot,int count)
    {
        if(_groupSlots is null)return Math.Clamp(slot,0,count);
        int found=Array.BinarySearch(_groupSlots,slot);
        return found>=0?found:~found;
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
        _cellWidth=Math.Min(width,cell+12);_cellHeight=cell+34;
        _columns=Math.Max(1,(int)Math.Floor(width/_cellWidth));
        EnsureGroupSlots(owner,count);
        double extent=count==0?0:((Slot(count-1)/_columns)+1)*_cellHeight;
        double offset=Math.Clamp(_offset,0,Math.Max(0,extent-height));
        bool changed=_width!=width||_viewport!=height||_extent!=extent||_offset!=offset;
        _width=width;_viewport=height;_extent=extent;_offset=offset;
        if(changed)ScrollOwner?.InvalidateScrollInfo();
        int first=FirstIndexAtSlot(Math.Max(0,((int)Math.Floor(_offset/_cellHeight)-1)*_columns),count);
        int end=FirstIndexAtSlot(((int)Math.Ceiling((_offset+height)/_cellHeight)+1)*_columns,count);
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
                    child.Measure(new Size(_cellWidth,_cellHeight));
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
            int slot=Slot(index);
            children[i].Arrange(new Rect((slot%_columns)*_cellWidth,
                (slot/_columns)*_cellHeight-_offset,_cellWidth,_cellHeight));
        }
        return finalSize;
    }
    protected override void OnItemsChanged(object sender,ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender,args);
        _layoutCount=-1;_groupSlots=null;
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
        double top=(Slot(index)/_columns)*_cellHeight;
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
        int slot=Slot(index);
        return new Rect((slot%_columns)*_cellWidth,(slot/_columns)*_cellHeight-_offset,_cellWidth,_cellHeight);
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
    public void MouseWheelUp()=>SetVerticalOffset(_offset-72);
    public void MouseWheelDown()=>SetVerticalOffset(_offset+72);
    public void PageUp()=>SetVerticalOffset(_offset-_viewport);
    public void PageDown()=>SetVerticalOffset(_offset+_viewport);
    public void LineLeft(){}
    public void LineRight(){}
    public void MouseWheelLeft(){}
    public void MouseWheelRight(){}
    public void PageLeft(){}
    public void PageRight(){}
}
