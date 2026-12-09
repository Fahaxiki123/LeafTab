using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;

namespace LeafTab.Views
{
    public partial class MainWindow
    {
        private AdaptiveTabStripPanel? _cachedTabStripPanel;
        private int _placeholderAnimGeneration;
        private bool _suppressPlacementSaveOnClose;

        internal IntPtr GetWindowHandle() => new WindowInteropHelper(this).Handle;

        internal FrameworkElement GetTabTitleBarSurface() => TabTitleBarSurface;

        internal ScrollViewer GetTabsScrollViewer() => TabsScrollViewer;

        internal void SetSuppressPlacementSaveOnClose(bool suppress) => _suppressPlacementSaveOnClose = suppress;

        internal void NotifyPlacementChangedAfterDrag() => ScheduleSessionSave();

        internal FrameworkElement? GetTabContainer(ExplorerTabItem tab) =>
            TabsItemsControl.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;

        internal FrameworkElement? GetTabContainerAt(int index) =>
            index >= 0 && index < _tabs.Count
                ? TabsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement
                : null;

        internal AdaptiveTabStripPanel? GetTabStripPanel()
        {
            if (_cachedTabStripPanel != null && PresentationSource.FromVisual(_cachedTabStripPanel) != null)
                return _cachedTabStripPanel;

            TabsItemsControl.ApplyTemplate();
            AdaptiveTabStripPanel? found = FindVisualDescendant<AdaptiveTabStripPanel>(TabsItemsControl);
            if (found != null && !ReferenceEquals(_cachedTabStripPanel, found))
            {
                if (_cachedTabStripPanel != null)
                {
                    _cachedTabStripPanel.LayoutSlotsUpdated -= TabStripPanel_LayoutSlotsUpdated;
                }
                _cachedTabStripPanel = found;
                _cachedTabStripPanel.LayoutSlotsUpdated += TabStripPanel_LayoutSlotsUpdated;
            }
            return _cachedTabStripPanel;
        }

        internal int GetChromeTopHeightPx()
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double topDip = TabStripHeightDip + NavBarHeightDip + CommandBarHeightDip
                            + (_showBookmarkBar ? BookmarkBarHeightDip : 0.0)
                            + RootFrameBorder.Padding.Top;
            return Math.Max(0, (int)Math.Ceiling(topDip * dpi.DpiScaleY));
        }

        internal PhysicalRect GetTabStripScreenRectPx()
        {
            try
            {
                Point tl = TabTitleBarSurface.PointToScreen(new Point(0, 0));
                Point br = TabTitleBarSurface.PointToScreen(new Point(TabTitleBarSurface.ActualWidth, TabTitleBarSurface.ActualHeight));
                return new PhysicalRect(
                    (int)Math.Floor(tl.X),
                    (int)Math.Floor(tl.Y),
                    (int)Math.Ceiling(br.X),
                    (int)Math.Ceiling(br.Y));
            }
            catch
            {
                return default;
            }
        }

        internal PhysicalRect GetTabContainerScreenRectPx(FrameworkElement container)
        {
            try
            {
                Point tl = container.PointToScreen(new Point(0, 0));
                Point br = container.PointToScreen(new Point(Math.Max(1.0, container.ActualWidth), Math.Max(1.0, container.ActualHeight)));
                return new PhysicalRect(
                    (int)Math.Floor(tl.X),
                    (int)Math.Floor(tl.Y),
                    (int)Math.Ceiling(br.X),
                    (int)Math.Ceiling(br.Y));
            }
            catch
            {
                return GetTabStripScreenRectPx();
            }
        }

        internal bool IsPointInReattachBandPx(PhysicalPoint cursorPx, double verticalBandDip)
        {
            if (!IsVisible || _isClosingWindow || WindowState == WindowState.Minimized)
                return false;

            PhysicalRect row0Px = GetTabStripScreenRectPx();
            if (row0Px.IsEmpty)
                return false;

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int padY = (int)Math.Ceiling(verticalBandDip * dpi.DpiScaleY);
            int leftExcludePx = (int)Math.Floor(28.0 * dpi.DpiScaleX);
            int rightExcludePx = (int)Math.Floor(112.0 * dpi.DpiScaleX);

            int minX = row0Px.Left + leftExcludePx;
            int maxX = Math.Max(minX, row0Px.Right - rightExcludePx);
            return cursorPx.X >= minX && cursorPx.X <= maxX &&
                   cursorPx.Y >= row0Px.Top - padY && cursorPx.Y <= row0Px.Bottom + padY;
        }

