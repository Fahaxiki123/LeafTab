using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Shared;
using LeafTab.Views;

namespace LeafTab.Services
{
    internal enum TabDragPhase
    {
        Idle = 0,
        Pending = 1,
        IntraStripReorder = 2,
        PreSplitDetached = 3,
        SingleWindowMove = 4
    }

    /// <summary>
    /// Process-wide single-STA coordinator for LeafTab's tab drag lifecycle:
    /// - Smooth intra-strip animated reorder (5 DIP deadzone, +/-4 DIP hysteresis, 160ms neighbor glide, 140ms drop settle, edge auto-scroll)
    /// - 1A Hybrid Progressive pre-split (36 DIP detach / +/-18 DIP re-attach hysteresis, 165ms source slot collapse, PrintWindow thumbnail card -> merge capsule)
    /// - 2A Single-tab whole-window move (RestoreBounds on maximized, off-screen park preserving mouse capture when hovering merge target, auto-close on merge)
    /// - 3A Cross-window Z-order-accurate merge detection with pure-layout target placeholder gap (zero dummy tabs in target _tabs)
    /// - 4A Screen left/right edge half-screen split preview and work-area snap
    /// - P0 Esc / Right-click cancel via ThreadPreprocessMessage (bypasses DirectUIHWND focus capture) + 450ms post-cancel context-menu suppression
    /// </summary>
    internal sealed class TabDragCoordinator
    {
        internal const double DragStartThresholdDip = 5.0;
        internal const double DetachThresholdDip = 36.0;
        internal const double ReattachBandDip = 18.0;
        internal const double ReorderHysteresisDip = 4.0;
        internal const double EdgeScrollZoneDip = 28.0;
        internal const double MergeDropZoneTopPadDip = 12.0;
        internal const double MergeDropZoneBottomPadDip = 22.0;
        internal const double EdgeSnapThresholdDip = 14.0;
        internal const int ContextMenuSuppressMs = 450;

        private const int OffscreenParkY = -28000;
        private const int VkEscape = 0x1B;
        private const uint WmContextMenu = 0x007B;
        private const uint WmNcRButtonDown = 0x00A4;
        private const uint WmNcRButtonUp = 0x00A5;

        private static readonly CubicEase s_cubicOutEase = CreateFrozenCubicOutEase();

        private static CubicEase CreateFrozenCubicOutEase()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        public static TabDragCoordinator Shared { get; } = new TabDragCoordinator();

        private sealed class DragSession
        {
            public TabDragPhase Phase = TabDragPhase.Pending;
            public MainWindow SourceWindow = null!;
            public IntPtr SourceHwnd;
            public ExplorerTabItem Tab = null!;
            public FrameworkElement PillElement = null!;
            public FrameworkElement TabContainer = null!;
            public int OriginIndex;
            public int CurrentVisualIndex;
            public PhysicalPoint StartCursorPx;
            public PhysicalPoint LastCursorPx;
            public double GrabOffsetInTabDip;
            public double GrabOffsetRatioX;
            public double GrabOffsetInWindowYDip;
            public double TabWidthDip;
            public bool SourceWasMaximized;
            public Rect SourceRestoreBoundsDip;
            public PhysicalRect OriginalWindowRectPx;
            public int SingleWinGrabOffsetXPx;
            public int SingleWinGrabOffsetYPx;
            public bool IsSingleWindowParkedOffscreen;
            public bool SuppressLostCapture;
            public ExplorerTabItem? PreDetachSelectedTab;
            public MainWindow? MergeTargetWindow;
            public int MergePlaceholderIndex = -1;
            public EdgeSnapResult CurrentEdgeSnap;
            public BitmapSource? CapturedThumbnail;
        }

        private sealed class PendingSettleState
        {
            public MainWindow Window = null!;
            public ExplorerTabItem Tab = null!;
            public int OriginIndex;
            public int TargetIndex;
            public DispatcherTimer? FallbackTimer;
            public bool Completed;
        }

        private DragSession? _session;
        private PendingSettleState? _pendingSettle;
        private Action? _pendingFlyBackRestore;
        private TabDragPreviewWindow? _previewWindow;
        private EdgeSnapPreviewWindow? _edgeSnapWindow;
        private readonly DispatcherTimer _edgeScrollTimer;
        private bool _isMessageHookAttached;
        private long _suppressContextMenuUntilTick;

        internal TabDragPhase CurrentPhase => _session?.Phase ?? TabDragPhase.Idle;
        internal bool IsDragActive => _session != null;
        internal MainWindow? ActiveSourceWindow => _session?.SourceWindow;
        internal ExplorerTabItem? ActiveDraggedTab => _session?.Tab;

        private TabDragCoordinator()
        {
            _edgeScrollTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _edgeScrollTimer.Tick += EdgeScrollTimer_Tick;
        }

        internal bool ShouldSuppressContextMenu() =>
            Stopwatch.GetTimestamp() < _suppressContextMenuUntilTick;

        internal void SuppressContextMenuBriefly(int durationMs = ContextMenuSuppressMs)
        {
            long ticks = (long)(Stopwatch.Frequency * (durationMs / 1000.0));
            _suppressContextMenuUntilTick = Stopwatch.GetTimestamp() + ticks;
        }

        internal void BeginTabPress(MainWindow sourceWindow, ExplorerTabItem tab, FrameworkElement pillElement, MouseButtonEventArgs e)
        {
            if (sourceWindow == null || tab == null || pillElement == null || sourceWindow.IsClosingOrClosed)
                return;

            // Finalize any in-flight 140ms drop settle or cancel fly-back so state is 100% deterministic.
            FlushPendingSettleImmediate();
            FlushPendingFlyBackImmediate();

            if (_session != null)
            {
                CancelActiveDrag(animateFlyBack: false);
            }

            int originIdx = sourceWindow.Tabs.IndexOf(tab);
            if (originIdx < 0)
                return;

            FrameworkElement? container = sourceWindow.GetTabContainer(tab);
            if (container == null)
                return;

            IntPtr sourceHwnd = sourceWindow.GetWindowHandle();
            if (!TabDragWin32Helper.TryGetCursorPosPx(out PhysicalPoint cursorPx))
            {
                Point screenPt = pillElement.PointToScreen(e.GetPosition(pillElement));
                cursorPx = new PhysicalPoint((int)Math.Round(screenPt.X), (int)Math.Round(screenPt.Y));
            }

            TabDragWin32Helper.TryGetWindowRectPx(sourceHwnd, out PhysicalRect origRectPx);

            Point posInContainer = e.GetPosition(container);
            double tabWidth = container.ActualWidth > 1.0 ? container.ActualWidth : 160.0;
            double grabInTab = Clamp(posInContainer.X, 14.0, Math.Max(14.0, tabWidth - 14.0));
            double grabRatioX = Clamp(posInContainer.X / tabWidth, 0.1, 0.9);
            Point posInRow0 = e.GetPosition(sourceWindow.GetTabTitleBarSurface());
            double grabYDip = Clamp(posInRow0.Y, 6.0, 34.0);

            bool wasMaximized = sourceWindow.WindowState == WindowState.Maximized;
            Rect restoreBounds = wasMaximized
                ? sourceWindow.RestoreBounds
                : new Rect(sourceWindow.Left, sourceWindow.Top, sourceWindow.ActualWidth > 0 ? sourceWindow.ActualWidth : sourceWindow.Width,
                    sourceWindow.ActualHeight > 0 ? sourceWindow.ActualHeight : sourceWindow.Height);
            if (restoreBounds.Width < sourceWindow.MinWidth || restoreBounds.Height < sourceWindow.MinHeight)
            {
                restoreBounds = new Rect(sourceWindow.Left, sourceWindow.Top, 1160.0, 740.0);
            }

            _session = new DragSession
            {
                Phase = TabDragPhase.Pending,
                SourceWindow = sourceWindow,
                SourceHwnd = sourceHwnd,
                Tab = tab,
                PillElement = pillElement,
                TabContainer = container,
                OriginIndex = originIdx,
                CurrentVisualIndex = originIdx,
                StartCursorPx = cursorPx,
                LastCursorPx = cursorPx,
                GrabOffsetInTabDip = grabInTab,
                GrabOffsetRatioX = grabRatioX,
                GrabOffsetInWindowYDip = grabYDip,
                TabWidthDip = tabWidth,
                SourceWasMaximized = wasMaximized,
                SourceRestoreBoundsDip = restoreBounds,
                OriginalWindowRectPx = origRectPx,
                PreDetachSelectedTab = sourceWindow.SelectedTab
            };

            AttachMessageHook();
            if (!pillElement.CaptureMouse())
            {
                DetachMessageHook();
                _session = null;
            }
        }

