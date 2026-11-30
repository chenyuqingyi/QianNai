using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FileFlow.Controls;

/// <summary>
/// 支持虚拟化的自动换行面板：只创建可见区域内的容器，
/// 十万级文件的目录也不会卡。
/// </summary>
public class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(112.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(104.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _columns = 1;
    private int _itemCount;

    // ============================================================ 测量 / 排列
    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        _itemCount = owner?.Items.Count ?? 0;

        double width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height;

        _columns = Math.Max(1, (int)Math.Floor(width / ItemWidth));
        _viewport = new Size(width, height);

        int rows = _itemCount == 0 ? 0 : (int)Math.Ceiling(_itemCount / (double)_columns);
        _extent = new Size(width, rows * ItemHeight);

        double maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxOffset) _offset.Y = maxOffset;
        if (_offset.Y < 0) _offset.Y = 0;

        ScrollOwner?.InvalidateScrollInfo();

        if (_itemCount == 0)
        {
            var kids = InternalChildren;
            if (kids.Count > 0)
            {
                try { ItemContainerGenerator.RemoveAll(); } catch { }
                RemoveInternalChildRange(0, kids.Count);
            }
            return new Size(width, height);
        }

        int firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / ItemHeight));
        int lastRow = Math.Min(rows - 1, (int)Math.Floor((_offset.Y + _viewport.Height) / ItemHeight));
        int first = firstRow * _columns;
        int last = Math.Min(_itemCount - 1, (lastRow + 1) * _columns - 1);

        if (first > last) return new Size(width, height);

        CleanUpItems(first, last);
        GenerateItems(first, last);

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        var children = InternalChildren;

        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0) continue;

            int row = itemIndex / _columns;
            int col = itemIndex % _columns;

            child.Arrange(new Rect(
                col * ItemWidth,
                row * ItemHeight - _offset.Y,
                ItemWidth,
                ItemHeight));
        }

        return finalSize;
    }

    private void GenerateItems(int first, int last)
    {
        var generator = ItemContainerGenerator;
        if (generator == null) return;

        var startPos = generator.GeneratorPositionFromIndex(first);
        int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;

        using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
        {
            for (int i = first; i <= last; i++, childIndex++)
            {
                if (generator.GenerateNext(out bool newlyRealized) is not UIElement child) break;

                if (newlyRealized)
                {
                    if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                    else InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }

                child.Measure(new Size(ItemWidth, ItemHeight));
            }
        }
    }

    private void CleanUpItems(int first, int last)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;

        for (int i = children.Count - 1; i >= 0; i--)
        {
            int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex >= first && itemIndex <= last) continue;

            generator.Remove(new GeneratorPosition(i, 0), 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                if (args.ItemUICount > 0 && args.Position.Index >= 0)
                {
                    RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                }
                break;

            case NotifyCollectionChangedAction.Reset:
                _offset.Y = 0;
                if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
                break;
        }

        InvalidateMeasure();
    }

    // ============================================================ IScrollInfo
    public bool CanVerticallyScroll { get; set; } = true;
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;

    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(_offset.Y - ItemHeight / 3);
    public void LineDown() => SetVerticalOffset(_offset.Y + ItemHeight / 3);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - ItemHeight * 2);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + ItemHeight * 2);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        double max = Math.Max(0, _extent.Height - _viewport.Height);
        offset = Math.Max(0, Math.Min(offset, max));
        if (Math.Abs(offset - _offset.Y) < 0.5) return;

        _offset.Y = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is not UIElement child) return rectangle;

        int index = InternalChildren.IndexOf(child);
        if (index < 0) return rectangle;

        int itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(index, 0));
        if (itemIndex < 0) return rectangle;

        ScrollItemIntoView(itemIndex);
        return new Rect(0, itemIndex / Math.Max(1, _columns) * ItemHeight, ItemWidth, ItemHeight);
    }

    /// <summary>容器还没生成时，ScrollIntoView 会走这里。</summary>
    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || _itemCount == 0) return;
        ScrollItemIntoView(index);
        InvalidateMeasure();
        UpdateLayout();
    }

    private void ScrollItemIntoView(int index)
    {
        int cols = Math.Max(1, _columns);
        int row = index / cols;
        double top = row * ItemHeight;
        double bottom = top + ItemHeight;

        if (top < _offset.Y) SetVerticalOffset(top);
        else if (bottom > _offset.Y + _viewport.Height) SetVerticalOffset(bottom - _viewport.Height);
    }
}
