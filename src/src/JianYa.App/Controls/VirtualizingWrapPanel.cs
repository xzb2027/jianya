using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace JianYa.App.Controls;

/// <summary>
/// 换行虚拟化面板：只实化滚动窗口内的条目（外加一行缓冲），两万条图标视图不再卡死。
/// Orientation=Horizontal：按行从左到右排、纵向滚动（超大/大/中/小图标、平铺、内容视图）；
/// Orientation=Vertical：按列从上到下排、横向滚动（列表视图）。
/// 单元格尺寸取第一个已实化子项的 DesiredSize（各视图模板宽高固定 → 尺寸统一）。
/// 必须配合 ScrollViewer.CanContentScroll="True" 与 VirtualizingPanel.IsVirtualizing="True" 使用。
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    private static readonly Size InfiniteSize = new(double.PositiveInfinity, double.PositiveInfinity);

    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(Orientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    // ---- 布局状态 ----
    private double _itemWidth = 100;
    private double _itemHeight = 100;
    private int _perLine = 1;                 // 每行（Horizontal）或每列（Vertical）能放几个
    private double _extentWidth;
    private double _extentHeight;
    private double _viewportWidth;
    private double _viewportHeight;
    private double _horizontalOffset;
    private double _verticalOffset;
    private ScrollViewer? _scrollOwner;

    private bool VerticalScroll => Orientation == Orientation.Horizontal;
    private double LineSize => VerticalScroll ? _itemHeight : _itemWidth;
    private double PageSize => VerticalScroll ? _viewportHeight : _viewportWidth;
    private double Offset => VerticalScroll ? _verticalOffset : _horizontalOffset;

    // ================================================================ 布局

    protected override Size MeasureOverride(Size availableSize)
    {
        ItemsControl? owner = ItemsControl.GetItemsOwner(this);
        int count = owner?.Items.Count ?? 0;

        // ScrollViewer 会把视口尺寸作为约束传进来；被无约束测量时退回自身/默认尺寸
        _viewportWidth = Math.Max(0, double.IsInfinity(availableSize.Width) ? (ActualWidth > 0 ? ActualWidth : 800) : availableSize.Width);
        _viewportHeight = Math.Max(0, double.IsInfinity(availableSize.Height) ? (ActualHeight > 0 ? ActualHeight : 600) : availableSize.Height);

        if (count == 0)
        {
            CleanUpItems(0, -1);
            _extentWidth = _viewportWidth;
            _extentHeight = _viewportHeight;
            _scrollOwner?.InvalidateScrollInfo();
            return new Size(_viewportWidth, _viewportHeight);
        }

        // 探针：没有任何子项时先实化第 0 项，用它量出单元格的统一尺寸（切换视图模板后也会自适应）
        if (InternalChildren.Count == 0) RealizeRange(0, 0);
        if (InternalChildren.Count > 0 && InternalChildren[0] is UIElement probe)
        {
            probe.Measure(InfiniteSize);
            if (probe.DesiredSize.Width > 0.5 && probe.DesiredSize.Height > 0.5)
            {
                _itemWidth = probe.DesiredSize.Width;
                _itemHeight = probe.DesiredSize.Height;
            }
        }

        UpdateMetrics(count);

        // 可见区间（按整行/整列算，底部多放一行做缓冲）
        double offset = Offset;
        int firstLine = Math.Max(0, (int)Math.Floor(offset / LineSize));
        int lastLine = (int)Math.Ceiling((offset + PageSize) / LineSize);
        if (lastLine < firstLine) lastLine = firstLine;
        int firstIndex = firstLine * _perLine;
        int lastIndex = Math.Min(count - 1, (lastLine + 1) * _perLine - 1);
        if (firstIndex > lastIndex) { firstIndex = 0; lastIndex = Math.Min(count - 1, _perLine - 1); }

        RealizeRange(firstIndex, lastIndex);
        return new Size(_viewportWidth, _viewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0) return finalSize;
        IItemContainerGenerator generator = ItemContainerGenerator;
        double offset = Offset;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] is not UIElement child) continue;
            int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0) continue;
            int line = itemIndex / _perLine;
            int slot = itemIndex % _perLine;
            double x, y;
            if (VerticalScroll)
            {
                x = slot * _itemWidth;
                y = line * _itemHeight - offset;
            }
            else
            {
                x = line * _itemWidth - offset;
                y = slot * _itemHeight;
            }
            child.Arrange(new Rect(x, y, _itemWidth, _itemHeight));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                if (args.ItemUICount > 0 && args.Position.Index < InternalChildren.Count)
                {
                    RemoveInternalChildRange(args.Position.Index, Math.Min(args.ItemUICount, InternalChildren.Count - args.Position.Index));
                }
                break;
            case NotifyCollectionChangedAction.Reset:
                RemoveInternalChildRange(0, InternalChildren.Count);
                break;
        }
        InvalidateMeasure();
    }

    private void UpdateMetrics(int count)
    {
        if (VerticalScroll)
        {
            _perLine = Math.Max(1, (int)Math.Floor(_viewportWidth / _itemWidth));
            int totalLines = (count + _perLine - 1) / _perLine;
            _extentWidth = _viewportWidth;
            _extentHeight = totalLines * _itemHeight;
            _verticalOffset = Clamp(_verticalOffset, 0, Math.Max(0, _extentHeight - _viewportHeight));
            _horizontalOffset = 0;
        }
        else
        {
            _perLine = Math.Max(1, (int)Math.Floor(_viewportHeight / _itemHeight));
            int totalLines = (count + _perLine - 1) / _perLine;
            _extentWidth = totalLines * _itemWidth;
            _extentHeight = _viewportHeight;
            _horizontalOffset = Clamp(_horizontalOffset, 0, Math.Max(0, _extentWidth - _viewportWidth));
            _verticalOffset = 0;
        }
        _scrollOwner?.InvalidateScrollInfo();
    }

    private void RealizeRange(int startIndex, int endIndex)
    {
        IItemContainerGenerator generator = ItemContainerGenerator;
        if (endIndex >= startIndex)
        {
            GeneratorPosition startPos = generator.GeneratorPositionFromIndex(startIndex);
            int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
            using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
            {
                for (int itemIndex = startIndex; itemIndex <= endIndex; itemIndex++, childIndex++)
                {
                    UIElement? child = generator.GenerateNext(out bool newlyRealized) as UIElement;
                    if (child == null) continue;
                    if (newlyRealized)
                    {
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        generator.PrepareItemContainer(child);
                    }
                    child.Measure(InfiniteSize);
                }
            }
        }
        CleanUpItems(startIndex, endIndex);
    }

    private void CleanUpItems(int minIndex, int maxIndex)
    {
        UIElementCollection children = InternalChildren;
        IItemContainerGenerator generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int itemIndex = generator.IndexFromGeneratorPosition(position);
            if (itemIndex < minIndex || itemIndex > maxIndex)
            {
                generator.Remove(position, 1);
                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private static double Clamp(double value, double min, double max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    // ================================================================ IScrollInfo

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extentWidth;
    public double ExtentHeight => _extentHeight;
    public double ViewportWidth => _viewportWidth;
    public double ViewportHeight => _viewportHeight;
    public double HorizontalOffset => _horizontalOffset;
    public double VerticalOffset => _verticalOffset;

    public ScrollViewer? ScrollOwner
    {
        get => _scrollOwner;
        set => _scrollOwner = value;
    }

    public void LineUp()
    {
        if (VerticalScroll) SetVerticalOffset(_verticalOffset - _itemHeight);
        else SetHorizontalOffset(_horizontalOffset - _itemWidth);
    }

    public void LineDown()
    {
        if (VerticalScroll) SetVerticalOffset(_verticalOffset + _itemHeight);
        else SetHorizontalOffset(_horizontalOffset + _itemWidth);
    }

    public void LineLeft()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset - _itemWidth);
        else SetHorizontalOffset(_horizontalOffset - _itemWidth);
    }

    public void LineRight()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset + _itemWidth);
        else SetHorizontalOffset(_horizontalOffset + _itemWidth);
    }

    public void PageUp()
    {
        if (VerticalScroll) SetVerticalOffset(_verticalOffset - Math.Max(LineSize, PageSize));
        else SetHorizontalOffset(_horizontalOffset - Math.Max(LineSize, PageSize));
    }

    public void PageDown()
    {
        if (VerticalScroll) SetVerticalOffset(_verticalOffset + Math.Max(LineSize, PageSize));
        else SetHorizontalOffset(_horizontalOffset + Math.Max(LineSize, PageSize));
    }

    public void PageLeft()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset - _viewportWidth);
        else SetHorizontalOffset(_horizontalOffset - Math.Max(LineSize, PageSize));
    }

    public void PageRight()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset + _viewportWidth);
        else SetHorizontalOffset(_horizontalOffset + Math.Max(LineSize, PageSize));
    }

    public void MouseWheelUp() => ScrollWheel(-1);
    public void MouseWheelDown() => ScrollWheel(1);

    public void MouseWheelLeft()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset - WheelStep());
        else SetHorizontalOffset(_horizontalOffset - WheelStep());
    }

    public void MouseWheelRight()
    {
        if (VerticalScroll) SetHorizontalOffset(_horizontalOffset + WheelStep());
        else SetHorizontalOffset(_horizontalOffset + WheelStep());
    }

    private void ScrollWheel(int direction)
    {
        int lines = SystemParameters.WheelScrollLines;
        if (lines < 0) lines = (int)Math.Max(1, PageSize / LineSize);
        if (lines == 0) lines = 1;
        double delta = direction * lines * LineSize;
        if (VerticalScroll) SetVerticalOffset(_verticalOffset + delta);
        else SetHorizontalOffset(_horizontalOffset + delta);
    }

    private static double WheelStep()
    {
        int lines = SystemParameters.WheelScrollLines;
        return lines <= 0 ? 60 : lines * 20;
    }

    public void SetVerticalOffset(double offset)
    {
        if (!VerticalScroll) return;
        double max = Math.Max(0, _extentHeight - _viewportHeight);
        offset = Clamp(offset, 0, max);
        if (Math.Abs(offset - _verticalOffset) < 0.01) return;
        _verticalOffset = offset;
        _scrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public void SetHorizontalOffset(double offset)
    {
        double max = VerticalScroll ? 0 : Math.Max(0, _extentWidth - _viewportWidth);
        offset = Clamp(offset, 0, max);
        if (Math.Abs(offset - _horizontalOffset) < 0.01) return;
        _horizontalOffset = offset;
        _scrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(System.Windows.Media.Visual visual, Rect rectangle)
    {
        // 键盘切换选中项时把条目滚动到可见区域
        if (visual is DependencyObject dep)
        {
            int index = -1;
            for (int i = 0; i < InternalChildren.Count; i++)
            {
                if (ReferenceEquals(InternalChildren[i], dep) || IsAncestorOf(InternalChildren[i], dep))
                {
                    index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
                    break;
                }
            }
            if (index >= 0)
            {
                int line = index / Math.Max(1, _perLine);
                double start = line * LineSize;
                double end = start + LineSize;
                if (VerticalScroll)
                {
                    if (start < _verticalOffset) SetVerticalOffset(start);
                    else if (end > _verticalOffset + _viewportHeight) SetVerticalOffset(end - _viewportHeight);
                }
                else
                {
                    if (start < _horizontalOffset) SetHorizontalOffset(start);
                    else if (end > _horizontalOffset + _viewportWidth) SetHorizontalOffset(end - _viewportWidth);
                }
            }
        }
        return rectangle;
    }

    private bool IsAncestorOf(DependencyObject candidate, DependencyObject node)
    {
        DependencyObject? current = node;
        while (current != null)
        {
            if (ReferenceEquals(current, candidate)) return true;
            current = current is System.Windows.Media.Visual || current is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }
}