        internal void OnTabMouseMove(MainWindow sourceWindow, FrameworkElement pillElement, MouseEventArgs e)
        {
            DragSession? s = _session;
            if (s == null || !ReferenceEquals(s.SourceWindow, sourceWindow))
                return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                CompleteTabDrag(sourceWindow, pillElement);
                return;
            }

            if (sourceWindow.IsClosingOrClosed || !sourceWindow.Tabs.Contains(s.Tab))
            {
                CancelActiveDrag(animateFlyBack: false);
                return;
            }

            if (!TabDragWin32Helper.TryGetCursorPosPx(out PhysicalPoint cursorPx))
            {
                Point screenPt = pillElement.PointToScreen(e.GetPosition(pillElement));
                cursorPx = new PhysicalPoint((int)Math.Round(screenPt.X), (int)Math.Round(screenPt.Y));
            }

            s.LastCursorPx = cursorPx;

            if (s.Phase == TabDragPhase.Pending)
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(sourceWindow);
                double dxDip = (cursorPx.X - s.StartCursorPx.X) / Math.Max(0.1, dpi.DpiScaleX);
                double dyDip = (cursorPx.Y - s.StartCursorPx.Y) / Math.Max(0.1, dpi.DpiScaleY);
                if (Math.Sqrt(dxDip * dxDip + dyDip * dyDip) < DragStartThresholdDip)
                    return;

                if (sourceWindow.Tabs.Count <= 1)
                {
                    EnterSingleWindowMove(s, cursorPx);
                }
                else
                {
                    EnterIntraStripReorder(s);
                }
            }

