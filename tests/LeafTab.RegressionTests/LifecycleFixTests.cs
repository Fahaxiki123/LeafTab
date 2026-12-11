using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Views;
using Microsoft.Win32;

namespace LeafTab.RegressionTests
{
    internal static partial class Program
    {
        private static void RunLifecycleFixTests()
        {
            RunStartupAndTabMoveTests();
            Test("Unavailable instance mutex never claims primary ownership", () =>
            {
                using var service = new SingleInstanceService("denied-" + Guid.NewGuid().ToString("N"));
                string name = (string)typeof(SingleInstanceService).GetField("_mutexName", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
                var security = new MutexSecurity();
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User!, MutexRights.FullControl, AccessControlType.Deny));
                using var held = new Mutex(false, name, out _, security);
                Check(!service.TryAcquirePrimaryInstance());
            });
            Test("Current-user mutex can be acquired and remains owned across services", () =>
            {
                string identity = "owner-" + Guid.NewGuid().ToString("N");
                using var first = new SingleInstanceService(identity);
                Check(first.TryAcquirePrimaryInstance());
                bool otherAcquired = Task.Run(() =>
                {
                    using var second = new SingleInstanceService(identity);
                    return second.TryAcquirePrimaryInstance();
                }).GetAwaiter().GetResult();
                Check(!otherAcquired);
            });
            Test("Scoped quit reaches every same-copy relay and preserves another copy", () =>
            {
                string identity = "exit-" + Guid.NewGuid().ToString("N");
                string pathA = Path.Combine(Root, "copy-a", "LeafTab.exe"), pathB = Path.Combine(Root, "copy-b", "LeafTab.exe");
                using var first = new SingleInstanceService(identity);
                using var relay = new SingleInstanceService(identity);
                using var other = new SingleInstanceService(identity);
                using var a = new ManualResetEventSlim();
                using var r = new ManualResetEventSlim();
                using var b = new ManualResetEventSlim();
                first.StartExitListening(pathA, a.Set);
                relay.StartExitListening(pathA, r.Set);
                other.StartExitListening(pathB, b.Set);
                Check(first.SignalExit(pathA));
                Check(a.Wait(2000) && r.Wait(2000), "Primary and relay must both hear scoped exit.");
                Check(!b.IsSet, "Scoped quit reached a different executable.");
                Check(first.SignalExit());
                Check(b.Wait(2000), "Explicit global quit must reach the other copy too.");
            });
            Test("Installer quit verifies the receiving executable before sending V1 payload", () =>
            {
                string identity = "setup-quit-" + Guid.NewGuid().ToString("N");
                using var names = new SingleInstanceService(identity);
                string pipe = (string)typeof(SingleInstanceService).GetField("_pipeName", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(names)!;
                Type signalsType = typeof(LeafTab.Setup.SetupOptions).Assembly.GetType("LeafTab.Shared.ProcessLifetimeSignals")!;
                using var signals = (IDisposable)Activator.CreateInstance(signalsType,
                    BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { identity }, null)!;
                MethodInfo send = signalsType.GetMethod("TrySendQuitToPrimary", BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (bool matching in new[] { false, true })
                {
                    using var server = SingleInstanceService.CreatePipeServerStream(pipe);
                    Task connected = server.WaitForConnectionAsync();
                    Task<string> read = Task.Run(async () =>
                    {
                        await connected.ConfigureAwait(false);
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        return await reader.ReadToEndAsync().ConfigureAwait(false);
                    });
                    string expected = matching ? Assembly.GetExecutingAssembly().Location : Exe;
                    bool sent = (bool)send.Invoke(signals, new object[] { expected, 1500 })!;
                    Check(sent == matching);
                    Check(read.Wait(3000), "Scoped quit probe did not finish.");
                    Check(read.Result == (matching ? "LEAFTAB_IPC_V1\nQUIT_PROCESS\n" : string.Empty));
                }
            });
            Test("Quit signals disappear when the old process handles are closed", () =>
            {
                string identity = "exit-restart-" + Guid.NewGuid().ToString("N");
                string path = Path.Combine(Root, "restart", "LeafTab.exe");
                using (var previous = new SingleInstanceService(identity))
                using (var exited = new ManualResetEventSlim())
                {
                    previous.StartExitListening(path, exited.Set);
                    Check(previous.SignalExit());
                    Check(exited.Wait(2000));
                }
                using var restarted = new SingleInstanceService(identity);
                using var unexpectedQuit = new ManualResetEventSlim();
                restarted.StartExitListening(path, unexpectedQuit.Set);
                Check(!unexpectedQuit.Wait(100), "A stale global quit reached the next launch.");
            });
            Test("A non-primary local fallback cannot enter warm standby", () =>
            {
                var fallback = (LeafTab.App)FormatterServices.GetUninitializedObject(typeof(LeafTab.App));
                Check(!fallback.ShouldWindowEnterWarmStandby(null!));
            });
            Test("Real Explorer-named folders retain their filesystem PIDLs", () =>
            {
                foreach (string name in new[] { "File Explorer", "Windows Explorer", "文件资源管理器", "Windows 资源管理器", "prefix-52205fd8-5dfb-447d-801a-d0b52f2e83e1" })
                {
                    string path = MakeDirectory("launcher-names\\" + name);
                    IntPtr pidl = PidlManager.TryParseLocalOrShellFast(path);
                    try
                    {
                        Check(pidl != IntPtr.Zero && !PidlManager.IsThisPcPidl(pidl), name);
                        Check(string.Equals(PidlManager.GetDisplayInfo(pidl).FileSystemPath, path, StringComparison.OrdinalIgnoreCase), name);
                    }
                    finally { PidlManager.Free(ref pidl); }
                }
                Check(PidlManager.IsExplorerLauncherTarget("shell:::{52205fd8-5dfb-447d-801a-d0b52f2e83e1}"));
            });
            Test("UNC launcher-like names remain available to bounded asynchronous parsing", () =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                Check(!PidlManager.IsExplorerLauncherTarget(@"\\leaftab-offline-test.invalid\share\File Explorer.lnk"));
                Check(timer.ElapsedMilliseconds < 500, "Fast alias detection performed network I/O.");
            });
            Test("An arbitrary File Explorer shortcut is not the system launcher", () =>
            {
                string folder = MakeDirectory("shortcut-target");
                string path = Path.Combine(MakeDirectory("shortcut-probe"), "File Explorer.lnk");
                object instance = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!)!;
                try
                {
                    var link = (IShellLinkW)instance;
                    Check(link.SetPath(folder) >= 0);
                    ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, true);
                    Check(!PidlManager.IsExplorerLauncherTarget(path));
                    Check(link.SetPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) >= 0);
                    ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, true);
                    Check(PidlManager.IsExplorerLauncherTarget(path));
                }
                finally { Marshal.ReleaseComObject(instance); }
            });
            Test("Shell command parameters preserve argv boundaries, new-window, and select semantics", () =>
            {
                string first = MakeDirectory("argv first"), second = MakeDirectory("argv second");
                LaunchActionRequest? received = null;
                var command = new LeafTabExecuteCommand(r => received = r, false);
                command.SetParameters("--new-window \"" + first + "\" \"" + second + "\"");
                Check(command.Execute() == 0 && received != null && received.OpenInNewWindow);
                Check(received!.Targets.Count == 2 && received.Targets[0].FolderOrAlias == first && received.Targets[1].FolderOrAlias == second);
                command.SetParameters("/e, \"" + first + "\"");
                Check(command.Execute() == 0 && received!.Targets[0].FolderOrAlias == first);
                string selected = Path.Combine(first, "a,b.txt");
                command.SetParameters("/select,\"" + selected + "\"");
                Check(command.Execute() == 0 && received!.Targets[0].FolderOrAlias == first && received.Targets[0].SelectItemName == "a,b.txt");
            });
            Test("Embedded multi-selection routes all LeafTab folders without hijacking dialogs", () =>
            {
                Check(LeafTabExecuteCommand.ShouldRouteEmbeddedSelectionAsTabs(true, 2));
                Check(!LeafTabExecuteCommand.ShouldRouteEmbeddedSelectionAsTabs(true, 1));
                Check(!LeafTabExecuteCommand.ShouldRouteEmbeddedSelectionAsTabs(false, 2));
            });
            Test("Default verb recovery preserves case-insensitive ownership and raw value kind", () => RegistrySandbox((classes, backup) =>
            {
                string shell = classes + @"\Directory\shell";
                using (var key = Registry.CurrentUser.CreateSubKey(shell)) key.SetValue("", "%LEAFTAB_TEST_VERB%", RegistryValueKind.ExpandString);
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(true, Exe, classes, backup, false).Ok);
                using (var key = Registry.CurrentUser.OpenSubKey(shell, true)) key!.SetValue("", "leaftabopen");
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(false, Exe, classes, backup, false).Ok);
                using var restored = Registry.CurrentUser.OpenSubKey(shell);
                Check(restored!.GetValueKind("") == RegistryValueKind.ExpandString);
                Check((string)restored.GetValue("", "", RegistryValueOptions.DoNotExpandEnvironmentNames) == "%LEAFTAB_TEST_VERB%");
            }));
            Test("ActivateTab shows new tab before hiding old tab and updates selected state cleanly", () => WithReviewWindow(win =>
            {
                IntPtr pA = PidlManager.TryParseLocalOrShellFast(MakeDirectory("activate-order-a"));
                IntPtr pB = PidlManager.TryParseLocalOrShellFast(MakeDirectory("activate-order-b"));
                try
                {
                    ExplorerTabItem tabA = win.AddNewTab(pA, activate: true, animateOpen: false);
                    ExplorerTabItem tabB = win.AddNewTab(pB, activate: false, animateOpen: false);

                    Check(ReferenceEquals(win.SelectedTab, tabA) && tabA.IsSelected && !tabB.IsSelected);
                    Check(tabA.BrowserHost.Visibility == Visibility.Visible && tabB.BrowserHost.Visibility == Visibility.Hidden);

                    var visOrder = new List<string>();
                    var selOrder = new List<string>();
                    var visDesc = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(ExplorerBrowserHost));
                    Check(visDesc != null, "Expected Visibility DependencyPropertyDescriptor.");

                    EventHandler onVisA = (_, _) => visOrder.Add("A:" + tabA.BrowserHost.Visibility);
                    EventHandler onVisB = (_, _) => visOrder.Add("B:" + tabB.BrowserHost.Visibility);
                    PropertyChangedEventHandler onSelA = (_, e) => { if (e.PropertyName == nameof(ExplorerTabItem.IsSelected)) selOrder.Add("A:" + tabA.IsSelected); };
                    PropertyChangedEventHandler onSelB = (_, e) => { if (e.PropertyName == nameof(ExplorerTabItem.IsSelected)) selOrder.Add("B:" + tabB.IsSelected); };

                    visDesc!.AddValueChanged(tabA.BrowserHost, onVisA);
                    visDesc.AddValueChanged(tabB.BrowserHost, onVisB);
                    tabA.PropertyChanged += onSelA;
                    tabB.PropertyChanged += onSelB;
                    try
                    {
                        win.ActivateTab(tabB, focusNativeView: false);
                    }
                    finally
                    {
                        visDesc.RemoveValueChanged(tabA.BrowserHost, onVisA);
                        visDesc.RemoveValueChanged(tabB.BrowserHost, onVisB);
                        tabA.PropertyChanged -= onSelA;
                        tabB.PropertyChanged -= onSelB;
                    }

                    Check(ReferenceEquals(win.SelectedTab, tabB) && tabB.IsSelected && !tabA.IsSelected);
                    Check(tabB.BrowserHost.Visibility == Visibility.Visible && tabA.BrowserHost.Visibility == Visibility.Hidden);

                    int idxBVisible = visOrder.IndexOf("B:Visible");
                    int idxAHidden = visOrder.IndexOf("A:Hidden");
                    Check(idxBVisible >= 0 && idxAHidden > idxBVisible,
                        $"Expected new tab to become Visible before old tab becomes Hidden; observed: {string.Join(", ", visOrder)}");

                    int idxBSelected = selOrder.IndexOf("B:True");
                    int idxAUnselected = selOrder.IndexOf("A:False");
                    Check(idxBSelected >= 0 && idxAUnselected > idxBSelected,
                        $"Expected new tab IsSelected=True before old tab IsSelected=False; observed: {string.Join(", ", selOrder)}");

                    var statusTimer = (DispatcherTimer)WindowField("_statusRefreshTimer").GetValue(win)!;
                    Check(statusTimer.Interval == TimeSpan.FromMilliseconds(1000),
                        $"Expected fallback status timer interval 1000ms, got {statusTimer.Interval.TotalMilliseconds}ms.");
                    var previewBox = (TextBox)win.FindName("PreviewTextBox");
                    Check(!previewBox.IsUndoEnabled, "PreviewTextBox must disable undo buffer allocation.");
                }
                finally
                {
                    PidlManager.Free(ref pA);
                    PidlManager.Free(ref pB);
                }
            }));
            Test("Breadcrumb slide helper suppresses tab switch and back/up while allowing same-tab drill-down", () =>
            {
                Guid tab1 = Guid.NewGuid();
                Guid tab2 = Guid.NewGuid();

                // Same-tab forward drill-down (depth increases) -> animate
                Check(MainWindow.ShouldAnimateBreadcrumbSlide(true, tab1, 2, "t1:C:\\", tab1, 3, "t1:C:\\Users"));
                // Initial render -> suppress
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(true, null, 0, string.Empty, tab1, 1, "t1:此电脑"));
                // Tab switch -> suppress (both via allowSlideAnimation=false and via mismatched tab ID)
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(false, tab1, 2, "t1:C:\\", tab2, 4, "t2:C:\\Users\\A\\B"));
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(true, tab1, 2, "t1:C:\\", tab2, 4, "t2:C:\\Users\\A\\B"));
                // Going Back/Up on same tab -> suppress
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(true, tab1, 3, "t1:C:\\Users", tab1, 2, "t1:C:\\"));
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(false, tab1, 2, "t1:D:\\", tab1, 4, "t1:C:\\Users\\A\\B"));
                // Sibling navigation (same depth) or identical path -> suppress
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(true, tab1, 3, "t1:C:\\Users", tab1, 3, "t1:C:\\Windows"));
                Check(!MainWindow.ShouldAnimateBreadcrumbSlide(true, tab1, 2, "t1:C:\\", tab1, 3, "t1:C:\\"));
            });
            Test("CloseTab cleanly detaches, activates neighbor, and prevents double-close", () => WithReviewWindow(win =>
            {
                IntPtr p1 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("close-tab-1"));
                IntPtr p2 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("close-tab-2"));
                IntPtr p3 = PidlManager.TryParseLocalOrShellFast(MakeDirectory("close-tab-3"));
                try
                {
                    ExplorerTabItem tab1 = win.AddNewTab(p1, activate: true, animateOpen: false);
                    ExplorerTabItem tab2 = win.AddNewTab(p2, activate: true, animateOpen: false);
                    ExplorerTabItem tab3 = win.AddNewTab(p3, activate: false, animateOpen: false);

                    var browserStack = (Grid)win.FindName("BrowserStackGrid");
                    var closedStack = (System.Collections.ICollection)WindowField("_closedTabs").GetValue(win)!;
                    FieldInfo destroyedField = typeof(ExplorerBrowserHost).GetField("_isDestroyed", BindingFlags.Instance | BindingFlags.NonPublic)!;

                    Check(ReferenceEquals(win.SelectedTab, tab2) && browserStack.Children.Contains(tab2.BrowserHost));

                    // Close middle active tab -> activates right neighbor (tab3), removes & disposes tab2 synchronously under test mode
                    win.CloseTab(tab2);
                    Check(win.Tabs.SequenceEqual(new[] { tab1, tab3 }));
                    Check(ReferenceEquals(win.SelectedTab, tab3) && tab3.IsSelected);
                    Check(tab3.BrowserHost.Visibility == Visibility.Visible);
                    Check(!browserStack.Children.Contains(tab2.BrowserHost));
                    Check((bool)destroyedField.GetValue(tab2.BrowserHost)!);
                    int snapshotCountAfterFirstClose = closedStack.Count;

                    // Re-entrant / repeated close on already-closed tab is a strict no-op
                    win.CloseTab(tab2);
                    Check(win.Tabs.SequenceEqual(new[] { tab1, tab3 }) && ReferenceEquals(win.SelectedTab, tab3));
                    Check(closedStack.Count == snapshotCountAfterFirstClose, "Repeated CloseTab must not push duplicate closed snapshots.");

                    // Closing rightmost active tab activates left neighbor (tab1)
                    win.CloseTab(tab3);
                    Check(win.Tabs.SequenceEqual(new[] { tab1 }) && ReferenceEquals(win.SelectedTab, tab1));
                    Check(tab1.BrowserHost.Visibility == Visibility.Visible);
                    Check(!browserStack.Children.Contains(tab3.BrowserHost));
                    Check((bool)destroyedField.GetValue(tab3.BrowserHost)!);

                    // Sanity-check key filter for DirectUIHWND selection fallback
                    Check(ExplorerBrowserHost.IsSelectionAffectingVirtualKey(new IntPtr(0x28))); // Down arrow
                    Check(ExplorerBrowserHost.IsSelectionAffectingVirtualKey(new IntPtr(0x20))); // Space
                    Check(ExplorerBrowserHost.IsSelectionAffectingVirtualKey(new IntPtr(0x41))); // 'A'
                    Check(!ExplorerBrowserHost.IsSelectionAffectingVirtualKey(new IntPtr(0x74))); // F5
                }
                finally
                {
                    PidlManager.Free(ref p1);
                    PidlManager.Free(ref p2);
                    PidlManager.Free(ref p3);
                }
            }));
            Test("AdaptiveTabStripPanel collapses cleanly to 0px at OpenProgress 0 without stub snap", () =>
            {
                var panel = new AdaptiveTabStripPanel { MaxTabWidth = 192, MinTabWidth = 48 };
                var keep = new Border { Height = 34 };
                var closing = new Border { Height = 34 };
                panel.Children.Add(keep);
                panel.Children.Add(closing);

                void Layout()
                {
                    panel.Measure(new Size(1000, 40));
                    panel.Arrange(new Rect(0, 0, panel.DesiredSize.Width, 40));
                }

                AdaptiveTabStripPanel.SetOpenProgress(closing, 1.0);
                Layout();
                double fullWidth = panel.DesiredSize.Width;

                AdaptiveTabStripPanel.SetOpenProgress(closing, 0.05);
                Layout();
                double atFivePct = panel.DesiredSize.Width;

                AdaptiveTabStripPanel.SetOpenProgress(closing, 0.0);
                Layout();
                double atZero = panel.DesiredSize.Width;
                double expectedSingleWidth = 192.0 + AdaptiveTabStripPanel.EarClearanceDip * 2.0;

                Check(fullWidth > atFivePct && atFivePct > atZero, $"Expected monotonic shrink: full={fullWidth}, 5%={atFivePct}, 0%={atZero}");
                Check(Math.Abs(atZero - expectedSingleWidth) < 0.01, $"Expected exact 0px collapsed width ({expectedSingleWidth}), got {atZero}");
                Check(panel.GetSlotRect(1).Width == 0.0, $"Closing tab slot must reach 0px, got {panel.GetSlotRect(1).Width}");
            });
            Test("ResetForPrewarmReuse clears event handlers and DisposeWithoutBrowserHost preserves host", () =>
            {
                IntPtr thisPc = PidlManager.CreateThisPcPidl();
                try
                {
                    var tab = new ExplorerTabItem(thisPc, showPreviewPane: false);
                    ExplorerBrowserHost host = tab.BrowserHost;
                    int fired = 0;
                    host.ViewInteractionOccurred += (_, _) => fired++;
                    host.SelectionPossiblyChanged += (_, _) => fired++;
                    tab.IsClosing = true;
                    Check(tab.IsClosing);

                    tab.DisposeWithoutBrowserHost();
                    host.ResetForPrewarmReuse();

                    FieldInfo destroyedField = typeof(ExplorerBrowserHost).GetField("_isDestroyed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Check(!(bool)destroyedField.GetValue(host)!, "Host must remain alive for prewarm reuse.");

                    FieldInfo viewEvtField = typeof(ExplorerBrowserHost).GetField("ViewInteractionOccurred", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    FieldInfo selEvtField = typeof(ExplorerBrowserHost).GetField("SelectionPossiblyChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Check(viewEvtField.GetValue(host) == null && selEvtField.GetValue(host) == null, "ResetForPrewarmReuse must clear stale tab event delegates.");
                    Check(fired == 0);
                    host.Dispose();
                    Check((bool)destroyedField.GetValue(host)!);
                }
                finally
                {
                    PidlManager.Free(ref thisPc);
                }
            });
        }
    }
}
