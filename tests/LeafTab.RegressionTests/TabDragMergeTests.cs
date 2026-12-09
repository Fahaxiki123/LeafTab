using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Views;

namespace LeafTab.RegressionTests
{
    internal static partial class Program
    {
        private static void RunTabDragMergeTests()
        {
            Test("AdaptiveTabStripPanel opens layout-only placeholder slots and collapses dragged tabs without mutating children", () =>
            {
                var panel = new AdaptiveTabStripPanel { MaxTabWidth = 192.0, MinTabWidth = 72.0 };
                var c0 = new Border { Height = 40 };
                var c1 = new Border { Height = 40 };
                var c2 = new Border { Height = 40 };
                panel.Children.Add(c0);
                panel.Children.Add(c1);
                panel.Children.Add(c2);

                int layoutEvents = 0;
                panel.LayoutSlotsUpdated += (_, _) => layoutEvents++;

                void DoLayout(double w)
                {
                    panel.Measure(new Size(w, 40));
                    panel.Arrange(new Rect(0, 0, w, 40));
                }

                DoLayout(600);
                Check(layoutEvents > 0, "LayoutSlotsUpdated did not fire.");
                Check(panel.PlaceholderRect.IsEmpty);
                Check(Math.Abs(panel.GetSlotRect(0).Left - AdaptiveTabStripPanel.EarClearanceDip) < 0.1);
                Check(panel.GetSlotRect(1).Left > panel.GetSlotRect(0).Right - 0.1);

                // Pure-layout placeholder between child 0 and child 1 (never inserts a dummy child!)
                panel.PlaceholderIndex = 1;
                panel.PlaceholderProgress = 0.5;
                DoLayout(600);
                double halfW = panel.PlaceholderRect.Width;
                Check(panel.Children.Count == 3 && halfW > 20.0);

                panel.PlaceholderProgress = 1.0;
                DoLayout(600);
                Rect ph = panel.PlaceholderRect;
                Check(panel.Children.Count == 3 && ph.Width > halfW);
                Check(Math.Abs(ph.Left - panel.GetSlotRect(0).Right) < 0.5, "Placeholder should sit flush after child 0.");
                Check(Math.Abs(panel.GetSlotRect(1).Left - ph.Right) < 0.5, "Child 1 should shift right past placeholder.");

                // Hysteresis inside an already-open placeholder slot: cursor in right half of slot 1 must NOT jump early to slot 2!
                double insideRightHalfX = ph.Left + ph.Width * 0.80;
                int stableIdx = panel.ComputePlaceholderIndex(insideRightHalfX, previousPlaceholderIndex: 1, hysteresisDip: 4.0);
                Check(stableIdx == 1, $"Expected placeholder to stay at 1 inside slot right half, got {stableIdx}.");

                // Crossing past child 1's visual midpoint + hysteresis advances to slot 2
                double pastChild1MidX = panel.GetSlotRect(1).Left + panel.GetSlotRect(1).Width * 0.5 + 8.0;
                int nextIdx = panel.ComputePlaceholderIndex(pastChild1MidX, previousPlaceholderIndex: 1, hysteresisDip: 4.0);
                Check(nextIdx == 2, $"Expected placeholder to advance to 2, got {nextIdx}.");

                // Collapse child 1 completely to 0 DIP width for pre-split tear-off
                panel.PlaceholderIndex = -1;
                panel.PlaceholderProgress = 0.0;
                AdaptiveTabStripPanel.SetDragCollapseProgress(c1, 1.0);
                DoLayout(600);
                Check(panel.GetSlotRect(1).Width < 0.1, "Collapsed child must occupy 0 DIP width.");
                Check(Math.Abs(panel.GetSlotRect(2).Left - panel.GetSlotRect(0).Right) < 0.5, "Child 2 should slide flush to child 0.");
            });

            Test("Intra-strip reorder reaches slot 0 and last slot under clamped drag coordinates with seam hysteresis", () =>
            {
                const double unit = 192.0;
                const double ear = AdaptiveTabStripPanel.EarClearanceDip;
                const double hyst = TabDragCoordinator.ReorderHysteresisDip;
                const double grab = unit * 0.5;

                int SimulateClampedMove(double cursorX, int currentIdx, int count)
                {
                    double clampedLeft = TabDragCoordinator.ComputeClampedDragLeft(cursorX, grab, count, unit, ear);
                    double center = clampedLeft + unit * 0.5;
                    return TabDragCoordinator.ComputeIntraStripTargetIndex(center, currentIdx, count, unit, ear, hyst);
                }

                // 2-tab strip (the exact scenario from user screen recording!): seam 0|1 is ear + 192 = 201
                Check(SimulateClampedMove(203.0, currentIdx: 0, count: 2) == 0, "Within +4 DIP hysteresis of seam 0|1 should stay at 0.");
                Check(SimulateClampedMove(206.0, currentIdx: 0, count: 2) == 1, "Dragging tab 0 right past seam + hysteresis must reach slot 1.");
                Check(SimulateClampedMove(999.0, currentIdx: 0, count: 2) == 1, "Clamped far-right drag of tab 0 must reach last slot 1.");
                Check(SimulateClampedMove(199.0, currentIdx: 1, count: 2) == 1, "Within -4 DIP hysteresis of seam 0|1 should stay at 1.");
                Check(SimulateClampedMove(196.0, currentIdx: 1, count: 2) == 0, "Dragging tab 1 left past seam - hysteresis must replace slot 0.");
                Check(SimulateClampedMove(-500.0, currentIdx: 1, count: 2) == 0, "Clamped far-left drag of tab 1 must reach slot 0.");

                // 3-tab strip: seams at 201 and 393; test bidirectional 0 -> 1 -> 2 and 2 -> 1 -> 0 under real clamping!
                int idx = 0;
                idx = SimulateClampedMove(206.0, idx, count: 3);
                Check(idx == 1, $"Expected 0 -> 1, got {idx}.");
                idx = SimulateClampedMove(398.0, idx, count: 3);
                Check(idx == 2, $"Expected 1 -> 2, got {idx}.");
                idx = SimulateClampedMove(999.0, idx, count: 3);
                Check(idx == 2, $"Expected clamped max = 2, got {idx}.");
                idx = SimulateClampedMove(388.0, idx, count: 3);
                Check(idx == 1, $"Expected 2 -> 1, got {idx}.");
                idx = SimulateClampedMove(196.0, idx, count: 3);
                Check(idx == 0, $"Expected 1 -> 0 (replacing first tab), got {idx}.");
                idx = SimulateClampedMove(-500.0, idx, count: 3);
                Check(idx == 0, $"Expected clamped min = 0, got {idx}.");

                // Compressed MinTabWidth (72 DIP) must also reach slot 0 and last slot cleanly
                const double minUnit = 72.0;
                double left0 = TabDragCoordinator.ComputeClampedDragLeft(-200.0, 36.0, 10, minUnit, ear);
                Check(TabDragCoordinator.ComputeIntraStripTargetIndex(left0 + minUnit * 0.5, 9, 10, minUnit, ear, hyst) == 0);
                double right9 = TabDragCoordinator.ComputeClampedDragLeft(4000.0, 36.0, 10, minUnit, ear);
                Check(TabDragCoordinator.ComputeIntraStripTargetIndex(right9 + minUnit * 0.5, 0, 10, minUnit, ear, hyst) == 9);

                // Verify MainWindow CommitTabReorder updates Tabs collection bidirectionally for slot 0 <-> end
                WithReviewWindow(win =>
                {
                    IntPtr p0 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("slot0-a"));
                    IntPtr p1 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("slot0-b"));
                    IntPtr p2 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("slot0-c"));
                    try
                    {
                        ExplorerTabItem t0 = win.AddNewTab(p0, activate: true, animateOpen: false);
                        ExplorerTabItem t1 = win.AddNewTab(p1, activate: false, animateOpen: false);
                        ExplorerTabItem t2 = win.AddNewTab(p2, activate: false, animateOpen: false);
                        win.CommitTabReorder(0, 2);
                        Check(win.Tabs.SequenceEqual(new[] { t1, t2, t0 }), "CommitTabReorder(0, 2) failed.");
                        win.CommitTabReorder(2, 0);
                        Check(win.Tabs.SequenceEqual(new[] { t0, t1, t2 }), "CommitTabReorder(2, 0) failed.");
                        win.CommitTabReorder(1, 0);
                        Check(win.Tabs.SequenceEqual(new[] { t1, t0, t2 }), "CommitTabReorder(1, 0) failed.");
                    }
                    finally
                    {
                        PidlManager.Free(ref p0);
                        PidlManager.Free(ref p1);
                        PidlManager.Free(ref p2);
                    }
                });
            });

            Test("Win32 edge-snap detection bisects monitor work area cleanly and clamps window rects", () =>
            {
                MonitorMetrics mon = TabDragWin32Helper.GetMonitorMetricsAtPoint(100, 100);
                PhysicalRect work = mon.WorkAreaPx;
                Check(!work.IsEmpty && mon.DpiX >= 96 && mon.DpiY >= 96);

                int midY = work.Top + work.Height / 2;
                EdgeSnapResult leftSnap = TabDragWin32Helper.DetectEdgeSnapZone(work.Left + 2, midY, edgeThresholdDip: 14.0);
                EdgeSnapResult rightSnap = TabDragWin32Helper.DetectEdgeSnapZone(work.Right - 2, midY, edgeThresholdDip: 14.0);
                EdgeSnapResult centerSnap = TabDragWin32Helper.DetectEdgeSnapZone(work.Left + work.Width / 2, midY, edgeThresholdDip: 14.0);

                Check(leftSnap.Side == EdgeSnapSide.Left && leftSnap.TargetWorkAreaHalfPx.Left == work.Left);
                Check(rightSnap.Side == EdgeSnapSide.Right && rightSnap.TargetWorkAreaHalfPx.Right == work.Right);
                Check(leftSnap.TargetWorkAreaHalfPx.Right == rightSnap.TargetWorkAreaHalfPx.Left,
                    "Left and right half-screen snap rects must meet cleanly with zero gap.");
                Check(centerSnap.Side == EdgeSnapSide.None);

                PhysicalRect clamped = TabDragWin32Helper.ClampWindowRectToMonitorWorkAreaPx(
                    work.Left - 500, work.Top - 300, work.Width + 400, work.Height + 400, work.Left + 50, midY);
                Check(clamped.Left >= work.Left && clamped.Top >= work.Top &&
                      clamped.Right <= work.Right && clamped.Bottom <= work.Bottom,
                    "Clamped rect exceeded monitor work area.");
            });

            Test("Keyboard tab reorder moves active tab within bounds and commits order", () => WithReviewWindow(win =>
            {
                IntPtr pA = PidlManager.TryParseLocalOrShellFast(MakeDirectory("reorder-a"));
                IntPtr pB = PidlManager.TryParseLocalOrShellFast(MakeDirectory("reorder-b"));
                IntPtr pC = PidlManager.TryParseLocalOrShellFast(MakeDirectory("reorder-c"));
                try
                {
                    ExplorerTabItem a = win.AddNewTab(pA, activate: true, animateOpen: false);
                    ExplorerTabItem b = win.AddNewTab(pB, activate: false, animateOpen: false);
                    ExplorerTabItem c = win.AddNewTab(pC, activate: false, animateOpen: false);

                    Check(!win.MoveSelectedTabByOffset(-1), "Moving leftmost tab further left should be a no-op.");
                    Check(win.MoveSelectedTabByOffset(+1));
                    Check(win.Tabs.SequenceEqual(new[] { b, a, c }));
                    Check(win.MoveSelectedTabByOffset(+1));
                    Check(win.Tabs.SequenceEqual(new[] { b, c, a }));
                    Check(!win.MoveSelectedTabByOffset(+1), "Moving rightmost tab further right should be a no-op.");
                    Check(win.MoveSelectedTabByOffset(-1));
                    Check(win.Tabs.SequenceEqual(new[] { b, a, c }));
                }
                finally
                {
                    PidlManager.Free(ref pA);
                    PidlManager.Free(ref pB);
                    PidlManager.Free(ref pC);
                }
            }));

            Test("Target placeholder leaves Tabs collection clean and right-click suppression flag engages", () => WithReviewWindow(win =>
            {
                IntPtr pA = PidlManager.TryParseLocalOrShellFast(MakeDirectory("ph-a"));
                IntPtr pB = PidlManager.TryParseLocalOrShellFast(MakeDirectory("ph-b"));
                try
                {
                    ExplorerTabItem existing = win.AddNewTab(pA, activate: true, animateOpen: false);
                    using var incoming = new ExplorerTabItem(pB);

                    var tabsControl = (ItemsControl)win.FindName("TabsItemsControl");
                    tabsControl.ApplyTemplate();
                    tabsControl.Measure(new Size(600, 40));
                    tabsControl.Arrange(new Rect(0, 0, 600, 40));
                    tabsControl.UpdateLayout();

                    AdaptiveTabStripPanel? panel = win.GetTabStripPanel();
                    Check(panel != null, "Expected AdaptiveTabStripPanel to materialize after template & layout.");
                    win.SetMergePlaceholder(incoming, insertIndex: 0, previousIndex: -1);
                    Check(win.Tabs.Count == 1 && ReferenceEquals(win.Tabs[0], existing),
                        "Merge placeholder must never insert a dummy ExplorerTabItem into Tabs.");
                    Check(panel!.PlaceholderIndex == 0);
                    Check(((TextBlock)win.FindName("TabMergeGhostTitle")).Text == incoming.Title);

                    win.ClearMergePlaceholder(animate: false);
                    Check(panel.PlaceholderIndex == -1 && panel.PlaceholderProgress == 0.0);
                    Check(((FrameworkElement)win.FindName("TabMergeGhostPlaceholder")).Visibility == Visibility.Collapsed);

                    TabDragCoordinator.Shared.SuppressContextMenuBriefly(300);
                    Check(TabDragCoordinator.Shared.ShouldSuppressContextMenu());
                }
                finally
                {
                    PidlManager.Free(ref pA);
                    PidlManager.Free(ref pB);
                }
            }));

            Test("Cross-window merge preserves slot index, history, duplicate paths, and closes single-tab source window", () => RunWindowTask(async () =>
            {
                EnsureFocusTestApplication();
                string dirA = MakeDirectory("merge-a");
                string dirB = MakeDirectory("merge-b");
                IntPtr pA = PidlManager.TryParseLocalOrShellFast(dirA);
                IntPtr pB = PidlManager.TryParseLocalOrShellFast(dirB);
                var target = new MainWindow(skipSessionPersistence: true, deferInitialFallbackTab: true);
                var source = new MainWindow(skipSessionPersistence: true, deferInitialFallbackTab: true);
                IntPtr hostParent = IntPtr.Zero;
                try
                {
                    // Mount real target tab inside an offscreen parent so RestoreMovedTabViewCoreAsync confirms navigation cleanly.
                    hostParent = NativeMethods.CreateWindowExW(0x08000080, "STATIC", "LeafTab merge regression",
                        unchecked((int)0x82000000), -20000, -20000, 960, 640, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    Check(hostParent != IntPtr.Zero);

                    ExplorerTabItem targetExisting0 = target.AddNewTab(pA, activate: true, animateOpen: false);
                    ExplorerTabItem targetExisting1 = target.AddNewTab(pB, activate: false, animateOpen: false);

                    // 1) Default TransferTabAsync contract must still reject a 1-tab source window!
                    ExplorerTabItem soleTab = source.AddNewTab(pA, activate: true, animateOpen: false);
                    soleTab.RestoreHistory(new[] { dirB, dirA }, savedIndex: 1);
                    MainWindow? rejected = await source.TransferTabAsync(soleTab, (_, _) => Task.FromResult((target, targetExisting0)));
                    Check(rejected == null && source.Tabs.Count == 1 && !source.IsClosingOrClosed,
                        "Default 3-arg TransferTabAsync must still reject single-tab transfer.");

                    // 2) Explicit cross-window merge of a single-tab window into target slot 1 (even though dirA is already in target!):
                    // Build destination ExplorerBrowserHost on demand inside our helper factory so native navigation completes off-screen.
                    IntPtr builtMovedHwnd = IntPtr.Zero;
                    ExplorerBrowserHost? builtMovedHost = null;
                    try
                    {
                        MainWindow? mergedWin = await source.TransferTabAsync(
                            soleTab,
                            (pidl, snapshot) =>
                            {
                                ExplorerTabItem moved = target.AddNewTabCore(pidl, activate: true, animateOpen: false, deferHostMount: false, insertIndex: 1);
                                moved.RestoreHistoryFromSnapshot(snapshot);
                                builtMovedHost = moved.BrowserHost;
                                builtMovedHost.Measure(new Size(960, 640));
                                builtMovedHost.Arrange(new Rect(0, 0, 960, 640));
                                builtMovedHwnd = ((HandleRef)typeof(ExplorerBrowserHost).GetMethod("BuildWindowCore", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .Invoke(builtMovedHost, new object[] { new HandleRef(null, hostParent) })!).Handle;
                                return Task.FromResult((target, moved));
                            },
                            closeNewWindowOnFailure: true,
                            allowSingleTabTransfer: true);

                        Check(ReferenceEquals(mergedWin, target), "Single-tab merge should return target window.");
                        Check(source.IsClosingOrClosed, "Emptied single-tab source window must auto-close after merge.");
                        Check(target.Tabs.Count == 3, $"Explicit merge must not deduplicate same path; expected 3 tabs, got {target.Tabs.Count}.");
                        Check(ReferenceEquals(target.Tabs[0], targetExisting0) && ReferenceEquals(target.Tabs[2], targetExisting1),
                            "Merged tab must land at exact placeholder slot index 1.");
                        Check(target.Tabs[1].CanNavigateBack, "Merged tab must preserve back/forward history stack.");
                    }
                    finally
                    {
                        if (builtMovedHwnd != IntPtr.Zero && builtMovedHost != null)
                        {
                            typeof(ExplorerBrowserHost).GetMethod("DestroyWindowCore", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(builtMovedHost, new object[] { new HandleRef(null, builtMovedHwnd) });
                        }
                    }
                }
                finally
                {
                    if (!source.IsClosingOrClosed) { source.PrepareForForceExit(true); source.Close(); }
                    if (!target.IsClosingOrClosed) { target.PrepareForForceExit(true); target.Close(); }
                    if (hostParent != IntPtr.Zero) NativeMethods.DestroyWindow(hostParent);
                    PidlManager.Free(ref pA);
                    PidlManager.Free(ref pB);
                }
            }));

            Test("LiquidGlassMenuItemStyle materializes PART_Popup for nested submenu items", () => WithReviewWindow(win =>
            {
                var menuStyle = (Style)win.FindResource("LiquidGlassMenuItemStyle");
                var parentItem = new MenuItem { Header = "移动到其他窗口", Style = menuStyle };
                var childItem = new MenuItem { Header = "此电脑（1 个标签）" };
                parentItem.Items.Add(childItem);
                parentItem.ApplyTemplate();
                parentItem.Measure(new Size(220, 40));
                parentItem.Arrange(new Rect(0, 0, 220, 40));

                var popup = parentItem.Template.FindName("PART_Popup", parentItem) as System.Windows.Controls.Primitives.Popup;
                Check(popup != null, "LiquidGlassMenuItemStyle must define PART_Popup so submenus can open.");
                Check(parentItem.HasItems && parentItem.Items.Count == 1);
            }));

            Test("SaveUnifiedSessionBeforeExit skips parked/suppressed window placement and Win32 desktop check guards halo", () =>
            {
                Check(TabDragWin32Helper.IsDesktopOrEmptyWindow(IntPtr.Zero), "IntPtr.Zero must count as empty/desktop.");
                IntPtr nonDesktopHwnd = NativeMethods.CreateWindowExW(0x08000080, "STATIC", "LeafTab non-desktop check",
                    unchecked((int)0x82000000), -20000, -20000, 100, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                try
                {
                    Check(nonDesktopHwnd != IntPtr.Zero && !TabDragWin32Helper.IsDesktopOrEmptyWindow(nonDesktopHwnd),
                        "Regular third-party window must not be treated as desktop/empty.");
                }
                finally
                {
                    if (nonDesktopHwnd != IntPtr.Zero) NativeMethods.DestroyWindow(nonDesktopHwnd);
                }

                var store = new AppConfigStore(new AppConfig(), _ => true);
                store.UpdatePlacement(new Rect(120, 140, 1100, 700), false);
                var parkedWin = new MainWindow(store) { ShowActivated = false, ShowInTaskbar = false };
                try
                {
                    parkedWin.Left = -28000;
                    parkedWin.Top = -28000;
                    parkedWin.Show();
                    Check(parkedWin.IsVisible, "Test window should be visible to truly exercise the suppression guard.");
                    parkedWin.SetSuppressPlacementSaveOnClose(true);
                    // Simulate unified exit save while parkedWin is visible & suppressed: saved placement must stay at (120, 140)
                    MainWindow.SaveUnifiedSessionBeforeExit(new[] { parkedWin }, parkedWin);
                    Check(store.Settings.WindowLeft == 120 && store.Settings.WindowTop == 140,
                        $"Parked window leaked coordinates ({store.Settings.WindowLeft}, {store.Settings.WindowTop}) into saved placement.");
                }
                finally
                {
                    parkedWin.PrepareForForceExit(skipPerWindowSave: true);
                    parkedWin.Close();
                }

                // Active-drag guard: MoveSelectedTabByOffset must be a no-op while TabDragCoordinator has an active session
                WithReviewWindow(win =>
                {
                    IntPtr pA = PidlManager.TryParseLocalOrShellFast(MakeDirectory("guard-a"));
                    IntPtr pB = PidlManager.TryParseLocalOrShellFast(MakeDirectory("guard-b"));
                    FieldInfo sessionField = typeof(TabDragCoordinator).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Type sessionType = typeof(TabDragCoordinator).GetNestedType("DragSession", BindingFlags.NonPublic)!;
                    try
                    {
                        ExplorerTabItem a = win.AddNewTab(pA, activate: true, animateOpen: false);
                        ExplorerTabItem b = win.AddNewTab(pB, activate: false, animateOpen: false);
                        sessionField.SetValue(TabDragCoordinator.Shared, Activator.CreateInstance(sessionType));
                        Check(TabDragCoordinator.Shared.IsDragActive);
                        Check(!win.MoveSelectedTabByOffset(+1), "Keyboard tab move must be blocked during active mouse drag.");
                        Check(win.Tabs.SequenceEqual(new[] { a, b }));
                    }
                    finally
                    {
                        sessionField.SetValue(TabDragCoordinator.Shared, null);
                        PidlManager.Free(ref pA);
                        PidlManager.Free(ref pB);
                    }
                });
            });
        }
    }
}
