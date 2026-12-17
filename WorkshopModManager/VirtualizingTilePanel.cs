using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace WorkshopModManager;

// An items-host panel; the ScrollViewer sees fixed rows of logical package tiles without materializing the library.
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileWidthProperty=DependencyProperty.Register(nameof(TileWidth),typeof(double),typeof(VirtualizingTilePanel),new FrameworkPropertyMetadata(150d,FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty TileHeightProperty=DependencyProperty.Register(nameof(TileHeight),typeof(double),typeof(VirtualizingTilePanel),new FrameworkPropertyMetadata(150d,FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double TileWidth { get => (double)GetValue(TileWidthProperty); set => SetValue(TileWidthProperty,value); }
    public double TileHeight { get => (double)GetValue(TileHeightProperty); set => SetValue(TileHeightProperty,value); }
    private int columns=1;
    internal int Columns => columns;
    private Size extent,view;
    private double offset;
    private double CellWidth => TileWidth > 0 ? Math.Min(TileWidth,view.Width) : view.Width;
    private double CellHeight => Math.Max(1,TileHeight);
    public VirtualizingTilePanel() => ClipToBounds=true;

    protected override Size MeasureOverride(Size available)
    {
        var owner=ItemsControl.GetItemsOwner(this);
        if(owner==null)return new Size();
        var width=double.IsFinite(available.Width)?available.Width:Math.Max(1,ActualWidth);
        var height=double.IsFinite(available.Height)?available.Height:Math.Max(CellHeight,ActualHeight);
        var newCols=TileWidth>0 ? Math.Max(1,(int)(width/TileWidth)) : 1;
        if(newCols!=columns) {offset=Math.Floor(offset/CellHeight)*columns/newCols*CellHeight;columns=newCols;}
        var newView=new Size(width,height);
        var count=owner.Items.Count;
        var newExtent=new Size(width,Math.Ceiling((double)count/columns)*CellHeight);
        var newOffset=Math.Clamp(offset,0,Math.Max(0,newExtent.Height-height));
        if(newView!=view||newExtent!=extent||newOffset!=offset)
        {view=newView;extent=newExtent;offset=newOffset;ScrollOwner?.InvalidateScrollInfo();}
        var first=Math.Max(0,(int)(offset/CellHeight)*columns);
        var last=Math.Min(count-1,((int)Math.Ceiling((offset+height)/CellHeight)+1)*columns-1);
        var children=InternalChildren; // Connecting the items host initializes its generator.
        var gen=ItemContainerGenerator;
        if(gen==null)return newView;
        for(int i=InternalChildren.Count-1;i>=0;i--)
        {
            var pos=new GeneratorPosition(i,0);
            var item=gen.IndexFromGeneratorPosition(pos);
            if(item>=first&&item<=last)continue;
            if(gen is IRecyclingItemContainerGenerator recycle)recycle.Recycle(pos,1);
            else gen.Remove(pos,1);
            RemoveInternalChildRange(i,1);
        }
        if(last<first)return newView;
        var start=gen.GeneratorPositionFromIndex(first);
        int childIndex=start.Offset==0?start.Index:start.Index+1;
        using(gen.StartAt(start,GeneratorDirection.Forward,true))
        {
            for(int item=first;item<=last;item++,childIndex++)
            {
                if(gen.GenerateNext(out var newlyRealized) is not UIElement element)break;
                if(newlyRealized)
                {
                    if(childIndex>=InternalChildren.Count)AddInternalChild(element);
                    else InsertInternalChild(childIndex,element);
                    gen.PrepareItemContainer(element);
                }
                element.Measure(new Size(CellWidth,CellHeight));
            }
        }
        return newView;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for(int i=0;i<InternalChildren.Count;i++)
        {
            var n=ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i,0));
            if(n>=0)InternalChildren[i].Arrange(new Rect((n%columns)*CellWidth,(n/columns)*CellHeight-offset,CellWidth,CellHeight));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender,ItemsChangedEventArgs e)
    {
        base.OnItemsChanged(sender,e);
        switch(e.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset: if(InternalChildren.Count>0)RemoveInternalChildRange(0,InternalChildren.Count);break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                var pos=e.Action==System.Collections.Specialized.NotifyCollectionChangedAction.Move?e.OldPosition:e.Position;
                if(e.ItemUICount>0 && pos.Index>=0 && pos.Index+e.ItemUICount<=InternalChildren.Count)
                    RemoveInternalChildRange(pos.Index,e.ItemUICount);
                break;
        }
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        var y=(index/columns)*CellHeight;
        if(y<offset)SetVerticalOffset(y);
        else if(y+CellHeight>offset+view.Height)SetVerticalOffset(y+CellHeight-view.Height);
    }

    public Rect MakeVisible(Visual visual,Rect rectangle)
    {
        DependencyObject? c=visual;
        while(c is Visual v && VisualTreeHelper.GetParent(v) is DependencyObject owner && owner!=this)c=owner;
        if(c is UIElement element)
        {
            var i=InternalChildren.IndexOf(element);if(i<0)return Rect.Empty;
            var index=ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i,0));
            if(index<0)return Rect.Empty;
            BringIndexIntoView(index);
            var cell=new Rect(index%columns*CellWidth,index/columns*CellHeight-offset,CellWidth,CellHeight);
            cell.Intersect(new Rect(0,0,view.Width,view.Height));
            return cell;
        }
        return Rect.Empty;
    }

    public ScrollViewer? ScrollOwner {get;set;}
    public bool CanHorizontallyScroll {get;set;}
    public bool CanVerticallyScroll {get;set;}
    public double ExtentWidth=>extent.Width;
    public double ExtentHeight=>extent.Height;
    public double ViewportWidth=>view.Width;
    public double ViewportHeight=>view.Height;
    public double HorizontalOffset=>0;
    public double VerticalOffset=>offset;
    public void SetHorizontalOffset(double value) {}
    public void SetVerticalOffset(double value)
    {
        if(double.IsNaN(value))return;
        var current=Math.Clamp(value,0,Math.Max(0,extent.Height-view.Height));
        if(current==offset)return;
        offset=current;InvalidateMeasure();ScrollOwner?.InvalidateScrollInfo();
    }
    public void LineUp()=>SetVerticalOffset(offset-24);
    public void LineDown()=>SetVerticalOffset(offset+24);
    public void PageUp()=>SetVerticalOffset(offset-Math.Max(1,view.Height-24));
    public void PageDown()=>SetVerticalOffset(offset+Math.Max(1,view.Height-24));
    public void MouseWheelUp()=>SetVerticalOffset(offset-72);
    public void MouseWheelDown()=>SetVerticalOffset(offset+72);
    public void LineLeft(){} public void LineRight(){}
    public void PageLeft(){} public void PageRight(){}
    public void MouseWheelLeft(){} public void MouseWheelRight(){}
}
