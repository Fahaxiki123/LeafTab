using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows.Threading;
using LeafTab.Interop;

namespace LeafTab.Controls
{
    [ComImport]
    [ComVisible(true)]
    [Guid("62112AA2-EBE4-11cf-A5FB-0020AFE7292D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface IDShellFolderViewEvents
    {
        [DispId(200)]
        void SelectionChanged();

        [DispId(201)]
        void EnumDone();
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [ComDefaultInterface(typeof(IDShellFolderViewEvents))]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class ShellFolderViewSelectionSink : IDShellFolderViewEvents
    {
        private WeakReference<ExplorerBrowserHost>? _ownerRef;

        internal ShellFolderViewSelectionSink(ExplorerBrowserHost owner)
        {
            _ownerRef = new WeakReference<ExplorerBrowserHost>(owner);
        }

        internal void Detach()
        {
            _ownerRef = null;
        }

        public void SelectionChanged()
        {
            if (_ownerRef != null && _ownerRef.TryGetTarget(out ExplorerBrowserHost? owner))
            {
                owner.OnNativeShellFolderViewSelectionChanged();
            }
        }

        public void EnumDone()
        {
            if (_ownerRef != null && _ownerRef.TryGetTarget(out ExplorerBrowserHost? owner))
            {
                owner.OnNativeShellFolderViewSelectionChanged();
            }
        }
    }

    public sealed partial class ExplorerBrowserHost
    {
        private static readonly Guid IID_IDispatchLocal = new Guid("00020400-0000-0000-C000-000000000046");
        private static readonly Guid DIID_DShellFolderViewEvents = new Guid("62112AA2-EBE4-11cf-A5FB-0020AFE7292D");

        private object? _selectionBackgroundDispatch;
        private IConnectionPoint? _selectionConnectionPoint;
        private ShellFolderViewSelectionSink? _selectionEventSink;
        private int _selectionAdviseCookie;
        private IntPtr _selectionHookedViewHwnd;
        private bool _selectionHookedSearchMode;

        private DispatcherTimer? _selectionFallbackTimer;
        private int _selectionImmediateQueued;

        public event EventHandler? SelectionPossiblyChanged;

        internal static bool IsSelectionAffectingVirtualKey(IntPtr wParam)
        {
            int vk = (int)(wParam.ToInt64() & 0xFFFF);
            return vk == 0x20 || // VK_SPACE
                   (vk >= 0x21 && vk <= 0x28) || // PgUp, PgDn, End, Home, Left, Up, Right, Down
                   vk == 0x41; // 'A' (e.g. Ctrl+A)
        }

        internal void AttachSelectionEventsHookIfNeeded()
        {
            if (_isDestroyed)
                return;

            IExplorerBrowser? active = ActiveBrowser;
            if (active == null)
            {
                DetachSelectionEventsHook();
                return;
            }

            IntPtr currentViewHwnd = GetShellViewWindowHandleFor(active);
            if (currentViewHwnd == IntPtr.Zero)
                return;

            if (_selectionConnectionPoint != null &&
                _selectionAdviseCookie != 0 &&
                _selectionHookedViewHwnd == currentViewHwnd &&
                _selectionHookedSearchMode == _isShowingSearchResults)
            {
                return;
            }

            DetachSelectionEventsHook();

            Guid iidShellView = ShellConstants.IID_IShellView;
            if (active.GetCurrentView(ref iidShellView, out IntPtr psv) != ShellConstants.S_OK || psv == IntPtr.Zero)
                return;

            IShellView? sv = null;
            IntPtr pDisp = IntPtr.Zero;
            object? bgObj = null;
            IConnectionPoint? cp = null;
            bool advised = false;

            try
            {
                sv = (IShellView)Marshal.GetObjectForIUnknown(psv);
                Guid iidDispatch = IID_IDispatchLocal;
                if (sv.GetItemObject(ShellConstants.SVGIO_BACKGROUND, ref iidDispatch, out pDisp) != ShellConstants.S_OK ||
                    pDisp == IntPtr.Zero)
                {
                    return;
                }

                bgObj = Marshal.GetObjectForIUnknown(pDisp);
                if (bgObj is not IConnectionPointContainer cpc)
                    return;

                Guid diid = DIID_DShellFolderViewEvents;
                cpc.FindConnectionPoint(ref diid, out cp);
                if (cp == null)
                    return;

                var sink = new ShellFolderViewSelectionSink(this);
                cp.Advise(sink, out int cookie);
                if (cookie == 0)
                {
                    sink.Detach();
                    return;
                }

                _selectionBackgroundDispatch = bgObj;
                _selectionConnectionPoint = cp;
                _selectionEventSink = sink;
                _selectionAdviseCookie = cookie;
                _selectionHookedViewHwnd = currentViewHwnd;
                _selectionHookedSearchMode = _isShowingSearchResults;
                advised = true;
            }
            catch
            {
                // Virtual shell views that omit DShellFolderViewEvents safely fall back to
                // DirectUIHWND input coalescing and the low-frequency status safety timer.
            }
            finally
            {
                if (!advised)
                {
                    if (cp != null && Marshal.IsComObject(cp))
                    {
                        try { Marshal.ReleaseComObject(cp); } catch { }
                    }
                    if (bgObj != null && Marshal.IsComObject(bgObj))
                    {
                        try { Marshal.ReleaseComObject(bgObj); } catch { }
                    }
                }

                if (pDisp != IntPtr.Zero)
                {
                    Marshal.Release(pDisp);
                }
                if (sv != null)
                {
                    try { Marshal.ReleaseComObject(sv); } catch { }
                }
                Marshal.Release(psv);
            }
        }

        internal void DetachSelectionEventsHook()
        {
            ShellFolderViewSelectionSink? sink = _selectionEventSink;
            _selectionEventSink = null;
            sink?.Detach();

            IConnectionPoint? cp = _selectionConnectionPoint;
            _selectionConnectionPoint = null;
            int cookie = _selectionAdviseCookie;
            _selectionAdviseCookie = 0;

            object? bgObj = _selectionBackgroundDispatch;
            _selectionBackgroundDispatch = null;
            _selectionHookedViewHwnd = IntPtr.Zero;
            _selectionHookedSearchMode = false;

            if (cp != null)
            {
                if (cookie != 0)
                {
                    try { cp.Unadvise(cookie); } catch { }
                }
                if (Marshal.IsComObject(cp))
                {
                    try { Marshal.ReleaseComObject(cp); } catch { }
                }
            }

            if (bgObj != null && Marshal.IsComObject(bgObj))
            {
                try { Marshal.ReleaseComObject(bgObj); } catch { }
            }
        }

        private void DisposeSelectionEvents()
        {
            DetachSelectionEventsHook();
            Interlocked.Exchange(ref _selectionImmediateQueued, 0);
            if (_selectionFallbackTimer != null)
            {
                _selectionFallbackTimer.Stop();
                _selectionFallbackTimer = null;
            }
        }

        internal void OnNativeShellFolderViewSelectionChanged()
        {
            if (_isDestroyed)
                return;

            if (Dispatcher.CheckAccess())
            {
                _selectionFallbackTimer?.Stop();
            }
            QueueSelectionPossiblyChangedImmediate();
        }

        internal void ScheduleSelectionFallbackFromInput()
        {
            if (_isDestroyed)
                return;

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ScheduleSelectionFallbackFromInput));
                return;
            }

            if (_selectionFallbackTimer == null)
            {
                _selectionFallbackTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(16)
                };
                _selectionFallbackTimer.Tick += (_, _) =>
                {
                    _selectionFallbackTimer?.Stop();
                    RaiseSelectionPossiblyChangedCore();
                };
            }

            if (!_selectionFallbackTimer.IsEnabled)
            {
                _selectionFallbackTimer.Start();
            }
        }

        private void QueueSelectionPossiblyChangedImmediate()
        {
            if (_isDestroyed)
                return;

            if (Interlocked.Exchange(ref _selectionImmediateQueued, 1) != 0)
                return;

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                Interlocked.Exchange(ref _selectionImmediateQueued, 0);
                RaiseSelectionPossiblyChangedCore();
            }));
        }

        private void RaiseSelectionPossiblyChangedCore()
        {
            if (_isDestroyed)
                return;

            InvalidateSelectionCache();
            SelectionPossiblyChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
