using System;
using System.Runtime.InteropServices;
using LeafTab.Interop;
using LeafTab.Shared;

namespace LeafTab.Services
{
    // Forward Shell commands to the actual view. Only a selection command, never
    // a metadata query, should wake the window or start selection verification.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class ShellSelectionView : StandardOleMarshalObject, IShellView, ICustomQueryInterface
    {
        private readonly IShellView _view;
        private readonly Func<bool> _isCurrent;
        private readonly Action<IntPtr, uint> _onSelect;

        internal ShellSelectionView(IShellView view, Func<bool> isCurrent, Action<IntPtr, uint> onSelect)
        {
            _view = view;
            _isCurrent = isCurrent;
            _onSelect = onSelect;
        }

        // Clients can also query the returned IShellView for the underlying
        // IFolderView interfaces instead of requesting them from QueryService.
        CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (iid != ShellConstants.IID_IFolderView && iid != ShellConstants.IID_IFolderView2)
                return CustomQueryInterfaceResult.NotHandled;
            IntPtr unknown = Marshal.GetIUnknownForObject(_view);
            try
            {
                return Marshal.QueryInterface(unknown, ref iid, out result) == 0
                    ? CustomQueryInterfaceResult.Handled : CustomQueryInterfaceResult.Failed;
            }
            finally { Marshal.Release(unknown); }
        }

        public int SelectItem(IntPtr item, uint flags)
        {
            if (!_isCurrent()) return unchecked((int)0x80004005);
            int hr = _view.SelectItem(item, flags);
            if (item != IntPtr.Zero && (flags & ShellConstants.SVSI_EDIT) == ShellConstants.SVSI_SELECT)
            {
                // Selection can arrive before a newly written file appears in the view.
                // Observe it even when the native view reports success but queues the work.
                try { _onSelect(item, flags); }
                catch (Exception ex) { DiagnosticLog.Write("shell-selection-observer-failed", ex); }
            }
            return hr;
        }

        public int GetWindow(out IntPtr hwnd) => _view.GetWindow(out hwnd);
        public int ContextSensitiveHelp(bool enter) => _view.ContextSensitiveHelp(enter);
        public int TranslateAccelerator(ref NATIVE_MSG msg) => _view.TranslateAccelerator(ref msg);
        public int EnableModeless(bool enable) => _view.EnableModeless(enable);
        public int UIActivate(uint state) => _view.UIActivate(state);
        public int Refresh() => _view.Refresh();
        public int CreateViewWindow(IShellView? previous, ref FOLDERSETTINGS settings, IntPtr browser,
            ref RECT rect, out IntPtr hwnd) => _view.CreateViewWindow(previous, ref settings, browser, ref rect, out hwnd);
        public int DestroyViewWindow() => _view.DestroyViewWindow();
        public int GetCurrentInfo(out FOLDERSETTINGS settings) => _view.GetCurrentInfo(out settings);
        public int AddPropertySheetPages(uint reserved, IntPtr fn, IntPtr param) => _view.AddPropertySheetPages(reserved, fn, param);
        public int SaveViewState() => _view.SaveViewState();
        public int GetItemObject(uint item, ref Guid iid, out IntPtr ptr) => _view.GetItemObject(item, ref iid, out ptr);
    }
}