            switch (s.Phase)
            {
                case TabDragPhase.IntraStripReorder:
                    HandleIntraStripReorder(s, cursorPx);
                    break;
                case TabDragPhase.PreSplitDetached:
                    HandlePreSplitDetached(s, cursorPx);
                    break;
                case TabDragPhase.SingleWindowMove:
                    HandleSingleWindowMove(s, cursorPx);
                    break;
            }
        }

        internal void CompleteTabDrag(MainWindow sourceWindow, FrameworkElement? pillElement)
        {
            DragSession? s = _session;
            if (s == null || !ReferenceEquals(s.SourceWindow, sourceWindow))
                return;

            _session = null;
            StopEdgeScroll();
            DetachMessageHook();
            ReleaseCaptureSafe(pillElement ?? s.PillElement);

            switch (s.Phase)
            {
                case TabDragPhase.Pending:
                    return;

                case TabDragPhase.IntraStripReorder:
                    FinishIntraStripReorder(s);
                    return;

                case TabDragPhase.PreSplitDetached:
                    FinishPreSplitDetached(s);
                    return;

                case TabDragPhase.SingleWindowMove:
                    FinishSingleWindowMove(s);
                    return;
            }
        }

        internal void OnLostMouseCapture(MainWindow sourceWindow, FrameworkElement? pillElement)
        {
            DragSession? s = _session;
            if (s == null || !ReferenceEquals(s.SourceWindow, sourceWindow))
                return;

            if (s.SuppressLostCapture)
                return;

            CancelActiveDrag(animateFlyBack: true);
        }

        internal void NotifyWindowClosingOrClosed(MainWindow window)
        {
            if (window == null)
                return;

            if (_pendingSettle != null && ReferenceEquals(_pendingSettle.Window, window))
            {
                FlushPendingSettleImmediate();
            }

            DragSession? s = _session;
            if (s == null)
                return;

            if (ReferenceEquals(s.SourceWindow, window))
            {
                CancelActiveDrag(animateFlyBack: false);
            }
            else if (ReferenceEquals(s.MergeTargetWindow, window))
            {
                ClearMergeTarget(s, animate: false);
            }
        }

        internal void CancelActiveDrag(bool animateFlyBack = true)
        {
            DragSession? s = _session;
            if (s == null)
                return;

            _session = null;
            StopEdgeScroll();
            DetachMessageHook();
            ReleaseCaptureSafe(s.PillElement);

            ClearMergeTarget(s, animate: animateFlyBack);
            HideEdgeSnap(s);

            MainWindow src = s.SourceWindow;
            bool srcAlive = !src.IsClosingOrClosed && src.Tabs.Contains(s.Tab);
            bool animate = animateFlyBack && TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            if (s.Phase == TabDragPhase.IntraStripReorder && srcAlive)
            {
                AdaptiveTabStripPanel.SetIsDraggingTab(s.TabContainer, false);
                AnimateAllTabsBackToOrigin(src, animate);
                return;
            }

            if (s.Phase == TabDragPhase.PreSplitDetached)
            {
                if (srcAlive)
                {
                    // Restore dragged tab as selected and smoothly re-expand its collapsed slot.
                    src.ActivateTabForDragPreview(s.Tab);
                    AnimateCollapseProgress(s.TabContainer, 0.0, animate ? 165 : 0);
                    AnimateAllTabsBackToOrigin(src, animate);

                    if (animate && _previewWindow != null && _previewWindow.IsVisible)
                    {
                        PhysicalRect targetSlotPx = src.GetTabContainerScreenRectPx(s.TabContainer);
                        FrameworkElement container = s.TabContainer;
                        _pendingFlyBackRestore = () => container.Opacity = 1.0;
                        _previewWindow.FlyBackAndHide(targetSlotPx, () =>
                        {
                            Action? restore = _pendingFlyBackRestore;
                            _pendingFlyBackRestore = null;
                            restore?.Invoke();
                        });
                    }
                    else
                    {
                        s.TabContainer.Opacity = 1.0;
                        _previewWindow?.HideImmediate();
                    }
                }
                else
                {
                    _previewWindow?.HideImmediate();
                }
                return;
            }

            if (s.Phase == TabDragPhase.SingleWindowMove)
            {
                _previewWindow?.HideImmediate();
                if (!src.IsClosingOrClosed)
                {
                    s.IsSingleWindowParkedOffscreen = false;
                    RestoreSingleWindowBounds(src, s.SourceHwnd, s.OriginalWindowRectPx, s.SourceWasMaximized, s.SourceRestoreBoundsDip);
                }
            }
        }

        internal void DisposeOverlays()
        {
            CancelActiveDrag(animateFlyBack: false);
            FlushPendingFlyBackImmediate();
            FlushPendingSettleImmediate();

            try { _previewWindow?.Close(); } catch { }
            _previewWindow = null;
            try { _edgeSnapWindow?.Close(); } catch { }
            _edgeSnapWindow = null;
        }

        // ==================== PHASE TRANSITIONS & HANDLERS ====================

        private void EnterIntraStripReorder(DragSession s)
        {
            s.Phase = TabDragPhase.IntraStripReorder;
            AdaptiveTabStripPanel.SetIsDraggingTab(s.TabContainer, true);
            EnsureTranslateTransform(s.TabContainer).Y = -1.0;
            _edgeScrollTimer.Start();
        }

        private void EnterSingleWindowMove(DragSession s, PhysicalPoint cursorPx)
        {
            s.Phase = TabDragPhase.SingleWindowMove;
            MainWindow src = s.SourceWindow;

            if (s.SourceWasMaximized && src.WindowState == WindowState.Maximized)
            {
                MonitorMetrics mon = TabDragWin32Helper.GetMonitorMetricsAtPoint(cursorPx.X, cursorPx.Y);
                double widthDip = Math.Max(src.MinWidth, s.SourceRestoreBoundsDip.Width);
                double heightDip = Math.Max(src.MinHeight, s.SourceRestoreBoundsDip.Height);
                int widthPx = (int)Math.Round(widthDip * mon.ScaleX);
                int heightPx = (int)Math.Round(heightDip * mon.ScaleY);

                // Anchor cursor smoothly onto the sole tab head after restoring from Maximized.
                double anchorDipX = Clamp(39.0 + AdaptiveTabStripPanel.EarClearanceDip + s.GrabOffsetInTabDip, 48.0, Math.Max(80.0, widthDip - 140.0));
                s.SingleWinGrabOffsetXPx = (int)Math.Round(anchorDipX * mon.ScaleX);
                s.SingleWinGrabOffsetYPx = (int)Math.Round(s.GrabOffsetInWindowYDip * mon.ScaleY);

                s.SuppressLostCapture = true;
                try
                {
                    src.WindowState = WindowState.Normal;
                    var restoredRect = PhysicalRect.FromXYWH(
                        cursorPx.X - s.SingleWinGrabOffsetXPx,
                        cursorPx.Y - s.SingleWinGrabOffsetYPx,
                        widthPx,
                        heightPx);
                    TabDragWin32Helper.SetWindowBoundsPxNoActivate(s.SourceHwnd, restoredRect);
                    if (!s.PillElement.IsMouseCaptured)
                    {
                        s.PillElement.CaptureMouse();
                    }
                }
                finally
                {
                    s.SuppressLostCapture = false;
                }
            }
            else
            {
                TabDragWin32Helper.TryGetWindowRectPx(s.SourceHwnd, out PhysicalRect curRect);
                if (!curRect.IsEmpty)
                {
                    s.OriginalWindowRectPx = curRect;
                }
                s.SingleWinGrabOffsetXPx = cursorPx.X - s.OriginalWindowRectPx.Left;
                s.SingleWinGrabOffsetYPx = cursorPx.Y - s.OriginalWindowRectPx.Top;
            }

            TabDragWin32Helper.BringWindowToFrontNoActivate(s.SourceHwnd);
        }

        private void HandleIntraStripReorder(DragSession s, PhysicalPoint cursorPx)
        {
            MainWindow src = s.SourceWindow;
            PhysicalRect stripPx = src.GetTabStripScreenRectPx();
            DpiScale dpi = VisualTreeHelper.GetDpi(src);
            double scaleY = Math.Max(0.1, dpi.DpiScaleY);

            double distAboveDip = (stripPx.Top - cursorPx.Y) / scaleY;
            double distBelowDip = (cursorPx.Y - stripPx.Bottom) / scaleY;

            if (src.Tabs.Count > 1 && (distAboveDip > DetachThresholdDip || distBelowDip > DetachThresholdDip))
            {
                TransitionToPreSplitDetached(s, cursorPx);
                return;
            }

            AdaptiveTabStripPanel? panel = src.GetTabStripPanel();
            if (panel == null || src.Tabs.Count <= 1)
                return;

            double panelLocalX;
            try
            {
                panelLocalX = panel.PointFromScreen(new Point(cursorPx.X, cursorPx.Y)).X;
            }
            catch
            {
                return;
            }

            int count = src.Tabs.Count;
            Rect originRect = panel.GetSlotRect(s.OriginIndex);
            double unitWidth = panel.CurrentSlotUnitWidth > 1.0 ? panel.CurrentSlotUnitWidth : originRect.Width;
            if (unitWidth <= 1.0)
                return;

            double desiredLeft = ComputeClampedDragLeft(
                panelLocalX,
                s.GrabOffsetInTabDip,
                count,
                unitWidth,
                AdaptiveTabStripPanel.EarClearanceDip);

            TranslateTransform draggedTx = EnsureTranslateTransform(s.TabContainer);
            draggedTx.BeginAnimation(TranslateTransform.XProperty, null);
            draggedTx.X = desiredLeft - originRect.Left;
            draggedTx.Y = -1.0;

            double dragVisualCenter = desiredLeft + unitWidth * 0.5;
            int newVisualIdx = ComputeIntraStripTargetIndex(
                dragVisualCenter,
                s.CurrentVisualIndex,
                count,
                unitWidth,
                AdaptiveTabStripPanel.EarClearanceDip,
                ReorderHysteresisDip);

            if (newVisualIdx != s.CurrentVisualIndex)
            {
                s.CurrentVisualIndex = newVisualIdx;
                UpdateIntraStripSiblingOffsets(src, s.OriginIndex, s.CurrentVisualIndex, unitWidth,
                    animate: TabDragWin32Helper.AreClientAreaAnimationsEnabled());
            }
        }

        private void TransitionToPreSplitDetached(DragSession s, PhysicalPoint cursorPx)
        {
            StopEdgeScroll();
            s.Phase = TabDragPhase.PreSplitDetached;

            MainWindow src = s.SourceWindow;
            bool animate = TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            // 1. Capture live content thumbnail BEFORE switching source window to its fallback neighbor tab.
            if (s.CapturedThumbnail == null && s.SourceHwnd != IntPtr.Zero)
            {
                int topCropPx = src.GetChromeTopHeightPx();
                s.CapturedThumbnail = TabDragWin32Helper.CaptureWindowThumbnail(s.SourceHwnd, 600, 400, topCropPx);
            }

            // 2. Collapse dragged tab container cleanly (keep Visibility=Visible so Mouse.Capture stays intact!).
            AdaptiveTabStripPanel.SetIsDraggingTab(s.TabContainer, false);
            TranslateTransform draggedTx = EnsureTranslateTransform(s.TabContainer);
            draggedTx.BeginAnimation(TranslateTransform.XProperty, null);
            draggedTx.BeginAnimation(TranslateTransform.YProperty, null);
            draggedTx.X = 0.0;
            draggedTx.Y = 0.0;
            s.TabContainer.Opacity = 0.0;

            // Animate siblings back to transform X=0 in lockstep (165ms CubicOut) with DragCollapseProgress (0 -> 1)
            // so tabs that had already slid over OriginIndex stay rock-steady with zero jump!
            AnimateCollapseProgress(s.TabContainer, 1.0, animate ? 165 : 0);
            AnimateAllTabsBackToOrigin(src, animate, durationMs: 165);

            // 3. Preview adjacent neighbor tab immediately inside source window.
            if (src.Tabs.Count > 1)
            {
                int fallbackIdx = s.OriginIndex > 0 ? s.OriginIndex - 1 : 1;
                if (fallbackIdx >= 0 && fallbackIdx < src.Tabs.Count)
                {
                    src.ActivateTabForDragPreview(src.Tabs[fallbackIdx]);
                }
            }

            // 4. Show non-activating floating Liquid Glass thumbnail card.
            TabDragPreviewWindow preview = EnsurePreviewWindow();
            preview.ShowPreview(
                s.Tab.Title,
                s.Tab.Icon,
                s.CapturedThumbnail,
                s.Tab.AddressText,
                TabPreviewVisualMode.Card,
                cursorPx.X,
                cursorPx.Y,
                s.GrabOffsetRatioX);

            // Evaluate immediate merge/snap state on this cursor frame.
            HandlePreSplitDetached(s, cursorPx);
        }

        private void HandlePreSplitDetached(DragSession s, PhysicalPoint cursorPx)
        {
            MainWindow src = s.SourceWindow;

            // 1. Check magnetic re-attach back into source window's Row 0 (+/-18 DIP band).
            if (src.Tabs.Count > 1 && CanReattachToSourceWindow(s, cursorPx))
            {
                ReattachToSourceWindow(s, cursorPx);
                return;
            }

            // 2. Check cross-window merge target (Z-order accurate; visible sourceWin is NOT excluded so it blocks punch-through!).
            MainWindow? targetWin = FindMergeTargetWindow(s, cursorPx, excludeSourceWindow: false);
            if (targetWin != null)
            {
                HideEdgeSnap(s);
                TabDragPreviewWindow preview = EnsurePreviewWindow();
                if (preview.CurrentMode != TabPreviewVisualMode.MergeCapsule)
                {
                    preview.SetVisualMode(TabPreviewVisualMode.MergeCapsule, animate: TabDragWin32Helper.AreClientAreaAnimationsEnabled());
                }
                preview.UpdateCursorPositionPx(cursorPx.X, cursorPx.Y);
                UpdateMergeTarget(s, targetWin, cursorPx);
                return;
            }

            // 3. Empty space: clear any target placeholder, evaluate 4A half-screen edge snap, keep Card preview.
            ClearMergeTarget(s, animate: true);
            UpdateEdgeSnap(s, cursorPx);

            TabDragPreviewWindow cardPreview = EnsurePreviewWindow();
            if (cardPreview.CurrentMode != TabPreviewVisualMode.Card)
            {
                cardPreview.SetVisualMode(TabPreviewVisualMode.Card, animate: TabDragWin32Helper.AreClientAreaAnimationsEnabled());
            }
            cardPreview.UpdateCursorPositionPx(cursorPx.X, cursorPx.Y);
        }

        private bool CanReattachToSourceWindow(DragSession s, PhysicalPoint cursorPx)
        {
            MainWindow src = s.SourceWindow;
            if (!src.IsPointInReattachBandPx(cursorPx, ReattachBandDip))
                return false;

            IntPtr topHwnd = TabDragWin32Helper.FindTopmostVisibleWindowAtPointPx(
                cursorPx.X,
                cursorPx.Y,
                BuildOverlayExcludedHwnds(includeSourceWindow: false));

            if (topHwnd == s.SourceHwnd)
                return true;

            // If cursor is in the 18 DIP magnetic halo just above the top edge of sourceWindow,
            // allow re-attach ONLY over desktop/empty space (never penetrate a third-party app above sourceWindow).
            PhysicalRect stripPx = src.GetTabStripScreenRectPx();
            if (cursorPx.Y < stripPx.Top && TabDragWin32Helper.IsDesktopOrEmptyWindow(topHwnd))
            {
                return true;
            }

            return false;
        }

        private void ReattachToSourceWindow(DragSession s, PhysicalPoint cursorPx)
        {
            ClearMergeTarget(s, animate: true);
            HideEdgeSnap(s);
            _previewWindow?.HideImmediate();

            MainWindow src = s.SourceWindow;
            bool animate = TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            s.Phase = TabDragPhase.IntraStripReorder;
            src.ActivateTabForDragPreview(s.Tab);
            s.TabContainer.Opacity = 1.0;
            AdaptiveTabStripPanel.SetIsDraggingTab(s.TabContainer, true);
            AnimateCollapseProgress(s.TabContainer, 0.0, animate ? 165 : 0);

            AdaptiveTabStripPanel? panel = src.GetTabStripPanel();
            if (panel != null && src.Tabs.Count > 1)
            {
                try
                {
                    double panelLocalX = panel.PointFromScreen(new Point(cursorPx.X, cursorPx.Y)).X;
                    double unitWidth = panel.CurrentSlotUnitWidth > 1.0 ? panel.CurrentSlotUnitWidth : s.TabWidthDip;
                    double relX = panelLocalX - AdaptiveTabStripPanel.EarClearanceDip;
                    int reIdx = Clamp((int)Math.Floor(relX / Math.Max(1.0, unitWidth)), 0, src.Tabs.Count - 1);
                    s.CurrentVisualIndex = reIdx;
                    UpdateIntraStripSiblingOffsets(src, s.OriginIndex, s.CurrentVisualIndex, unitWidth, animate);
                }
                catch
                {
                }
            }

            _edgeScrollTimer.Start();
            HandleIntraStripReorder(s, cursorPx);
        }

        private void HandleSingleWindowMove(DragSession s, PhysicalPoint cursorPx)
        {
            MainWindow src = s.SourceWindow;
            MonitorMetrics mon = TabDragWin32Helper.GetMonitorMetricsAtPoint(cursorPx.X, cursorPx.Y);
            int desiredLeft = cursorPx.X - s.SingleWinGrabOffsetXPx;
            int desiredTop = Math.Max(mon.MonitorAreaPx.Top - 8, cursorPx.Y - s.SingleWinGrabOffsetYPx);

            MainWindow? targetWin = FindMergeTargetWindow(s, cursorPx, excludeSourceWindow: true);
            if (targetWin != null)
            {
                HideEdgeSnap(s);

                // Park single-tab source window off-screen (keeping WS_VISIBLE & SetCapture intact!)
                // instead of SW_HIDE or WS_EX_LAYERED (which break capture / HwndHost rendering).
                if (!s.IsSingleWindowParkedOffscreen)
                {
                    s.IsSingleWindowParkedOffscreen = true;
                    src.SetSuppressPlacementSaveOnClose(true);
                    TabDragWin32Helper.MoveWindowPositionPxNoActivate(s.SourceHwnd, mon.MonitorAreaPx.Left, OffscreenParkY);
                }

                TabDragPreviewWindow preview = EnsurePreviewWindow();
                if (!preview.IsVisible)
                {
                    preview.ShowPreview(
                        s.Tab.Title,
                        s.Tab.Icon,
                        thumbnail: null,
                        s.Tab.AddressText,
                        TabPreviewVisualMode.MergeCapsule,
                        cursorPx.X,
                        cursorPx.Y,
                        s.GrabOffsetRatioX);
                }
                else
                {
                    if (preview.CurrentMode != TabPreviewVisualMode.MergeCapsule)
                    {
                        preview.SetVisualMode(TabPreviewVisualMode.MergeCapsule, animate: TabDragWin32Helper.AreClientAreaAnimationsEnabled());
                    }
                    preview.UpdateCursorPositionPx(cursorPx.X, cursorPx.Y);
                }

                UpdateMergeTarget(s, targetWin, cursorPx);
                return;
            }

            // Not over any merge target: restore source window on screen immediately and track cursor.
            ClearMergeTarget(s, animate: true);
            _previewWindow?.HideImmediate();

            if (s.IsSingleWindowParkedOffscreen)
            {
                s.IsSingleWindowParkedOffscreen = false;
                src.SetSuppressPlacementSaveOnClose(false);
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(s.SourceHwnd, desiredLeft, desiredTop);
                TabDragWin32Helper.BringWindowToFrontNoActivate(s.SourceHwnd);
            }
            else
            {
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(s.SourceHwnd, desiredLeft, desiredTop);
            }

            UpdateEdgeSnap(s, cursorPx);
        }

        // ==================== DROP COMMIT HANDLERS ====================

        private void FinishIntraStripReorder(DragSession s)
        {
            MainWindow src = s.SourceWindow;
            if (src.IsClosingOrClosed || !src.Tabs.Contains(s.Tab))
                return;

            AdaptiveTabStripPanel? panel = src.GetTabStripPanel();
            bool animate = TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            if (!animate || panel == null)
            {
                ResetTabVisualTransformsImmediate(src);
                AdaptiveTabStripPanel.SetIsDraggingTab(s.TabContainer, false);
                if (s.CurrentVisualIndex != s.OriginIndex)
                {
                    src.CommitTabReorder(s.OriginIndex, s.CurrentVisualIndex);
                }
                return;
            }

            Rect originRect = panel.GetSlotRect(s.OriginIndex);
            Rect targetRect = panel.GetSlotRect(s.CurrentVisualIndex);
            double settleTargetX = targetRect.Left - originRect.Left;

            var settle = new PendingSettleState
            {
                Window = src,
                Tab = s.Tab,
                OriginIndex = s.OriginIndex,
                TargetIndex = s.CurrentVisualIndex
            };
            _pendingSettle = settle;

            var animX = new DoubleAnimation(settleTargetX, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = s_cubicOutEase
            };
            var animY = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = s_cubicOutEase
            };

            animX.Completed += (_, _) => CompletePendingSettle(settle);

            // Safety fallback timer in case WPF animation completion is preempted by layout unload.
            var fallback = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            fallback.Tick += (_, _) => CompletePendingSettle(settle);
            settle.FallbackTimer = fallback;
            fallback.Start();

            TranslateTransform tx = EnsureTranslateTransform(s.TabContainer);
            tx.BeginAnimation(TranslateTransform.XProperty, animX);
            tx.BeginAnimation(TranslateTransform.YProperty, animY);
        }

        private void CompletePendingSettle(PendingSettleState settle)
        {
            if (settle.Completed)
                return;

            settle.Completed = true;
            settle.FallbackTimer?.Stop();
            settle.FallbackTimer = null;

            if (ReferenceEquals(_pendingSettle, settle))
            {
                _pendingSettle = null;
            }

            MainWindow win = settle.Window;
            if (win.IsClosingOrClosed)
                return;

            ResetTabVisualTransformsImmediate(win);
            if (settle.TargetIndex != settle.OriginIndex && win.Tabs.Contains(settle.Tab))
            {
                int currentIdx = win.Tabs.IndexOf(settle.Tab);
                if (currentIdx >= 0 && currentIdx != settle.TargetIndex)
                {
                    win.CommitTabReorder(currentIdx, settle.TargetIndex);
                }
            }
        }

        internal void FlushPendingSettleImmediate()
        {
            if (_pendingSettle != null)
            {
                CompletePendingSettle(_pendingSettle);
            }
        }

        private void FlushPendingFlyBackImmediate()
        {
            Action? restore = _pendingFlyBackRestore;
            _pendingFlyBackRestore = null;
            restore?.Invoke();
        }

        private void FinishPreSplitDetached(DragSession s)
        {
            MainWindow src = s.SourceWindow;
            MainWindow? targetWin = s.MergeTargetWindow;
            int insertIndex = s.MergePlaceholderIndex;
            EdgeSnapResult snap = s.CurrentEdgeSnap;

            HideEdgeSnap(s);
            _previewWindow?.HideImmediate();

            if (src.IsClosingOrClosed || !src.Tabs.Contains(s.Tab))
            {
                if (targetWin != null) targetWin.ClearMergePlaceholder(animate: false);
                return;
            }

            if (targetWin != null && !targetWin.IsClosingOrClosed && !ReferenceEquals(targetWin, src))
            {
                _ = ExecuteMergeWithRollbackAsync(
                    src,
                    s.Tab,
                    s.TabContainer,
                    targetWin,
                    insertIndex,
                    allowSingleTabTransfer: false,
                    s.OriginalWindowRectPx,
                    s.SourceWasMaximized,
                    s.SourceRestoreBoundsDip);
                return;
            }

            PhysicalRect targetBoundsPx;
            if (snap.Side != EdgeSnapSide.None && !snap.TargetWorkAreaHalfPx.IsEmpty)
            {
                targetBoundsPx = snap.TargetWorkAreaHalfPx;
            }
            else
            {
                MonitorMetrics mon = TabDragWin32Helper.GetMonitorMetricsAtPoint(s.LastCursorPx.X, s.LastCursorPx.Y);
                double widthDip = Math.Max(src.MinWidth, s.SourceRestoreBoundsDip.Width);
                double heightDip = Math.Max(src.MinHeight, s.SourceRestoreBoundsDip.Height);
                int widthPx = (int)Math.Round(widthDip * mon.ScaleX);
                int heightPx = (int)Math.Round(heightDip * mon.ScaleY);

                double anchorDipX = 39.0 + AdaptiveTabStripPanel.EarClearanceDip + Math.Min(192.0, s.TabWidthDip) * s.GrabOffsetRatioX;
                int desiredLeftPx = s.LastCursorPx.X - (int)Math.Round(anchorDipX * mon.ScaleX);
                int desiredTopPx = s.LastCursorPx.Y - (int)Math.Round(s.GrabOffsetInWindowYDip * mon.ScaleY);

                targetBoundsPx = TabDragWin32Helper.ClampWindowRectToMonitorWorkAreaPx(
                    desiredLeftPx,
                    desiredTopPx,
                    widthPx,
                    heightPx,
                    s.LastCursorPx.X,
                    s.LastCursorPx.Y);
            }

            _ = ExecuteSplitToNewWindowWithRollbackAsync(src, s.Tab, s.TabContainer, targetBoundsPx);
        }

        private void FinishSingleWindowMove(DragSession s)
        {
            MainWindow src = s.SourceWindow;
            MainWindow? targetWin = s.MergeTargetWindow;
            int insertIndex = s.MergePlaceholderIndex;
            EdgeSnapResult snap = s.CurrentEdgeSnap;

            HideEdgeSnap(s);
            _previewWindow?.HideImmediate();

            if (src.IsClosingOrClosed || !src.Tabs.Contains(s.Tab))
            {
                if (targetWin != null) targetWin.ClearMergePlaceholder(animate: false);
                if (!src.IsClosingOrClosed && s.IsSingleWindowParkedOffscreen)
                {
                    s.IsSingleWindowParkedOffscreen = false;
                    RestoreSingleWindowBounds(src, s.SourceHwnd, s.OriginalWindowRectPx, s.SourceWasMaximized, s.SourceRestoreBoundsDip);
                }
                return;
            }

            if (targetWin != null && !targetWin.IsClosingOrClosed && !ReferenceEquals(targetWin, src))
            {
                _ = ExecuteMergeWithRollbackAsync(
                    src,
                    s.Tab,
                    s.TabContainer,
                    targetWin,
                    insertIndex,
                    allowSingleTabTransfer: true,
                    s.OriginalWindowRectPx,
                    s.SourceWasMaximized,
                    s.SourceRestoreBoundsDip);
                return;
            }

            // Dropped in empty space -> keep window at dropped location (or apply 4A half-screen snap).
            if (s.IsSingleWindowParkedOffscreen)
            {
                s.IsSingleWindowParkedOffscreen = false;
                src.SetSuppressPlacementSaveOnClose(false);
                int left = s.LastCursorPx.X - s.SingleWinGrabOffsetXPx;
                int top = s.LastCursorPx.Y - s.SingleWinGrabOffsetYPx;
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(s.SourceHwnd, left, top);
            }

            if (snap.Side != EdgeSnapSide.None && !snap.TargetWorkAreaHalfPx.IsEmpty)
            {
                TabDragWin32Helper.SetWindowBoundsPxNoActivate(s.SourceHwnd, snap.TargetWorkAreaHalfPx);
                src.BringWindowToFront();
            }

            src.NotifyPlacementChangedAfterDrag();
        }

        private static async Task ExecuteSplitToNewWindowWithRollbackAsync(
            MainWindow src,
            ExplorerTabItem tab,
            FrameworkElement container,
            PhysicalRect targetBoundsPx)
        {
            MainWindow? created = null;
            try
            {
                created = await src.MoveTabToNewWindowAtBoundsPxAsync(tab, targetBoundsPx);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("tab-drag-split-failed", ex);
            }

            if (created == null && !src.IsClosingOrClosed && src.Tabs.Contains(tab))
            {
                RestoreCollapsedSourceContainer(src, tab, container);
            }
        }

        private static async Task ExecuteMergeWithRollbackAsync(
            MainWindow src,
            ExplorerTabItem tab,
            FrameworkElement container,
            MainWindow targetWin,
            int insertIndex,
            bool allowSingleTabTransfer,
            PhysicalRect originalSourceRectPx,
            bool sourceWasMaximized,
            Rect sourceRestoreBoundsDip)
        {
            MainWindow? merged = null;
            try
            {
                merged = await src.MergeTabIntoWindowAsync(tab, targetWin, insertIndex, allowSingleTabTransfer);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("tab-drag-merge-failed", ex);
            }

            if (merged == null)
            {
                if (!targetWin.IsClosingOrClosed)
                {
                    targetWin.ClearMergePlaceholder(animate: false);
                }

                if (!src.IsClosingOrClosed)
                {
                    if (allowSingleTabTransfer)
                    {
                        RestoreSingleWindowBounds(src, src.GetWindowHandle(), originalSourceRectPx, sourceWasMaximized, sourceRestoreBoundsDip);
                    }
                    else if (src.Tabs.Contains(tab))
                    {
                        RestoreCollapsedSourceContainer(src, tab, container);
                    }
                }
            }
            else if (allowSingleTabTransfer && !src.IsClosingOrClosed)
            {
                // Even if TransferTabAsync succeeded, src can remain alive if SourceStillMatches() returned false
                // or a concurrent external launch added another tab to src. Never leave src parked off-screen!
                RestoreSingleWindowBounds(src, src.GetWindowHandle(), originalSourceRectPx, sourceWasMaximized, sourceRestoreBoundsDip);
            }
        }

        private static void RestoreSingleWindowBounds(
            MainWindow src,
            IntPtr srcHwnd,
            PhysicalRect originalWindowRectPx,
            bool sourceWasMaximized,
            Rect sourceRestoreBoundsDip)
        {
            src.SetSuppressPlacementSaveOnClose(false);
            if (srcHwnd == IntPtr.Zero)
                return;

            if (sourceWasMaximized)
            {
                // Restore Normal RestoreBounds first so setting WindowState=Maximized preserves true pre-maximize bounds!
                if (!sourceRestoreBoundsDip.IsEmpty &&
                    sourceRestoreBoundsDip.Width >= src.MinWidth &&
                    sourceRestoreBoundsDip.Height >= src.MinHeight)
                {
                    int anchorX = !originalWindowRectPx.IsEmpty
                        ? originalWindowRectPx.Left + originalWindowRectPx.Width / 2
                        : (int)Math.Round(sourceRestoreBoundsDip.Left + sourceRestoreBoundsDip.Width / 2);
                    int anchorY = !originalWindowRectPx.IsEmpty
                        ? originalWindowRectPx.Top + originalWindowRectPx.Height / 2
                        : (int)Math.Round(sourceRestoreBoundsDip.Top + sourceRestoreBoundsDip.Height / 2);

                    MonitorMetrics mon = TabDragWin32Helper.GetMonitorMetricsAtPoint(anchorX, anchorY);
                    int wPx = (int)Math.Round(sourceRestoreBoundsDip.Width * mon.ScaleX);
                    int hPx = (int)Math.Round(sourceRestoreBoundsDip.Height * mon.ScaleY);
                    PhysicalRect normalPx = TabDragWin32Helper.ClampWindowRectToMonitorWorkAreaPx(
                        (int)Math.Round(sourceRestoreBoundsDip.Left * mon.ScaleX),
                        (int)Math.Round(sourceRestoreBoundsDip.Top * mon.ScaleY),
                        wPx,
                        hPx,
                        anchorX,
                        anchorY);
                    TabDragWin32Helper.SetWindowBoundsPxNoActivate(srcHwnd, normalPx);
                }
                src.WindowState = WindowState.Maximized;
            }
            else if (!originalWindowRectPx.IsEmpty)
            {
                TabDragWin32Helper.SetWindowBoundsPxNoActivate(srcHwnd, originalWindowRectPx);
            }

            TabDragWin32Helper.BringWindowToFrontNoActivate(srcHwnd);
        }

        private static void RestoreCollapsedSourceContainer(MainWindow src, ExplorerTabItem tab, FrameworkElement container)
        {
            container.Opacity = 1.0;
            AnimateCollapseProgress(container, 0.0, durationMs: 0);
            src.ActivateTabForDragPreview(tab);
        }

        // ==================== Z-ORDER HIT-TESTING, PLACEHOLDER & EDGE SNAP ====================

        private IReadOnlyCollection<IntPtr> BuildOverlayExcludedHwnds(bool includeSourceWindow)
        {
            var list = new List<IntPtr>(3);
            if (includeSourceWindow && _session != null && _session.SourceHwnd != IntPtr.Zero)
            {
                list.Add(_session.SourceHwnd);
            }
            if (_previewWindow != null && _previewWindow.WindowHandle != IntPtr.Zero)
            {
                list.Add(_previewWindow.WindowHandle);
            }
            if (_edgeSnapWindow != null && _edgeSnapWindow.WindowHandle != IntPtr.Zero)
            {
                list.Add(_edgeSnapWindow.WindowHandle);
            }
            return list;
        }

        private MainWindow? FindMergeTargetWindow(DragSession s, PhysicalPoint cursorPx, bool excludeSourceWindow)
        {
            IReadOnlyCollection<IntPtr> excluded = BuildOverlayExcludedHwnds(includeSourceWindow: excludeSourceWindow);
            IntPtr topHwnd = TabDragWin32Helper.FindTopmostVisibleWindowAtPointPx(cursorPx.X, cursorPx.Y, excluded);

            MainWindow? candidate = FindManagedWindowByHwnd(topHwnd);
            if (candidate != null)
            {
                if (ReferenceEquals(candidate, s.SourceWindow))
                    return null;

                return candidate.IsPointInMergeDropZonePx(cursorPx, MergeDropZoneTopPadDip, MergeDropZoneBottomPadDip)
                    ? candidate
                    : null;
            }

            // Forgiving top-edge tolerance (+12 DIP above Row 0): ONLY when cursor is over desktop/empty space
            // (never penetrate a third-party app window positioned directly above a LeafTab window).
            if (!TabDragWin32Helper.IsDesktopOrEmptyWindow(topHwnd))
                return null;

            App? app = App.CurrentApp;
            if (app == null)
                return null;

            foreach (MainWindow w in app.ManagedWindows)
            {
                if (ReferenceEquals(w, s.SourceWindow) || !w.IsVisible || w.IsClosingOrClosed || w.WindowState == WindowState.Minimized)
                    continue;

                if (!w.IsPointInMergeDropZonePx(cursorPx, MergeDropZoneTopPadDip, MergeDropZoneBottomPadDip))
                    continue;

                IntPtr wHwnd = w.GetWindowHandle();
                if (wHwnd == IntPtr.Zero || !TabDragWin32Helper.TryGetWindowRectPx(wHwnd, out PhysicalRect wRect))
                    continue;

                if (cursorPx.Y < wRect.Top)
                {
                    IntPtr probeHwnd = TabDragWin32Helper.FindTopmostVisibleWindowAtPointPx(
                        cursorPx.X,
                        wRect.Top + 4,
                        excluded);
                    if (probeHwnd == wHwnd)
                        return w;
                }
            }

            return null;
        }

        private static MainWindow? FindManagedWindowByHwnd(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || App.CurrentApp == null)
                return null;

            foreach (MainWindow w in App.CurrentApp.ManagedWindows)
            {
                if (w.IsVisible && !w.IsClosingOrClosed && w.WindowState != WindowState.Minimized &&
                    w.GetWindowHandle() == hwnd)
                {
                    return w;
                }
            }
            return null;
        }

        private void UpdateMergeTarget(DragSession s, MainWindow targetWin, PhysicalPoint cursorPx)
        {
            if (s.MergeTargetWindow != null && !ReferenceEquals(s.MergeTargetWindow, targetWin))
            {
                s.MergeTargetWindow.ClearMergePlaceholder(animate: true);
                s.MergeTargetWindow = null;
                s.MergePlaceholderIndex = -1;
            }

            AdaptiveTabStripPanel? panel = targetWin.GetTabStripPanel();
            int insertIdx = targetWin.Tabs.Count;
            if (panel != null)
            {
                try
                {
                    double localX = panel.PointFromScreen(new Point(cursorPx.X, cursorPx.Y)).X;
                    int prevIdx = ReferenceEquals(s.MergeTargetWindow, targetWin) ? s.MergePlaceholderIndex : -1;
                    insertIdx = panel.ComputePlaceholderIndex(localX, prevIdx, ReorderHysteresisDip);
                }
                catch
                {
                    insertIdx = targetWin.Tabs.Count;
                }
            }

            bool isNewTarget = !ReferenceEquals(s.MergeTargetWindow, targetWin);
            int oldIdx = isNewTarget ? -1 : s.MergePlaceholderIndex;

            s.MergeTargetWindow = targetWin;
            s.MergePlaceholderIndex = insertIdx;

            if (isNewTarget || oldIdx != insertIdx)
            {
                targetWin.SetMergePlaceholder(s.Tab, insertIdx, previousIndex: oldIdx);
            }
        }

        private void ClearMergeTarget(DragSession s, bool animate)
        {
            if (s.MergeTargetWindow != null)
            {
                if (!s.MergeTargetWindow.IsClosingOrClosed)
                {
                    s.MergeTargetWindow.ClearMergePlaceholder(animate);
                }
                s.MergeTargetWindow = null;
                s.MergePlaceholderIndex = -1;
            }
        }

        private void UpdateEdgeSnap(DragSession s, PhysicalPoint cursorPx)
        {
            EdgeSnapResult snap = TabDragWin32Helper.DetectEdgeSnapZone(cursorPx.X, cursorPx.Y, EdgeSnapThresholdDip);
            s.CurrentEdgeSnap = snap;
            if (snap.Side != EdgeSnapSide.None && !snap.TargetWorkAreaHalfPx.IsEmpty)
            {
                EdgeSnapPreviewWindow snapWin = EnsureEdgeSnapWindow();
                snapWin.ShowSnap(snap.Side, snap.TargetWorkAreaHalfPx);
            }
            else
            {
                _edgeSnapWindow?.HideSnap();
            }
        }

        private void HideEdgeSnap(DragSession s)
        {
            s.CurrentEdgeSnap = default;
            _edgeSnapWindow?.HideSnap();
        }

        // ==================== EDGE AUTO-SCROLL & ANIMATION HELPERS ====================

        private void EdgeScrollTimer_Tick(object? sender, EventArgs e)
        {
            DragSession? s = _session;
            if (s == null || s.Phase != TabDragPhase.IntraStripReorder || s.SourceWindow.IsClosingOrClosed)
            {
                StopEdgeScroll();
                return;
            }

            ScrollViewer sv = s.SourceWindow.GetTabsScrollViewer();
            if (sv.ScrollableWidth <= 0.5)
                return;

            Point ptInScroll;
            try
            {
                ptInScroll = sv.PointFromScreen(new Point(s.LastCursorPx.X, s.LastCursorPx.Y));
            }
            catch
            {
                return;
            }

            double delta = 0.0;
            if (ptInScroll.X < EdgeScrollZoneDip && sv.HorizontalOffset > 0.0)
            {
                double ratio = Clamp((EdgeScrollZoneDip - ptInScroll.X) / EdgeScrollZoneDip, 0.1, 1.0);
                delta = -(4.0 + 14.0 * ratio);
            }
            else if (ptInScroll.X > sv.ViewportWidth - EdgeScrollZoneDip && sv.HorizontalOffset < sv.ScrollableWidth)
            {
                double ratio = Clamp((ptInScroll.X - (sv.ViewportWidth - EdgeScrollZoneDip)) / EdgeScrollZoneDip, 0.1, 1.0);
                delta = 4.0 + 14.0 * ratio;
            }

            if (Math.Abs(delta) > 0.01)
            {
                sv.ScrollToHorizontalOffset(Clamp(sv.HorizontalOffset + delta, 0.0, sv.ScrollableWidth));
                HandleIntraStripReorder(s, s.LastCursorPx);
            }
        }

        private void StopEdgeScroll()
        {
            if (_edgeScrollTimer.IsEnabled)
            {
                _edgeScrollTimer.Stop();
            }
        }

        internal static double ComputeClampedDragLeft(
            double panelLocalX,
            double grabOffsetInTabDip,
            int tabCount,
            double unitWidth,
            double earClearanceDip)
        {
            double minLeft = earClearanceDip;
            double maxLeft = Math.Max(minLeft, earClearanceDip + Math.Max(0, tabCount - 1) * unitWidth);
            return Clamp(panelLocalX - grabOffsetInTabDip, minLeft, maxLeft);
        }

        internal static int ComputeIntraStripTargetIndex(
            double dragVisualCenterX,
            int currentVisualIndex,
            int tabCount,
            double unitWidth,
            double earClearanceDip,
            double hysteresisDip)
        {
            if (tabCount <= 1 || unitWidth <= 0.1)
                return 0;

            double effectiveHyst = Math.Min(Math.Max(0.0, hysteresisDip), unitWidth * 0.2);
            int idx = Clamp(currentVisualIndex, 0, tabCount - 1);
            while (idx < tabCount - 1)
            {
                // Swap when the dragged tab's visual center crosses the boundary seam between slot idx and slot idx + 1
                // (50% overlap into the adjacent slot + hysteresis), so first and last slots are always reachable even when clamped!
                double rightBoundary = earClearanceDip + (idx + 1) * unitWidth;
                if (dragVisualCenterX > rightBoundary + effectiveHyst)
                    idx++;
                else
                    break;
            }
            while (idx > 0)
            {
                double leftBoundary = earClearanceDip + idx * unitWidth;
                if (dragVisualCenterX < leftBoundary - effectiveHyst)
                    idx--;
                else
                    break;
            }
            return idx;
        }

        private static void UpdateIntraStripSiblingOffsets(
            MainWindow win,
            int originIndex,
            int currentVisualIndex,
            double unitWidth,
            bool animate)
        {
            for (int i = 0; i < win.Tabs.Count; i++)
            {
                if (i == originIndex)
                    continue;

                FrameworkElement? container = win.GetTabContainerAt(i);
                if (container == null)
                    continue;

                double targetX = 0.0;
                if (originIndex < currentVisualIndex && i > originIndex && i <= currentVisualIndex)
                {
                    targetX = -unitWidth;
                }
                else if (originIndex > currentVisualIndex && i >= currentVisualIndex && i < originIndex)
                {
                    targetX = unitWidth;
                }

                AnimateTranslateX(container, targetX, animate ? 160 : 0);
            }
        }

        private static void AnimateAllTabsBackToOrigin(MainWindow win, bool animate, int durationMs = 160)
        {
            for (int i = 0; i < win.Tabs.Count; i++)
            {
                FrameworkElement? container = win.GetTabContainerAt(i);
                if (container == null)
                    continue;

                AnimateTranslateX(container, 0.0, animate ? durationMs : 0);
                TranslateTransform tx = EnsureTranslateTransform(container);
                if (animate && Math.Abs(tx.Y) > 0.01)
                {
                    var ay = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = s_cubicOutEase };
                    tx.BeginAnimation(TranslateTransform.YProperty, ay);
                }
                else
                {
                    tx.BeginAnimation(TranslateTransform.YProperty, null);
                    tx.Y = 0.0;
                }
            }
        }

        internal static void ResetTabVisualTransformsImmediate(MainWindow win)
        {
            for (int i = 0; i < win.Tabs.Count; i++)
            {
                FrameworkElement? container = win.GetTabContainerAt(i);
                if (container == null)
                    continue;

                AdaptiveTabStripPanel.SetIsDraggingTab(container, false);
                container.BeginAnimation(AdaptiveTabStripPanel.DragCollapseProgressProperty, null);
                AdaptiveTabStripPanel.SetDragCollapseProgress(container, 0.0);
                container.Opacity = 1.0;
                if (container.RenderTransform is TranslateTransform tx)
                {
                    tx.BeginAnimation(TranslateTransform.XProperty, null);
                    tx.BeginAnimation(TranslateTransform.YProperty, null);
                    tx.X = 0.0;
                    tx.Y = 0.0;
                }
            }
        }

        internal static TranslateTransform EnsureTranslateTransform(UIElement element)
        {
            if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
                return existing;

            var tx = new TranslateTransform();
            element.RenderTransform = tx;
            return tx;
        }

        internal static void AnimateTranslateX(UIElement element, double toX, int durationMs)
        {
            TranslateTransform tx = EnsureTranslateTransform(element);
            if (durationMs <= 0)
            {
                tx.BeginAnimation(TranslateTransform.XProperty, null);
                tx.X = toX;
                return;
            }

            var anim = new DoubleAnimation(toX, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = s_cubicOutEase
            };
            tx.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        internal static void AnimateCollapseProgress(DependencyObject container, double toValue, int durationMs)
        {
            if (container is UIElement ui)
            {
                if (durationMs <= 0)
                {
                    ui.BeginAnimation(AdaptiveTabStripPanel.DragCollapseProgressProperty, null);
                    AdaptiveTabStripPanel.SetDragCollapseProgress(ui, toValue);
                    return;
                }

                var anim = new DoubleAnimation(toValue, TimeSpan.FromMilliseconds(durationMs))
                {
                    EasingFunction = s_cubicOutEase
                };
                ui.BeginAnimation(AdaptiveTabStripPanel.DragCollapseProgressProperty, anim);
            }
        }

        // ==================== WIN32 MESSAGE HOOK FOR ESC / RIGHT-CLICK CANCEL ====================

        private void AttachMessageHook()
        {
            if (_isMessageHookAttached)
                return;
            ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;
            _isMessageHookAttached = true;
        }

        private void DetachMessageHook()
        {
            if (!_isMessageHookAttached)
                return;
            ComponentDispatcher.ThreadPreprocessMessage -= OnThreadPreprocessMessage;
            _isMessageHookAttached = false;
        }

        private void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            if (handled || _session == null)
                return;

            int vk = (int)(msg.wParam.ToInt64() & 0xFFFF);
            if ((msg.message == (int)NativeMethods.WM_KEYDOWN || msg.message == (int)NativeMethods.WM_SYSKEYDOWN) &&
                vk == VkEscape)
            {
                handled = true;
                CancelActiveDrag(animateFlyBack: true);
                return;
            }

            if (msg.message == (int)NativeMethods.WM_RBUTTONDOWN ||
                msg.message == (int)WmNcRButtonDown)
            {
                handled = true;
                SuppressContextMenuBriefly();
                CancelActiveDrag(animateFlyBack: true);
                return;
            }

            if (msg.message == (int)NativeMethods.WM_RBUTTONUP ||
                msg.message == (int)WmNcRButtonUp ||
                msg.message == (int)WmContextMenu)
            {
                handled = true;
                SuppressContextMenuBriefly();
                CancelActiveDrag(animateFlyBack: true);
            }
        }

        private TabDragPreviewWindow EnsurePreviewWindow()
        {
            if (_previewWindow == null)
            {
                _previewWindow = new TabDragPreviewWindow();
            }
            return _previewWindow;
        }

        private EdgeSnapPreviewWindow EnsureEdgeSnapWindow()
        {
            if (_edgeSnapWindow == null)
            {
                _edgeSnapWindow = new EdgeSnapPreviewWindow();
            }
            return _edgeSnapWindow;
        }

        private static void ReleaseCaptureSafe(FrameworkElement? fe)
        {
            if (fe != null && fe.IsMouseCaptured)
            {
                fe.ReleaseMouseCapture();
            }
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
