using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace mpvnet
{
    /// <summary>
    /// Lightweight pixel-scrolled virtualizing wrap panel for the remote browser icon view.
    /// </summary>
    public class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
    {
        public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
            "ItemWidth",
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(176.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
            "ItemHeight",
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(166.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public double ItemWidth
        {
            get { return (double)GetValue(ItemWidthProperty); }
            set { SetValue(ItemWidthProperty, value); }
        }

        public double ItemHeight
        {
            get { return (double)GetValue(ItemHeightProperty); }
            set { SetValue(ItemHeightProperty, value); }
        }

        public event Action<int, int> VisibleRangeChanged;

        Size _extent = new Size(0, 0);
        Size _viewport = new Size(0, 0);
        Point _offset = new Point(0, 0);
        int _lastColumns = 1;
        int _lastReportedFirst = -1;
        int _lastReportedLast = -1;

        public ScrollViewer ScrollOwner { get; set; }
        public bool CanHorizontallyScroll { get; set; }
        public bool CanVerticallyScroll { get; set; }

        public double ExtentWidth => _extent.Width;
        public double ExtentHeight => _extent.Height;
        public double ViewportWidth => _viewport.Width;
        public double ViewportHeight => _viewport.Height;
        public double HorizontalOffset => _offset.X;
        public double VerticalOffset => _offset.Y;

        double SafeItemWidth => Math.Max(48.0, ItemWidth);
        double SafeItemHeight => Math.Max(48.0, ItemHeight);

        int ComputeColumns(double width)
        {
            if (double.IsInfinity(width) || width <= 0)
                return 1;

            return Math.Max(1, (int)Math.Floor(width / SafeItemWidth));
        }

        int GetItemCount()
        {
            ItemsControl itemsControl = ItemsControl.GetItemsOwner(this);
            return itemsControl != null && itemsControl.HasItems ? itemsControl.Items.Count : 0;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            // CRITICAL WPF detail: access InternalChildren BEFORE ItemContainerGenerator
            // so ItemContainerGenerator is guaranteed to be initialized and non-null.
            UIElementCollection children = InternalChildren;
            IItemContainerGenerator generator = ItemContainerGenerator;

            int itemCount = GetItemCount();
            double viewW = double.IsInfinity(availableSize.Width) ? Math.Max(SafeItemWidth, _viewport.Width) : availableSize.Width;
            double viewH = double.IsInfinity(availableSize.Height) ? Math.Max(SafeItemHeight, _viewport.Height) : availableSize.Height;

            int columns = ComputeColumns(viewW);
            _lastColumns = columns;

            int totalRows = itemCount == 0 ? 0 : (int)Math.Ceiling((double)itemCount / columns);
            double extentW = viewW;
            double extentH = totalRows * SafeItemHeight;

            UpdateScrollInfo(new Size(extentW, extentH), new Size(viewW, viewH));

            if (itemCount == 0 || generator == null)
            {
                CleanUpItems(0, -1, children);
                ReportVisibleRange(-1, -1);
                return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                                double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
            }

            int firstVisibleRow = Math.Max(0, (int)Math.Floor(_offset.Y / SafeItemHeight));
            int lastVisibleRow = Math.Max(firstVisibleRow, (int)Math.Floor((_offset.Y + Math.Max(0, viewH - 1)) / SafeItemHeight));
            if (lastVisibleRow >= totalRows)
                lastVisibleRow = totalRows - 1;

            int firstVisibleIndex = Math.Min(itemCount - 1, firstVisibleRow * columns);
            int lastVisibleIndex = Math.Min(itemCount - 1, (lastVisibleRow + 1) * columns - 1);

            // Realize 1-row buffer above and below for smooth scrolling.
            int genFirstRow = Math.Max(0, firstVisibleRow - 1);
            int genLastRow = Math.Min(totalRows - 1, lastVisibleRow + 1);
            int firstRealizedIndex = genFirstRow * columns;
            int lastRealizedIndex = Math.Min(itemCount - 1, (genLastRow + 1) * columns - 1);

            CleanUpItems(firstRealizedIndex, lastRealizedIndex, children);

            GeneratorPosition startPos = generator.GeneratorPositionFromIndex(firstRealizedIndex);
            int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
            Size childConstraint = new Size(SafeItemWidth, SafeItemHeight);

            using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
            {
                for (int itemIndex = firstRealizedIndex; itemIndex <= lastRealizedIndex; itemIndex++, childIndex++)
                {
                    bool newlyRealized;
                    UIElement child = generator.GenerateNext(out newlyRealized) as UIElement;
                    if (child == null)
                        continue;

                    if (newlyRealized)
                    {
                        if (childIndex >= children.Count)
                            AddInternalChild(child);
                        else
                            InsertInternalChild(childIndex, child);

                        generator.PrepareItemContainer(child);
                    }
                    else
                    {
                        if (childIndex >= children.Count || !ReferenceEquals(children[childIndex], child))
                        {
                            int existingIdx = children.IndexOf(child);
                            if (existingIdx < 0)
                            {
                                if (childIndex >= children.Count)
                                    AddInternalChild(child);
                                else
                                    InsertInternalChild(childIndex, child);
                                generator.PrepareItemContainer(child);
                            }
                        }
                    }

                    child.Measure(childConstraint);
                }
            }

            ReportVisibleRange(firstVisibleIndex, lastVisibleIndex);

            return new Size(double.IsInfinity(availableSize.Width) ? extentW : availableSize.Width,
                            double.IsInfinity(availableSize.Height) ? extentH : availableSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            UIElementCollection children = InternalChildren;
            IItemContainerGenerator generator = ItemContainerGenerator;
            if (generator == null || children.Count == 0)
                return finalSize;

            int columns = ComputeColumns(finalSize.Width);
            double itemW = SafeItemWidth;
            double itemH = SafeItemHeight;

            for (int i = 0; i < children.Count; i++)
            {
                UIElement child = children[i];
                int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
                if (itemIndex < 0)
                    continue;

                int row = itemIndex / columns;
                int col = itemIndex % columns;
                double x = col * itemW - _offset.X;
                double y = row * itemH - _offset.Y;

                child.Arrange(new Rect(x, y, itemW, itemH));
            }

            return finalSize;
        }

        void CleanUpItems(int minDesiredGenerated, int maxDesiredGenerated, UIElementCollection children)
        {
            IItemContainerGenerator generator = ItemContainerGenerator;
            if (generator == null || children.Count == 0)
                return;

            for (int i = children.Count - 1; i >= 0; i--)
            {
                GeneratorPosition childGenPos = new GeneratorPosition(i, 0);
                int itemIndex = generator.IndexFromGeneratorPosition(childGenPos);
                if (itemIndex < minDesiredGenerated || itemIndex > maxDesiredGenerated)
                {
                    if (itemIndex >= 0)
                    {
                        generator.Remove(childGenPos, 1);
                    }
                    RemoveInternalChildRange(i, 1);
                }
            }
        }

        void ReportVisibleRange(int first, int last)
        {
            if (_lastReportedFirst == first && _lastReportedLast == last)
                return;

            _lastReportedFirst = first;
            _lastReportedLast = last;

            Action<int, int> handler = VisibleRangeChanged;
            if (handler != null)
                handler(first, last);
        }

        public void GetCurrentVisibleRange(out int firstIndex, out int lastIndex)
        {
            firstIndex = _lastReportedFirst;
            lastIndex = _lastReportedLast;
        }

        void UpdateScrollInfo(Size extent, Size viewport)
        {
            bool changed = false;
            if (extent != _extent)
            {
                _extent = extent;
                changed = true;
            }
            if (viewport != _viewport)
            {
                _viewport = viewport;
                changed = true;
            }

            double maxY = Math.Max(0, _extent.Height - _viewport.Height);
            if (_offset.Y > maxY)
            {
                _offset.Y = maxY;
                changed = true;
            }
            if (_offset.Y < 0)
            {
                _offset.Y = 0;
                changed = true;
            }

            if (changed && ScrollOwner != null)
                ScrollOwner.InvalidateScrollInfo();
        }

        protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
        {
            base.OnItemsChanged(sender, args);

            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Reset:
                    _offset = new Point(0, 0);
                    _lastReportedFirst = -1;
                    _lastReportedLast = -1;
                    if (InternalChildren.Count > 0)
                        RemoveInternalChildRange(0, InternalChildren.Count);
                    if (ScrollOwner != null)
                        ScrollOwner.InvalidateScrollInfo();
                    InvalidateMeasure();
                    break;
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Replace:
                case NotifyCollectionChangedAction.Move:
                    try
                    {
                        if (args.Position.Index >= 0 && args.ItemUICount > 0 &&
                            args.Position.Index + args.ItemUICount <= InternalChildren.Count)
                        {
                            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                        }
                    }
                    catch { }
                    _lastReportedFirst = -1;
                    _lastReportedLast = -1;
                    InvalidateMeasure();
                    break;
                case NotifyCollectionChangedAction.Add:
                    _lastReportedFirst = -1;
                    _lastReportedLast = -1;
                    InvalidateMeasure();
                    break;
            }
        }

        protected override void BringIndexIntoView(int index)
        {
            if (index < 0)
                return;

            int count = GetItemCount();
            if (index >= count)
                index = count - 1;
            if (index < 0)
                return;

            int columns = Math.Max(1, _lastColumns);
            int row = index / columns;
            double top = row * SafeItemHeight;
            double bottom = top + SafeItemHeight;

            if (top < _offset.Y)
                SetVerticalOffset(top);
            else if (bottom > _offset.Y + _viewport.Height)
                SetVerticalOffset(bottom - _viewport.Height);
        }

        public void SetHorizontalOffset(double offset)
        {
            _offset.X = 0;
            if (ScrollOwner != null)
                ScrollOwner.InvalidateScrollInfo();
        }

        public void SetVerticalOffset(double offset)
        {
            double maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
            double clamped = Math.Max(0, Math.Min(maxOffset, offset));
            if (Math.Abs(clamped - _offset.Y) < 0.1)
                return;

            _offset.Y = clamped;
            if (ScrollOwner != null)
                ScrollOwner.InvalidateScrollInfo();

            InvalidateMeasure();
        }

        double WheelStep => Math.Max(48.0, SafeItemHeight * 0.5);

        public void LineUp() => SetVerticalOffset(_offset.Y - 32.0);
        public void LineDown() => SetVerticalOffset(_offset.Y + 32.0);
        public void LineLeft() { }
        public void LineRight() { }
        public void PageUp() => SetVerticalOffset(_offset.Y - Math.Max(SafeItemHeight, _viewport.Height * 0.9));
        public void PageDown() => SetVerticalOffset(_offset.Y + Math.Max(SafeItemHeight, _viewport.Height * 0.9));
        public void PageLeft() { }
        public void PageRight() { }
        public void MouseWheelUp() => SetVerticalOffset(_offset.Y - WheelStep);
        public void MouseWheelDown() => SetVerticalOffset(_offset.Y + WheelStep);
        public void MouseWheelLeft() { }
        public void MouseWheelRight() { }

        public Rect MakeVisible(Visual visual, Rect rectangle)
        {
            if (visual == null)
                return rectangle;

            IItemContainerGenerator generator = ItemContainerGenerator;
            UIElementCollection children = InternalChildren;
            if (generator == null)
                return rectangle;

            DependencyObject cur = visual;
            while (cur != null && !(ReferenceEquals(VisualTreeHelper.GetParent(cur), this)))
                cur = VisualTreeHelper.GetParent(cur);

            if (cur is UIElement elem)
            {
                int idx = children.IndexOf(elem);
                if (idx >= 0)
                {
                    int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(idx, 0));
                    if (itemIndex >= 0)
                        BringIndexIntoView(itemIndex);
                }
            }

            return rectangle;
        }
    }
}