        internal bool IsPointInMergeDropZonePx(PhysicalPoint cursorPx, double topPadDip, double bottomPadDip)
        {
            if (!IsVisible || _isClosingWindow || WindowState == WindowState.Minimized)
                return false;

            PhysicalRect row0Px = GetTabStripScreenRectPx();
            if (row0Px.IsEmpty)
                return false;

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int leftExcludePx = (int)Math.Floor(36.0 * dpi.DpiScaleX);
            int rightExcludePx = (int)Math.Ceiling(124.0 * dpi.DpiScaleX);
            int topPadPx = (int)Math.Ceiling(topPadDip * dpi.DpiScaleY);
            int bottomPadPx = (int)Math.Ceiling(bottomPadDip * dpi.DpiScaleY);

            int minX = row0Px.Left + leftExcludePx;
            int maxX = Math.Max(minX, row0Px.Right - rightExcludePx);
            if (MinimizeButton.ActualWidth > 0.0)
            {
                try
                {
                    int minBtnLeftPx = (int)Math.Floor(MinimizeButton.PointToScreen(new Point(0, 0)).X);
                    if (minBtnLeftPx > minX && minBtnLeftPx <= row0Px.Right)
                    {
                        maxX = Math.Min(maxX, minBtnLeftPx - 2);
                    }
                }
                catch
                {
                }
            }
            return cursorPx.X >= minX && cursorPx.X <= maxX &&
                   cursorPx.Y >= row0Px.Top - topPadPx && cursorPx.Y <= row0Px.Bottom + bottomPadPx;
        }

        internal void ActivateTabForDragPreview(ExplorerTabItem tab)
        {
            if (_isClosingWindow || !_tabs.Contains(tab) || ReferenceEquals(_selectedTab, tab))
                return;

            if (!BrowserStackGrid.Children.Contains(tab.BrowserHost))
            {
                BrowserStackGrid.Children.Add(tab.BrowserHost);
            }

            _selectedTab?.BrowserHost.CancelPendingWpfEditorFocus();
            _selectedTab = tab;
            RefreshShellViewRegistration();

            foreach (ExplorerTabItem item in _tabs)
            {
                bool active = ReferenceEquals(item, tab);
                item.IsSelected = active;
                item.BrowserHost.Visibility = active ? Visibility.Visible : Visibility.Hidden;

                if (item.BrowserHost.Handle != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(
                        item.BrowserHost.Handle,
                        active ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);

                    if (active)
                    {
                        item.BrowserHost.SyncBrowserRect();
                    }
                }
            }

            ExitAddressEditMode();
            SyncChromeWithSelectedTab(computeBytes: false);
            SetSearchBoxTextSilently(tab.SearchQuery);
        }

        internal void CommitTabReorder(int fromIndex, int toIndex)
        {
            if (_isClosingWindow || fromIndex < 0 || fromIndex >= _tabs.Count || toIndex < 0 || toIndex >= _tabs.Count || fromIndex == toIndex)
                return;

            _tabs.Move(fromIndex, toIndex);
            EnsureActiveTabVisible();
            ScheduleSessionSave();
        }

        internal bool MoveSelectedTabByOffset(int delta)
        {
            if (_isClosingWindow || _selectedTab == null || _tabs.Count <= 1 || delta == 0 ||
                TabDragCoordinator.Shared.IsDragActive)
                return false;

            TabDragCoordinator.Shared.FlushPendingSettleImmediate();

            int oldIdx = _tabs.IndexOf(_selectedTab);
            if (oldIdx < 0)
                return false;

            int newIdx = Math.Max(0, Math.Min(_tabs.Count - 1, oldIdx + delta));
            if (newIdx == oldIdx)
                return false;

            AdaptiveTabStripPanel? panel = GetTabStripPanel();
            bool animate = TabDragWin32Helper.AreClientAreaAnimationsEnabled() && panel != null;
            double unitWidth = panel?.CurrentSlotUnitWidth ?? 0.0;

            ExplorerTabItem movedTab = _selectedTab;
            ExplorerTabItem swappedNeighbor = _tabs[newIdx];

            _tabs.Move(oldIdx, newIdx);
            EnsureActiveTabVisible();
            ScheduleSessionSave();

            if (animate && unitWidth > 1.0)
            {
                TabsItemsControl.UpdateLayout();
                double dir = newIdx > oldIdx ? -unitWidth : unitWidth;
                FrameworkElement? movedEl = GetTabContainer(movedTab);
                FrameworkElement? neighborEl = GetTabContainer(swappedNeighbor);

                if (movedEl != null)
                {
                    TranslateTransform tx = TabDragCoordinator.EnsureTranslateTransform(movedEl);
                    tx.BeginAnimation(TranslateTransform.XProperty, null);
                    tx.X = dir;
                    TabDragCoordinator.AnimateTranslateX(movedEl, 0.0, 160);
                }
                if (neighborEl != null)
                {
                    TranslateTransform tx = TabDragCoordinator.EnsureTranslateTransform(neighborEl);
                    tx.BeginAnimation(TranslateTransform.XProperty, null);
                    tx.X = -dir;
                    TabDragCoordinator.AnimateTranslateX(neighborEl, 0.0, 160);
                }
            }

            return true;
        }

