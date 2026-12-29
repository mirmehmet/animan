using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AniMan.Controls;

/// <summary>Half-open item ranges. Keep one extra row on each side of the viewport.</summary>
public readonly record struct CardRange(int Start, int VisibleStart, int VisibleEnd, int End)
{
    internal static CardRange Calculate(int count, int columns, double pitch, double offset, double height)
    {
        var first = (int)Math.Floor(offset / pitch) * columns;
        var end = Math.Min(count, (int)Math.Ceiling((offset + height) / pitch) * columns);
        return new(Math.Max(0, first - columns), first, end, Math.Min(count, end + columns));
    }
}

/// <summary>Pixel scrolling for equal-size cards. Only the visible rows and their neighbors own visuals.</summary>
public sealed class JustifiedWrapPanel : VirtualizingPanel, IScrollInfo
{
    private const double MinGap = 12, RowGap = 16;
    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);
    private double _width, _pitch, _gap;
    private int _columns = 1;
    private CardRange _range;
    private CardRange? _published;

    public event EventHandler<CardRange>? RangeChanged;

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = ItemsControl.GetItemsOwner(this).Items.Count;
        if (count == 0)
        {
            _range = default;
            UpdateScrollInfo(availableSize, 0, 0);
            return default;
        }

        // Measure a real card, including its current footer, font and slider setting.
        if (InternalChildren.Count == 0)
            Realize(0, 1);
        var sample = InternalChildren[0];
        sample.Measure(Unbounded);
        _width = Math.Max(1, sample.DesiredSize.Width);
        var pitch = sample.DesiredSize.Height + RowGap;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : _width;
        var (columns, gap) = JustifiedLayout.Compute(width, _width, MinGap);
        var rows = (count + columns - 1) / columns;
        var extent = rows * pitch - RowGap;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : extent;

        // Keep the old top-left item in the first visible row when columns or card size change.
        var offset = VerticalOffset;
        if (_pitch > 0 && (columns != _columns || pitch != _pitch))
        {
            var row = Math.Floor(offset / _pitch);
            offset = (Math.Floor(row * _columns / columns) + (offset / _pitch - row)) * pitch;
        }
        (_columns, _gap, _pitch) = (columns, gap, pitch);
        UpdateScrollInfo(new Size(width, height), extent, offset);
        _range = CardRange.Calculate(count, columns, pitch, VerticalOffset, height);
        RecycleOutside(_range);
        Realize(_range.Start, _range.End);
        return new Size(width, Math.Min(height, extent));
    }

    private void RecycleOutside(CardRange range)
    {
        var generator = (IRecyclingItemContainerGenerator)ItemContainerGenerator;
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= range.Start && index < range.End) continue;
            // Never transfer keyboard focus to an unrelated card during a large scroll.
            if (InternalChildren[i].IsKeyboardFocusWithin)
                generator.Remove(position, 1);
            else
                generator.Recycle(position, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    private void Realize(int start, int end)
    {
        var generator = ItemContainerGenerator;
        var position = generator.GeneratorPositionFromIndex(start);
        using var scope = generator.StartAt(position, GeneratorDirection.Forward, true);
        for (var index = start; index < end; index++)
        {
            var child = (UIElement)generator.GenerateNext(out _);
            var slot = index - start;
            // A recycled container is not necessarily flagged as newly generated.
            if (slot >= InternalChildren.Count || InternalChildren[slot] != child)
            {
                InsertInternalChild(slot, child);
                generator.PrepareItemContainer(child);
            }
            child.Measure(Unbounded);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = _range.Start + i;
            double x = (index % _columns) * (_width + _gap);
            double y = (index / _columns) * _pitch - VerticalOffset;
            InternalChildren[i].Arrange(new Rect(x, y, _width, _pitch - RowGap));
        }
        if (_published != _range)
        {
            _published = _range;
            RangeChanged?.Invoke(this, _range);
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        _published = null;
        if (args.ItemUICount > 0 && args.Action is NotifyCollectionChangedAction.Remove
            or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move)
        {
            var position = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position;
            RemoveInternalChildRange(position.Index, args.ItemUICount);
        }
        InvalidateMeasure();
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public double ExtentHeight { get; private set; }
    public double ViewportHeight { get; private set; }
    public double VerticalOffset { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ExtentWidth => ViewportWidth;
    public double HorizontalOffset => 0;
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }

    private void UpdateScrollInfo(Size viewport, double extent, double offset)
    {
        var top = Math.Clamp(offset, 0, Math.Max(0, extent - viewport.Height));
        if (ViewportWidth == viewport.Width && ViewportHeight == viewport.Height &&
            ExtentHeight == extent && VerticalOffset == top) return;
        ViewportWidth = viewport.Width;
        ViewportHeight = viewport.Height;
        ExtentHeight = extent;
        VerticalOffset = top;
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        var top = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (top == VerticalOffset) return;
        VerticalOffset = top;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        var top = index / _columns * _pitch;
        var bottom = top + _pitch - RowGap;
        if (top < VerticalOffset) SetVerticalOffset(top);
        else if (bottom > VerticalOffset + ViewportHeight)
            SetVerticalOffset(Math.Min(top, bottom - ViewportHeight));
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual)) return Rect.Empty;
        var target = visual.TransformToAncestor(this).TransformBounds(rectangle);
        var previous = VerticalOffset;
        if (target.Top < 0) SetVerticalOffset(previous + target.Top);
        else if (target.Bottom > ViewportHeight) SetVerticalOffset(previous + target.Bottom - ViewportHeight);
        target.Offset(0, previous - VerticalOffset);
        return Rect.Intersect(target, new Rect(0, 0, ViewportWidth, ViewportHeight));
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - 16);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 16);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void MouseWheelUp() => Wheel(-1);
    public void MouseWheelDown() => Wheel(1);
    private void Wheel(int direction) => SetVerticalOffset(VerticalOffset + direction *
        (SystemParameters.WheelScrollLines < 0 ? ViewportHeight : SystemParameters.WheelScrollLines * 16));

    // Columns reflow to fit the viewport. There is no horizontal scroll range.
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
}
