using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace LeafTab.Controls
{
    /// <summary>
    /// Apple/Safari-inspired adaptive tab strip panel with zero scrollbars:
    /// - Gives each tab a generous natural width (up to MaxTabWidth = 192px) when space permits;
    /// - Smoothly compresses all tabs proportionally as more tabs are opened;
    /// - Supports animated OpenProgress (0..1) and DragCollapseProgress (0..1) on individual item containers;
    /// - Supports layout-only PlaceholderIndex / PlaceholderProgress slots for cross-window merge preview without mutating data collections;
    /// - Reserves 9px left/right ear clearance so active-tab outward concave bottom curves never clip.
    /// </summary>
    public sealed class AdaptiveTabStripPanel : Panel
    {
        public const double EarClearanceDip = 9.0;

        public static readonly DependencyProperty OpenProgressProperty =
            DependencyProperty.RegisterAttached(
                "OpenProgress",
                typeof(double),
                typeof(AdaptiveTabStripPanel),
                new FrameworkPropertyMetadata(
                    1.0,
                    FrameworkPropertyMetadataOptions.AffectsParentMeasure |
                    FrameworkPropertyMetadataOptions.AffectsParentArrange));

        public static void SetOpenProgress(DependencyObject element, double value) =>
            element.SetValue(OpenProgressProperty, value);

        public static double GetOpenProgress(DependencyObject element) =>
            (double)element.GetValue(OpenProgressProperty);

        public static readonly DependencyProperty DragCollapseProgressProperty =
            DependencyProperty.RegisterAttached(
                "DragCollapseProgress",
                typeof(double),
                typeof(AdaptiveTabStripPanel),
                new FrameworkPropertyMetadata(
                    0.0,
                    FrameworkPropertyMetadataOptions.AffectsParentMeasure |
                    FrameworkPropertyMetadataOptions.AffectsParentArrange));

        public static void SetDragCollapseProgress(DependencyObject element, double value) =>
            element.SetValue(DragCollapseProgressProperty, value);

        public static double GetDragCollapseProgress(DependencyObject element) =>
            (double)element.GetValue(DragCollapseProgressProperty);

        public static readonly DependencyProperty IsDraggingTabProperty =
            DependencyProperty.RegisterAttached(
                "IsDraggingTab",
                typeof(bool),
                typeof(AdaptiveTabStripPanel),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.Inherits));

        public static void SetIsDraggingTab(DependencyObject element, bool value) =>
            element.SetValue(IsDraggingTabProperty, value);

        public static bool GetIsDraggingTab(DependencyObject element) =>
            (bool)element.GetValue(IsDraggingTabProperty);

        public static readonly DependencyProperty PlaceholderIndexProperty =
            DependencyProperty.Register(
                nameof(PlaceholderIndex),
                typeof(int),
                typeof(AdaptiveTabStripPanel),
                new FrameworkPropertyMetadata(
                    -1,
                    FrameworkPropertyMetadataOptions.AffectsMeasure |
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public int PlaceholderIndex
        {
            get => (int)GetValue(PlaceholderIndexProperty);
            set => SetValue(PlaceholderIndexProperty, value);
        }

        public static readonly DependencyProperty PlaceholderProgressProperty =
            DependencyProperty.Register(
                nameof(PlaceholderProgress),
                typeof(double),
                typeof(AdaptiveTabStripPanel),
                new FrameworkPropertyMetadata(
                    0.0,
                    FrameworkPropertyMetadataOptions.AffectsMeasure |
                    FrameworkPropertyMetadataOptions.AffectsArrange));

        public double PlaceholderProgress
        {
            get => (double)GetValue(PlaceholderProgressProperty);
            set => SetValue(PlaceholderProgressProperty, value);
        }

        private readonly List<Rect> _slotRects = new List<Rect>();

        public double MaxTabWidth { get; set; } = 192.0;

        public double MinTabWidth { get; set; } = 48.0;

        public Rect PlaceholderRect { get; private set; } = Rect.Empty;

        public double CurrentSlotUnitWidth { get; private set; } = 192.0;

        public event EventHandler? LayoutSlotsUpdated;

        public Rect GetSlotRect(int childIndex)
        {
            if (childIndex < 0 || childIndex >= _slotRects.Count)
                return Rect.Empty;

            return _slotRects[childIndex];
        }

        public int ComputePlaceholderIndex(double localX, int previousPlaceholderIndex, double hysteresisDip = 4.0)
        {
            int visibleCount = 0;
            int count = InternalChildren.Count;
            for (int i = 0; i < count; i++)
            {
                if (GetEffectiveWeight(InternalChildren[i]) > 0.0)
                    visibleCount++;
            }

            if (visibleCount == 0)
                return 0;

            double unitWidth = CurrentSlotUnitWidth > 0.0 ? CurrentSlotUnitWidth : MaxTabWidth;
            double relX = localX - EarClearanceDip;
            double hyst = Math.Max(0.0, hysteresisDip);

            if (previousPlaceholderIndex >= 0 && previousPlaceholderIndex <= visibleCount)
            {
                double clampedProg = Clamp(PlaceholderProgress, 0.0, 1.0, 0.0);
                double phFactor = (PlaceholderIndex == previousPlaceholderIndex && clampedProg > 0.001)
                    ? clampedProg
                    : 1.0;

                int idx = previousPlaceholderIndex;
                while (idx > 0 && relX < (idx - 0.5) * unitWidth - hyst)
                {
                    idx--;
                }
                while (idx < visibleCount && relX > (idx + 0.5 + phFactor) * unitWidth + hyst)
                {
                    idx++;
                }

                return Math.Max(0, Math.Min(visibleCount, idx));
            }

            for (int i = 0; i < visibleCount; i++)
            {
                if (relX < (i + 0.5) * unitWidth)
                    return i;
            }

            return visibleCount;
        }

        private static double GetEffectiveWeight(UIElement? child)
        {
            if (child == null || child.Visibility == Visibility.Collapsed)
                return 0.0;

            double open = Clamp(GetOpenProgress(child), 0.05, 1.0, 1.0);
            double collapse = Clamp(GetDragCollapseProgress(child), 0.0, 1.0, 0.0);
            double weight = open * (1.0 - collapse);
            return weight > 0.0001 ? weight : 0.0;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            int count = InternalChildren.Count;
            double totalInset = EarClearanceDip * 2.0;
            double maxHeight = 0.0;

            double placeholderWeight = PlaceholderIndex >= 0
                ? Clamp(PlaceholderProgress, 0.0, 1.0, 0.0)
                : 0.0;
            bool hasPlaceholder = PlaceholderIndex >= 0 && placeholderWeight > 0.0001;

            double totalWeight = hasPlaceholder ? placeholderWeight : 0.0;
            for (int i = 0; i < count; i++)
            {
                totalWeight += GetEffectiveWeight(InternalChildren[i]);
            }

            if (totalWeight <= 0.0)
            {
                for (int i = 0; i < count; i++)
                {
                    UIElement child = InternalChildren[i];
                    if (child != null && child.Visibility != Visibility.Collapsed)
                    {
                        child.Measure(new Size(0.0, double.IsInfinity(availableSize.Height) ? 40.0 : availableSize.Height));
                    }
                }

                return new Size(totalInset, double.IsInfinity(availableSize.Height) ? 0.0 : availableSize.Height);
            }

            double viewport = Math.Min(availableSize.Width, TabBarTrackPanel.GetAvailableTabsWidth(this));
            double unitWidth = MaxTabWidth;
            if (!double.IsInfinity(viewport))
            {
                double availForTabs = Math.Max(0.0, viewport - totalInset);
                double rawUnit = availForTabs / totalWeight;
                unitWidth = Math.Max(MinTabWidth, Math.Min(MaxTabWidth, rawUnit));
            }

            double occupiedTabsWidth = hasPlaceholder ? unitWidth * placeholderWeight : 0.0;
            double childAvailHeight = double.IsInfinity(availableSize.Height) ? 40.0 : availableSize.Height;

            for (int i = 0; i < count; i++)
            {
                UIElement child = InternalChildren[i];
                if (child == null || child.Visibility == Visibility.Collapsed)
                    continue;

                double weight = GetEffectiveWeight(child);
                double w = unitWidth * weight;
                child.Measure(new Size(w, childAvailHeight));
                occupiedTabsWidth += w;
                if (child.DesiredSize.Height > maxHeight)
                {
                    maxHeight = child.DesiredSize.Height;
                }
            }

            double desiredWidth = occupiedTabsWidth + totalInset;

            return new Size(
                desiredWidth,
                double.IsInfinity(availableSize.Height) ? maxHeight : Math.Max(maxHeight, availableSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            int count = InternalChildren.Count;
            _slotRects.Clear();
            for (int i = 0; i < count; i++)
                _slotRects.Add(Rect.Empty);

            double totalInset = EarClearanceDip * 2.0;
            double placeholderWeight = PlaceholderIndex >= 0
                ? Clamp(PlaceholderProgress, 0.0, 1.0, 0.0)
                : 0.0;
            bool hasPlaceholder = PlaceholderIndex >= 0 && placeholderWeight > 0.0001;

            int visibleCount = 0;
            double totalWeight = hasPlaceholder ? placeholderWeight : 0.0;

            for (int i = 0; i < count; i++)
            {
                double weight = GetEffectiveWeight(InternalChildren[i]);
                if (weight > 0.0)
                {
                    visibleCount++;
                    totalWeight += weight;
                }
            }

            if (totalWeight <= 0.0)
            {
                for (int i = 0; i < count; i++)
                {
                    UIElement child = InternalChildren[i];
                    if (child != null && child.Visibility != Visibility.Collapsed)
                    {
                        var zeroRect = new Rect(EarClearanceDip, 0.0, 0.0, finalSize.Height);
                        _slotRects[i] = zeroRect;
                        child.Arrange(zeroRect);
                    }
                }

                CurrentSlotUnitWidth = MaxTabWidth;
                PlaceholderRect = Rect.Empty;
                LayoutSlotsUpdated?.Invoke(this, EventArgs.Empty);
                return finalSize;
            }

            double availForTabs = Math.Max(0.0, finalSize.Width - totalInset);
            double unitWidth = Math.Max(MinTabWidth, Math.Min(MaxTabWidth, availForTabs / totalWeight));
            CurrentSlotUnitWidth = unitWidth;

            int clampedPlaceholderIndex = hasPlaceholder
                ? Math.Max(0, Math.Min(PlaceholderIndex, visibleCount))
                : -1;

            double x = EarClearanceDip;
            int visibleIdx = 0;
            bool placeholderPlaced = false;
            PlaceholderRect = Rect.Empty;

            for (int i = 0; i < count; i++)
            {
                UIElement child = InternalChildren[i];
                if (child == null || child.Visibility == Visibility.Collapsed)
                    continue;

                double weight = GetEffectiveWeight(child);

                if (weight > 0.0 && hasPlaceholder && !placeholderPlaced && visibleIdx == clampedPlaceholderIndex)
                {
                    double pw = unitWidth * placeholderWeight;
                    PlaceholderRect = new Rect(x, 0.0, pw, finalSize.Height);
                    x += pw;
                    placeholderPlaced = true;
                }

                double w = unitWidth * weight;
                var slotRect = new Rect(x, 0.0, w, finalSize.Height);
                _slotRects[i] = slotRect;
                child.Arrange(slotRect);
                x += w;

                if (weight > 0.0)
                {
                    visibleIdx++;
                }
            }

            if (hasPlaceholder && !placeholderPlaced)
            {
                double pw = unitWidth * placeholderWeight;
                PlaceholderRect = new Rect(x, 0.0, pw, finalSize.Height);
            }

            LayoutSlotsUpdated?.Invoke(this, EventArgs.Empty);
            return finalSize;
        }

        private static double Clamp(double value, double min, double max, double nanFallback)
        {
            if (double.IsNaN(value)) return nanFallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }

    /// <summary>
    /// Hosts [TabsItemsControl] + [NewTabButton (+)] in the Row 0 title bar:
    /// - Gives TabsItemsControl all available width minus the [+] button;
    /// - Positions [+] immediately to the right of the last tab;
    /// - Leaves Background null so empty space to the right of [+] remains native HTCAPTION draggable space.
    /// </summary>
    public sealed class TabBarTrackPanel : Panel
    {
        // The scroll content is measured with infinite width. Inherit the current track
        // budget instead of feeding its previous viewport back into the next measure.
        internal static readonly DependencyProperty AvailableTabsWidthProperty =
            DependencyProperty.RegisterAttached("AvailableTabsWidth", typeof(double), typeof(TabBarTrackPanel),
                new FrameworkPropertyMetadata(double.PositiveInfinity,
                    FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure));

        internal static double GetAvailableTabsWidth(DependencyObject element) =>
            (double)element.GetValue(AvailableTabsWidthProperty);

        protected override Size MeasureOverride(Size availableSize)
        {
            if (InternalChildren.Count == 0)
                return new Size(0, 0);

            if (InternalChildren.Count == 1)
            {
                InternalChildren[0].Measure(availableSize);
                return InternalChildren[0].DesiredSize;
            }

            UIElement tabsControl = InternalChildren[0];
            UIElement plusButton = InternalChildren[1];

            plusButton.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            double plusWidth = plusButton.DesiredSize.Width;

            double maxTabsWidth = double.IsInfinity(availableSize.Width)
                ? double.PositiveInfinity
                : Math.Max(0.0, availableSize.Width - plusWidth - 4.0);

            tabsControl.SetValue(AvailableTabsWidthProperty, maxTabsWidth);
            tabsControl.Measure(new Size(maxTabsWidth, availableSize.Height));

            double totalW = tabsControl.DesiredSize.Width + plusWidth;
            if (!double.IsInfinity(availableSize.Width))
            {
                totalW = Math.Min(availableSize.Width, totalW);
            }

            double maxH = Math.Max(tabsControl.DesiredSize.Height, plusButton.DesiredSize.Height);
            return new Size(totalW, double.IsInfinity(availableSize.Height) ? maxH : availableSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (InternalChildren.Count == 0)
                return finalSize;

            if (InternalChildren.Count == 1)
            {
                InternalChildren[0].Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
                return finalSize;
            }

            UIElement tabsControl = InternalChildren[0];
            UIElement plusButton = InternalChildren[1];

            double plusWidth = plusButton.DesiredSize.Width;
            double maxTabsWidth = Math.Max(0.0, finalSize.Width - plusWidth - 2.0);
            double tabsWidth = Math.Min(tabsControl.DesiredSize.Width, maxTabsWidth);

            tabsControl.Arrange(new Rect(0, 0, tabsWidth, finalSize.Height));

            // Offset by -3px from tabsWidth because AdaptiveTabStripPanel includes 9px right ear clearance,
            // yielding a clean ~6px visual gap after the last tab pill.
            double plusX = Math.Max(0.0, tabsWidth - 3.0);
            plusButton.Arrange(new Rect(plusX, 0, plusWidth, finalSize.Height));

            return finalSize;
        }
    }
}