        // ==================== TARGET WINDOW PURE-LAYOUT PLACEHOLDER & GHOST ====================

        internal void SetMergePlaceholder(ExplorerTabItem incomingTab, int insertIndex, int previousIndex)
        {
            AdaptiveTabStripPanel? panel = GetTabStripPanel();
            if (panel == null)
                return;

            _placeholderAnimGeneration++;
            bool animate = TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            TabMergeGhostIcon.Source = incomingTab.Icon;
            TabMergeGhostIcon.Visibility = incomingTab.Icon != null ? Visibility.Visible : Visibility.Collapsed;
            TabMergeGhostTitle.Text = incomingTab.Title;
            TabMergeGhostPlaceholder.Visibility = Visibility.Visible;

            // FLIP-animate tabs that trade sides when sliding placeholder across an already-open gap.
            double oldUnitWidth = panel.CurrentSlotUnitWidth;
            int clampedNew = Math.Max(0, Math.Min(_tabs.Count, insertIndex));
            bool isSlideWithinSameStrip = previousIndex >= 0 && previousIndex != clampedNew && animate && oldUnitWidth > 1.0;

            panel.PlaceholderIndex = clampedNew;

            if (isSlideWithinSameStrip)
            {
                int minSwap = Math.Min(previousIndex, clampedNew);
                int maxSwap = Math.Max(previousIndex, clampedNew);
                double flipOffset = clampedNew > previousIndex ? oldUnitWidth : -oldUnitWidth;

                for (int i = minSwap; i < maxSwap && i < _tabs.Count; i++)
                {
                    FrameworkElement? container = GetTabContainerAt(i);
                    if (container != null)
                    {
                        TranslateTransform tx = TabDragCoordinator.EnsureTranslateTransform(container);
                        tx.BeginAnimation(TranslateTransform.XProperty, null);
                        tx.X = flipOffset;
                        TabDragCoordinator.AnimateTranslateX(container, 0.0, 160);
                    }
                }
            }

            if (animate)
            {
                if (panel.PlaceholderProgress < 0.99)
                {
                    var expandAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(165))
                    {
                        EasingFunction = s_cubicOutEase
                    };
                    panel.BeginAnimation(AdaptiveTabStripPanel.PlaceholderProgressProperty, expandAnim);
                }
                var hlAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(130))
                {
                    EasingFunction = s_cubicOutEase
                };
                TabBarDropHighlightBorder.BeginAnimation(OpacityProperty, hlAnim);
            }
            else
            {
                panel.BeginAnimation(AdaptiveTabStripPanel.PlaceholderProgressProperty, null);
                panel.PlaceholderProgress = 1.0;
                TabBarDropHighlightBorder.BeginAnimation(OpacityProperty, null);
                TabBarDropHighlightBorder.Opacity = 1.0;
            }

            SyncGhostOverlayToPanel(panel);
        }

        internal void ClearMergePlaceholder(bool animate)
        {
            AdaptiveTabStripPanel? panel = GetTabStripPanel();
            int gen = ++_placeholderAnimGeneration;
            bool runAnim = animate && TabDragWin32Helper.AreClientAreaAnimationsEnabled() && panel != null && panel.PlaceholderIndex >= 0;

            if (!runAnim)
            {
                if (panel != null)
                {
                    panel.BeginAnimation(AdaptiveTabStripPanel.PlaceholderProgressProperty, null);
                    panel.PlaceholderProgress = 0.0;
                    panel.PlaceholderIndex = -1;
                }
                TabMergeGhostPlaceholder.Visibility = Visibility.Collapsed;
                TabBarDropHighlightBorder.BeginAnimation(OpacityProperty, null);
                TabBarDropHighlightBorder.Opacity = 0.0;
                return;
            }

            var fadeHl = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = s_cubicOutEase
            };
            TabBarDropHighlightBorder.BeginAnimation(OpacityProperty, fadeHl);

            var collapseAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = s_cubicOutEase
            };
            collapseAnim.Completed += (_, _) =>
            {
                if (_placeholderAnimGeneration != gen)
                    return;

                panel!.BeginAnimation(AdaptiveTabStripPanel.PlaceholderProgressProperty, null);
                panel.PlaceholderProgress = 0.0;
                panel.PlaceholderIndex = -1;
                TabMergeGhostPlaceholder.Visibility = Visibility.Collapsed;
            };
            panel!.BeginAnimation(AdaptiveTabStripPanel.PlaceholderProgressProperty, collapseAnim);
        }

        private void TabStripPanel_LayoutSlotsUpdated(object? sender, EventArgs e)
        {
            if (sender is AdaptiveTabStripPanel panel)
            {
                SyncGhostOverlayToPanel(panel);
            }
        }

        private void SyncGhostOverlayToPanel(AdaptiveTabStripPanel panel)
        {
            Rect pr = panel.PlaceholderRect;
            if (panel.PlaceholderIndex < 0 || pr.IsEmpty || pr.Width <= 2.0)
            {
                TabMergeGhostPlaceholder.Visibility = Visibility.Collapsed;
                return;
            }

            TabMergeGhostPlaceholder.Visibility = Visibility.Visible;
            TabMergeGhostPlaceholder.Width = Math.Max(0.0, pr.Width - 2.0);
            Canvas.SetLeft(TabMergeGhostPlaceholder, pr.Left + 1.0);
            TabMergeGhostPlaceholder.Opacity = Math.Min(1.0, Math.Max(0.0, panel.PlaceholderProgress * 1.25));
        }

        // ==================== CROSS-WINDOW SPLIT & MERGE TRANSFER ACTIONS ====================

        internal Task<MainWindow?> MoveTabToNewWindowAtBoundsPxAsync(ExplorerTabItem tab, PhysicalRect targetBoundsPx)
        {
            App? app = App.CurrentApp;
            if (app == null)
                return Task.FromResult<MainWindow?>(null);

            return TransferTabAsync(
                tab,
                (pidl, snapshot) => app.OpenTabInIndependentWindowAsync(
                    pidl,
                    snapshot,
                    cascadeFrom: null,
                    screenTopLeftDip: null,
                    explicitWindowBoundsPx: targetBoundsPx,
                    preferredWindowSizeDip: null),
                closeNewWindowOnFailure: true,
                allowSingleTabTransfer: false);
        }

        internal Task<MainWindow?> MergeTabIntoWindowAsync(
            ExplorerTabItem tab,
            MainWindow targetWindow,
            int insertIndex,
            bool allowSingleTabTransfer)
        {
            if (targetWindow == null || ReferenceEquals(targetWindow, this) || targetWindow.IsClosingOrClosed)
                return Task.FromResult<MainWindow?>(null);

            return TransferTabAsync(
                tab,
                (pidl, snapshot) =>
                {
                    targetWindow.ClearMergePlaceholder(animate: false);
                    int clampedIdx = Math.Max(0, Math.Min(insertIndex, targetWindow.Tabs.Count));
                    ExplorerTabItem moved = targetWindow.AddNewTabCore(
                        pidl,
                        activate: true,
                        animateOpen: false,
                        deferHostMount: false,
                        insertIndex: clampedIdx);
                    moved.RestoreHistoryFromSnapshot(snapshot);
                    targetWindow.UpdateNavigationButtonsState();
                    targetWindow.BringWindowToFront();
                    return Task.FromResult((targetWindow, moved));
                },
                closeNewWindowOnFailure: true,
                allowSingleTabTransfer: allowSingleTabTransfer);
        }

        internal async Task<int> MergeAllOtherWindowsIntoThisAsync()
        {
            App? app = App.CurrentApp;
            if (app == null || _isClosingWindow)
                return 0;

            var otherWindows = new List<MainWindow>();
            foreach (MainWindow w in app.ManagedWindows)
            {
                if (!ReferenceEquals(w, this) && w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0)
                {
                    otherWindows.Add(w);
                }
            }

            int mergedCount = 0;
            foreach (MainWindow src in otherWindows)
            {
                if (_isClosingWindow)
                    break;

                ExplorerTabItem[] tabsSnapshot = new ExplorerTabItem[src.Tabs.Count];
                src.Tabs.CopyTo(tabsSnapshot, 0);

                foreach (ExplorerTabItem t in tabsSnapshot)
                {
                    if (_isClosingWindow || src.IsClosingOrClosed || !src.Tabs.Contains(t))
                        continue;

                    MainWindow? res = await src.MergeTabIntoWindowAsync(
                        t,
                        this,
                        insertIndex: _tabs.Count,
                        allowSingleTabTransfer: true);

                    if (res != null)
                    {
                        mergedCount++;
                    }
                }
            }

            if (mergedCount > 0 && !_isClosingWindow)
            {
                BringWindowToFront();
                SetTransientStatus($"已合并 {mergedCount} 个标签页到此窗口");
            }

            return mergedCount;
        }
    }
}
