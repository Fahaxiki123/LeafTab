using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LeafTab.Interop
{
    public readonly struct PhysicalPoint : IEquatable<PhysicalPoint>
    {
        public int X { get; }
        public int Y { get; }

        public PhysicalPoint(int x, int y)
        {
            X = x;
            Y = y;
        }

        public bool Equals(PhysicalPoint other) => X == other.X && Y == other.Y;

        public override bool Equals(object? obj) => obj is PhysicalPoint other && Equals(other);

        public override int GetHashCode() => unchecked((X * 397) ^ Y);

        public static bool operator ==(PhysicalPoint left, PhysicalPoint right) => left.Equals(right);

        public static bool operator !=(PhysicalPoint left, PhysicalPoint right) => !left.Equals(right);

        public override string ToString() => $"({X}, {Y})";
    }

    public readonly struct PhysicalRect : IEquatable<PhysicalRect>
    {
        public int Left { get; }
        public int Top { get; }
        public int Right { get; }
        public int Bottom { get; }

        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool IsEmpty => Width <= 0 || Height <= 0;

        public static PhysicalRect Empty => default;

        public PhysicalRect(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }

        public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

        public bool Contains(PhysicalPoint pt) => Contains(pt.X, pt.Y);

        public static PhysicalRect FromXYWH(int x, int y, int width, int height) =>
            new PhysicalRect(x, y, x + width, y + height);

        public bool Equals(PhysicalRect other) =>
            Left == other.Left
            && Top == other.Top
            && Right == other.Right
            && Bottom == other.Bottom;

        public override bool Equals(object? obj) => obj is PhysicalRect other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Left;
                hash = (hash * 397) ^ Top;
                hash = (hash * 397) ^ Right;
                hash = (hash * 397) ^ Bottom;
                return hash;
            }
        }

        public static bool operator ==(PhysicalRect left, PhysicalRect right) => left.Equals(right);

        public static bool operator !=(PhysicalRect left, PhysicalRect right) => !left.Equals(right);

        public override string ToString() => $"[{Left}, {Top}, {Right}, {Bottom}] ({Width}x{Height})";
    }

    public readonly struct MonitorMetrics : IEquatable<MonitorMetrics>
    {
        public IntPtr MonitorHandle { get; }
        public PhysicalRect MonitorAreaPx { get; }
        public PhysicalRect WorkAreaPx { get; }
        public uint DpiX { get; }
        public uint DpiY { get; }

        public double ScaleX => (DpiX == 0 ? 96u : DpiX) / 96.0;
        public double ScaleY => (DpiY == 0 ? 96u : DpiY) / 96.0;

        public MonitorMetrics(
            IntPtr monitorHandle,
            PhysicalRect monitorAreaPx,
            PhysicalRect workAreaPx,
            uint dpiX,
            uint dpiY)
        {
            MonitorHandle = monitorHandle;
            MonitorAreaPx = monitorAreaPx;
            WorkAreaPx = workAreaPx;
            DpiX = dpiX == 0 ? 96u : dpiX;
            DpiY = dpiY == 0 ? 96u : dpiY;
        }

        public bool Equals(MonitorMetrics other) =>
            MonitorHandle == other.MonitorHandle
            && MonitorAreaPx.Equals(other.MonitorAreaPx)
            && WorkAreaPx.Equals(other.WorkAreaPx)
            && DpiX == other.DpiX
            && DpiY == other.DpiY;

        public override bool Equals(object? obj) => obj is MonitorMetrics other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = MonitorHandle.GetHashCode();
                hash = (hash * 397) ^ MonitorAreaPx.GetHashCode();
                hash = (hash * 397) ^ WorkAreaPx.GetHashCode();
                hash = (hash * 397) ^ (int)DpiX;
                hash = (hash * 397) ^ (int)DpiY;
                return hash;
            }
        }

        public static bool operator ==(MonitorMetrics left, MonitorMetrics right) => left.Equals(right);

        public static bool operator !=(MonitorMetrics left, MonitorMetrics right) => !left.Equals(right);

        public override string ToString() =>
            $"Monitor(Work={WorkAreaPx}, Monitor={MonitorAreaPx}, DPI={DpiX}x{DpiY})";
    }

    public enum EdgeSnapSide
    {
        None = 0,
        Left = 1,
        Right = 2
    }

    public readonly struct EdgeSnapResult : IEquatable<EdgeSnapResult>
    {
        public EdgeSnapSide Side { get; }
        public PhysicalRect TargetWorkAreaHalfPx { get; }
        public MonitorMetrics Monitor { get; }

        public bool IsActive => Side != EdgeSnapSide.None && !TargetWorkAreaHalfPx.IsEmpty;

        public EdgeSnapResult(
            EdgeSnapSide side,
            PhysicalRect targetWorkAreaHalfPx,
            MonitorMetrics monitor)
        {
            Side = side;
            TargetWorkAreaHalfPx = targetWorkAreaHalfPx;
            Monitor = monitor;
        }

        public static EdgeSnapResult None(MonitorMetrics monitor) =>
            new EdgeSnapResult(EdgeSnapSide.None, default, monitor);

        public bool Equals(EdgeSnapResult other) =>
            Side == other.Side
            && TargetWorkAreaHalfPx.Equals(other.TargetWorkAreaHalfPx)
            && Monitor.Equals(other.Monitor);

        public override bool Equals(object? obj) => obj is EdgeSnapResult other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Side;
                hash = (hash * 397) ^ TargetWorkAreaHalfPx.GetHashCode();
                hash = (hash * 397) ^ Monitor.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(EdgeSnapResult left, EdgeSnapResult right) => left.Equals(right);

        public static bool operator !=(EdgeSnapResult left, EdgeSnapResult right) => !left.Equals(right);

        public override string ToString() => $"EdgeSnap({Side}, Target={TargetWorkAreaHalfPx})";
    }

    public static class TabDragWin32Helper
    {
        private const int MaxZOrderWalk = 4096;
        private const int CycleGuardThreshold = 128;
        private const int MaxCaptureDimensionPx = 16384;
        private const long MaxCapturePixels = 64_000_000L;

        private static readonly IntPtr GdiError = new IntPtr(-1);
        private static readonly ConditionalWeakTable<Window, OverlayHookState> OverlayStates =
            new ConditionalWeakTable<Window, OverlayHookState>();

        private static volatile bool _shcoreDpiUnavailable;
        private static volatile bool _dwmCloakUnavailable;

        public static bool TryGetCursorPosPx(out PhysicalPoint pt)
        {
            if (NativeMethods.GetCursorPos(out POINT raw))
            {
                pt = new PhysicalPoint(raw.X, raw.Y);
                return true;
            }

            pt = default;
            return false;
        }

        public static MonitorMetrics GetMonitorMetricsAtPoint(int screenXPx, int screenYPx)
        {
            IntPtr hMonitor = NativeMethods.MonitorFromPoint(
                new POINT(screenXPx, screenYPx),
                NativeMethods.MONITOR_DEFAULTTONEAREST);
            return GetMonitorMetricsFromHandle(hMonitor);
        }

        public static MonitorMetrics GetMonitorMetricsForWindow(IntPtr hwnd)
        {
            IntPtr hMonitor = hwnd != IntPtr.Zero
                ? NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
                : NativeMethods.MonitorFromPoint(new POINT(0, 0), NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            return GetMonitorMetricsFromHandle(hMonitor);
        }

        public static bool TryGetWindowRectPx(IntPtr hwnd, out PhysicalRect rect)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            {
                rect = default;
                return false;
            }

            if (NativeMethods.GetWindowRect(hwnd, out RECT raw))
            {
                rect = new PhysicalRect(raw.Left, raw.Top, raw.Right, raw.Bottom);
                return true;
            }

            rect = default;
            return false;
        }

        public static bool IsWindowVisibleAndNotMinimizedOrCloaked(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero
                || !NativeMethods.IsWindow(hwnd)
                || !NativeMethods.IsWindowVisible(hwnd)
                || NativeMethods.IsIconic(hwnd))
            {
                return false;
            }

            return !IsWindowCloaked(hwnd);
        }

        public static IntPtr FindTopmostVisibleWindowAtPointPx(
            int screenXPx,
            int screenYPx,
            IReadOnlyCollection<IntPtr>? excludedHwnds = null)
        {
            IntPtr hwnd = NativeMethods.GetTopWindow(IntPtr.Zero);
            HashSet<IntPtr>? visited = null;

            for (int step = 0; hwnd != IntPtr.Zero && step < MaxZOrderWalk; step++)
            {
                if (step >= CycleGuardThreshold)
                {
                    visited ??= new HashSet<IntPtr>();
                    if (!visited.Add(hwnd))
                    {
                        break;
                    }
                }

                if (!ContainsHwnd(excludedHwnds, hwnd)
                    && NativeMethods.IsWindowVisible(hwnd)
                    && !NativeMethods.IsIconic(hwnd)
                    && NativeMethods.GetWindowRect(hwnd, out RECT rawRect))
                {
                    var rect = new PhysicalRect(rawRect.Left, rawRect.Top, rawRect.Right, rawRect.Bottom);
                    if (!rect.IsEmpty && rect.Contains(screenXPx, screenYPx))
                    {
                        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                        bool isClickThrough = (exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0;
                        bool isZeroAlphaLayered = false;

                        if (!isClickThrough && (exStyle & NativeMethods.WS_EX_LAYERED) != 0)
                        {
                            if (NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags)
                                && (flags & NativeMethods.LWA_ALPHA) != 0
                                && alpha == 0)
                            {
                                isZeroAlphaLayered = true;
                            }
                        }

                        if (!isClickThrough && !isZeroAlphaLayered && !IsWindowCloaked(hwnd))
                        {
                            return hwnd;
                        }
                    }
                }

                hwnd = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDNEXT);
            }

            return IntPtr.Zero;
        }

        public static bool IsDesktopOrEmptyWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return true;
            }

            var classNameBuffer = new StringBuilder(256);
            int length = NativeMethods.GetClassNameW(hwnd, classNameBuffer, classNameBuffer.Capacity);
            if (length <= 0)
            {
                return false;
            }

            string className = classNameBuffer.ToString(0, length);
            return string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase)
                || string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase);
        }

        public static void ApplyOverlayNoActivateClickThrough(Window window)
        {
            if (window == null)
            {
                throw new ArgumentNullException(nameof(window));
            }

            OverlayHookState state = OverlayStates.GetValue(window, _ => new OverlayHookState());
            state.Attach(window);
        }

        public static void SetWindowBoundsPxNoActivate(IntPtr hwnd, PhysicalRect rectPx, bool topmost = false)
        {
            if (hwnd == IntPtr.Zero || rectPx.IsEmpty || !NativeMethods.IsWindow(hwnd))
            {
                return;
            }

            uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER;
            IntPtr insertAfter;
            if (topmost)
            {
                insertAfter = NativeMethods.HWND_TOPMOST;
            }
            else
            {
                insertAfter = IntPtr.Zero;
                flags |= NativeMethods.SWP_NOZORDER;
            }

            MonitorMetrics before = GetMonitorMetricsForWindow(hwnd);

            NativeMethods.SetWindowPos(
                hwnd,
                insertAfter,
                rectPx.Left,
                rectPx.Top,
                rectPx.Width,
                rectPx.Height,
                flags);

            // Under PerMonitorV2, crossing into a monitor with a different DPI fires
            // synchronous WM_DPICHANGED during SetWindowPos, causing WPF to apply Win32's
            // suggestedRect and overwrite our requested rectPx. Re-apply exact rectPx once
            // now that the window has settled on the destination DPI.
            MonitorMetrics after = GetMonitorMetricsForWindow(hwnd);
            if ((after.DpiX != before.DpiX || after.DpiY != before.DpiY)
                && TryGetWindowRectPx(hwnd, out PhysicalRect actualRect)
                && actualRect != rectPx)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    insertAfter,
                    rectPx.Left,
                    rectPx.Top,
                    rectPx.Width,
                    rectPx.Height,
                    flags);
            }
        }

        public static void MoveWindowPositionPxNoActivate(IntPtr hwnd, int leftPx, int topPx)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            {
                return;
            }

            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                leftPx,
                topPx,
                0,
                0,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOSIZE);
        }

        public static void BringWindowToFrontNoActivate(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            {
                return;
            }

            NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOP,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        public static PhysicalRect ClampWindowRectToMonitorWorkAreaPx(
            int desiredLeftPx,
            int desiredTopPx,
            int widthPx,
            int heightPx,
            int anchorScreenXPx,
            int anchorScreenYPx)
        {
            MonitorMetrics monitor = GetMonitorMetricsAtPoint(anchorScreenXPx, anchorScreenYPx);
            PhysicalRect work = !monitor.WorkAreaPx.IsEmpty ? monitor.WorkAreaPx : monitor.MonitorAreaPx;
            if (work.IsEmpty)
            {
                return PhysicalRect.FromXYWH(
                    desiredLeftPx,
                    desiredTopPx,
                    Math.Max(1, widthPx),
                    Math.Max(1, heightPx));
            }

            int clampedWidth = ClampInt(widthPx, 1, work.Width);
            int clampedHeight = ClampInt(heightPx, 1, work.Height);

            int maxLeft = work.Right - clampedWidth;
            int maxTop = work.Bottom - clampedHeight;

            int clampedLeft = ClampInt(desiredLeftPx, work.Left, maxLeft);
            int clampedTop = ClampInt(desiredTopPx, work.Top, maxTop);

            return PhysicalRect.FromXYWH(clampedLeft, clampedTop, clampedWidth, clampedHeight);
        }

        public static EdgeSnapResult DetectEdgeSnapZone(
            int screenXPx,
            int screenYPx,
            double edgeThresholdDip = 14.0)
        {
            MonitorMetrics monitor = GetMonitorMetricsAtPoint(screenXPx, screenYPx);
            PhysicalRect work = monitor.WorkAreaPx;

            if (work.IsEmpty
                || edgeThresholdDip <= 0.0
                || double.IsNaN(edgeThresholdDip)
                || double.IsInfinity(edgeThresholdDip))
            {
                return EdgeSnapResult.None(monitor);
            }

            if (screenYPx < work.Top || screenYPx > work.Bottom)
            {
                return EdgeSnapResult.None(monitor);
            }

            int rawThresholdPx = (int)Math.Round(edgeThresholdDip * monitor.ScaleX);
            int maxSafeThresholdPx = Math.Max(1, work.Width / 4);
            int thresholdPx = ClampInt(rawThresholdPx, 1, maxSafeThresholdPx);

            int splitX = work.Left + (work.Width / 2);

            if (screenXPx >= work.Left && screenXPx <= work.Left + thresholdPx)
            {
                var leftHalf = new PhysicalRect(work.Left, work.Top, splitX, work.Bottom);
                return new EdgeSnapResult(EdgeSnapSide.Left, leftHalf, monitor);
            }

            if (screenXPx <= work.Right && screenXPx >= work.Right - thresholdPx)
            {
                var rightHalf = new PhysicalRect(splitX, work.Top, work.Right, work.Bottom);
                return new EdgeSnapResult(EdgeSnapSide.Right, rightHalf, monitor);
            }

            return EdgeSnapResult.None(monitor);
        }

        public static BitmapSource? CaptureWindowThumbnail(
            IntPtr hwnd,
            int maxWidthPx,
            int maxHeightPx,
            int topCropPx = 0)
        {
            if (hwnd == IntPtr.Zero
                || maxWidthPx <= 0
                || maxHeightPx <= 0
                || !NativeMethods.IsWindow(hwnd)
                || !NativeMethods.IsWindowVisible(hwnd)
                || NativeMethods.IsIconic(hwnd))
            {
                return null;
            }

            if (!NativeMethods.GetWindowRect(hwnd, out RECT rc))
            {
                return null;
            }

            int srcWidth = rc.Width;
            int srcHeight = rc.Height;
            if (srcWidth <= 0
                || srcHeight <= 0
                || srcWidth > MaxCaptureDimensionPx
                || srcHeight > MaxCaptureDimensionPx
                || (long)srcWidth * srcHeight > MaxCapturePixels)
            {
                return null;
            }

            int cropTop = topCropPx > 0 ? topCropPx : 0;
            if (cropTop >= srcHeight)
            {
                return null;
            }

            int croppedHeight = srcHeight - cropTop;
            double scaleX = (double)maxWidthPx / srcWidth;
            double scaleY = (double)maxHeightPx / croppedHeight;
            double scale = Math.Min(1.0, Math.Min(scaleX, scaleY));

            int dstWidth = Math.Max(1, (int)Math.Round(srcWidth * scale));
            int dstHeight = Math.Max(1, (int)Math.Round(croppedHeight * scale));

            IntPtr screenDc = IntPtr.Zero;
            IntPtr srcDc = IntPtr.Zero;
            IntPtr srcBitmap = IntPtr.Zero;
            IntPtr prevSrcObj = IntPtr.Zero;
            IntPtr dstDc = IntPtr.Zero;
            IntPtr dstBitmap = IntPtr.Zero;
            IntPtr prevDstObj = IntPtr.Zero;

            try
            {
                screenDc = NativeMethods.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero)
                {
                    return null;
                }

                srcDc = NativeMethods.CreateCompatibleDC(screenDc);
                if (srcDc == IntPtr.Zero)
                {
                    return null;
                }

                BITMAPINFO srcBmi = CreateTopDown32BppBitmapInfo(srcWidth, srcHeight);
                srcBitmap = NativeMethods.CreateDIBSection(
                    srcDc,
                    ref srcBmi,
                    NativeMethods.DIB_RGB_COLORS,
                    out IntPtr srcBits,
                    IntPtr.Zero,
                    0);
                if (srcBitmap == IntPtr.Zero || srcBits == IntPtr.Zero)
                {
                    return null;
                }

                prevSrcObj = NativeMethods.SelectObject(srcDc, srcBitmap);
                if (prevSrcObj == IntPtr.Zero || prevSrcObj == GdiError)
                {
                    prevSrcObj = IntPtr.Zero;
                    return null;
                }

                bool captured = NativeMethods.PrintWindow(hwnd, srcDc, NativeMethods.PW_RENDERFULLCONTENT);
                if (!captured)
                {
                    captured = NativeMethods.PrintWindow(hwnd, srcDc, 0);
                }

                if (!captured)
                {
                    return null;
                }

                IntPtr pixelSourcePtr;
                if (dstWidth == srcWidth && dstHeight == croppedHeight)
                {
                    NativeMethods.GdiFlush();
                    long srcOffsetBytes = (long)cropTop * srcWidth * 4L;
                    pixelSourcePtr = new IntPtr(srcBits.ToInt64() + srcOffsetBytes);
                }
                else
                {
                    dstDc = NativeMethods.CreateCompatibleDC(screenDc);
                    if (dstDc == IntPtr.Zero)
                    {
                        return null;
                    }

                    BITMAPINFO dstBmi = CreateTopDown32BppBitmapInfo(dstWidth, dstHeight);
                    dstBitmap = NativeMethods.CreateDIBSection(
                        dstDc,
                        ref dstBmi,
                        NativeMethods.DIB_RGB_COLORS,
                        out IntPtr dstBits,
                        IntPtr.Zero,
                        0);
                    if (dstBitmap == IntPtr.Zero || dstBits == IntPtr.Zero)
                    {
                        return null;
                    }

                    prevDstObj = NativeMethods.SelectObject(dstDc, dstBitmap);
                    if (prevDstObj == IntPtr.Zero || prevDstObj == GdiError)
                    {
                        prevDstObj = IntPtr.Zero;
                        return null;
                    }

                    NativeMethods.SetStretchBltMode(dstDc, NativeMethods.HALFTONE);
                    NativeMethods.SetBrushOrgEx(dstDc, 0, 0, IntPtr.Zero);

                    bool stretched = NativeMethods.StretchBlt(
                        dstDc,
                        0,
                        0,
                        dstWidth,
                        dstHeight,
                        srcDc,
                        0,
                        cropTop,
                        srcWidth,
                        croppedHeight,
                        NativeMethods.SRCCOPY);
                    if (!stretched)
                    {
                        return null;
                    }

                    NativeMethods.GdiFlush();
                    pixelSourcePtr = dstBits;
                }

                int stride = dstWidth * 4;
                int totalBytes = checked(stride * dstHeight);
                byte[] managedPixels = new byte[totalBytes];
                Marshal.Copy(pixelSourcePtr, managedPixels, 0, totalBytes);

                // PixelFormats.Bgr32 ignores alpha so native GDI/DirectUIHWND content
                // (whose 4th byte is 0x00 under PrintWindow) renders fully opaque in WPF.
                BitmapSource bitmap = BitmapSource.Create(
                    dstWidth,
                    dstHeight,
                    96.0,
                    96.0,
                    PixelFormats.Bgr32,
                    null,
                    managedPixels,
                    stride);
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (dstDc != IntPtr.Zero && prevDstObj != IntPtr.Zero && prevDstObj != GdiError)
                {
                    NativeMethods.SelectObject(dstDc, prevDstObj);
                }

                if (dstBitmap != IntPtr.Zero)
                {
                    NativeMethods.DeleteObject(dstBitmap);
                }

                if (dstDc != IntPtr.Zero)
                {
                    NativeMethods.DeleteDC(dstDc);
                }

                if (srcDc != IntPtr.Zero && prevSrcObj != IntPtr.Zero && prevSrcObj != GdiError)
                {
                    NativeMethods.SelectObject(srcDc, prevSrcObj);
                }

                if (srcBitmap != IntPtr.Zero)
                {
                    NativeMethods.DeleteObject(srcBitmap);
                }

                if (srcDc != IntPtr.Zero)
                {
                    NativeMethods.DeleteDC(srcDc);
                }

                if (screenDc != IntPtr.Zero)
                {
                    NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        public static bool AreClientAreaAnimationsEnabled() => SystemParameters.ClientAreaAnimation;

        private static MonitorMetrics GetMonitorMetricsFromHandle(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero)
            {
                hMonitor = NativeMethods.MonitorFromPoint(
                    new POINT(0, 0),
                    NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            }

            if (hMonitor != IntPtr.Zero)
            {
                var info = new MONITORINFO
                {
                    cbSize = (uint)Marshal.SizeOf<MONITORINFO>()
                };

                if (NativeMethods.GetMonitorInfoW(hMonitor, ref info))
                {
                    GetMonitorDpiSafe(hMonitor, out uint dpiX, out uint dpiY);
                    var monitorRect = new PhysicalRect(
                        info.rcMonitor.Left,
                        info.rcMonitor.Top,
                        info.rcMonitor.Right,
                        info.rcMonitor.Bottom);
                    var workRect = new PhysicalRect(
                        info.rcWork.Left,
                        info.rcWork.Top,
                        info.rcWork.Right,
                        info.rcWork.Bottom);
                    return new MonitorMetrics(hMonitor, monitorRect, workRect, dpiX, dpiY);
                }
            }

            int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            if (width <= 0) width = 1920;
            if (height <= 0) height = 1080;

            var fallback = new PhysicalRect(0, 0, width, height);
            return new MonitorMetrics(hMonitor, fallback, fallback, 96u, 96u);
        }

        private static void GetMonitorDpiSafe(IntPtr hMonitor, out uint dpiX, out uint dpiY)
        {
            dpiX = 96u;
            dpiY = 96u;

            if (_shcoreDpiUnavailable || hMonitor == IntPtr.Zero)
            {
                return;
            }

            try
            {
                int hr = NativeMethods.GetDpiForMonitor(
                    hMonitor,
                    NativeMethods.MDT_EFFECTIVE_DPI,
                    out uint rawX,
                    out uint rawY);
                if (hr == 0 && rawX > 0 && rawY > 0)
                {
                    dpiX = rawX;
                    dpiY = rawY;
                }
            }
            catch (DllNotFoundException)
            {
                _shcoreDpiUnavailable = true;
            }
            catch (EntryPointNotFoundException)
            {
                _shcoreDpiUnavailable = true;
            }
            catch
            {
                // Keep 96 DPI fallback safely.
            }
        }

        private static bool IsWindowCloaked(IntPtr hwnd)
        {
            if (_dwmCloakUnavailable || hwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                int hr = NativeMethods.DwmGetWindowAttribute(
                    hwnd,
                    NativeMethods.DWMWA_CLOAKED,
                    out int cloaked,
                    sizeof(int));
                return hr == 0 && cloaked != 0;
            }
            catch (DllNotFoundException)
            {
                _dwmCloakUnavailable = true;
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                _dwmCloakUnavailable = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool ContainsHwnd(IReadOnlyCollection<IntPtr>? collection, IntPtr hwnd)
        {
            if (collection == null || collection.Count == 0)
            {
                return false;
            }

            if (collection is HashSet<IntPtr> set)
            {
                return set.Contains(hwnd);
            }

            foreach (IntPtr item in collection)
            {
                if (item == hwnd)
                {
                    return true;
                }
            }

            return false;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static BITMAPINFO CreateTopDown32BppBitmapInfo(int width, int height)
        {
            return new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = 0
                }
            };
        }

        private sealed class OverlayHookState
        {
            private HwndSource? _hwndSource;
            private bool _hookAttached;
            private bool _sourceInitializedSubscribed;
            private bool _closedSubscribed;

            public void Attach(Window window)
            {
                if (!_closedSubscribed)
                {
                    window.Closed += OnWindowClosed;
                    _closedSubscribed = true;
                }

                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    ApplyToHandle(hwnd);
                    return;
                }

                if (!_sourceInitializedSubscribed)
                {
                    window.SourceInitialized += OnSourceInitialized;
                    _sourceInitializedSubscribed = true;
                }
            }

            private void OnSourceInitialized(object? sender, EventArgs e)
            {
                if (sender is not Window window)
                {
                    return;
                }

                if (_sourceInitializedSubscribed)
                {
                    window.SourceInitialized -= OnSourceInitialized;
                    _sourceInitializedSubscribed = false;
                }

                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    ApplyToHandle(hwnd);
                }
            }

            private void ApplyToHandle(IntPtr hwnd)
            {
                long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                long updated = (exStyle
                                | NativeMethods.WS_EX_NOACTIVATE
                                | NativeMethods.WS_EX_TRANSPARENT
                                | NativeMethods.WS_EX_TOOLWINDOW)
                               & ~NativeMethods.WS_EX_APPWINDOW;

                if (updated != exStyle)
                {
                    NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(updated));
                    NativeMethods.SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        0,
                        0,
                        0,
                        0,
                        NativeMethods.SWP_NOMOVE
                        | NativeMethods.SWP_NOSIZE
                        | NativeMethods.SWP_NOZORDER
                        | NativeMethods.SWP_NOACTIVATE
                        | NativeMethods.SWP_NOOWNERZORDER
                        | NativeMethods.SWP_FRAMECHANGED);
                }

                if (!_hookAttached)
                {
                    HwndSource? source = HwndSource.FromHwnd(hwnd);
                    if (source != null)
                    {
                        source.AddHook(WndProcHook);
                        _hwndSource = source;
                        _hookAttached = true;
                    }
                }
            }

            private void OnWindowClosed(object? sender, EventArgs e)
            {
                if (sender is Window window)
                {
                    if (_sourceInitializedSubscribed)
                    {
                        window.SourceInitialized -= OnSourceInitialized;
                        _sourceInitializedSubscribed = false;
                    }

                    if (_closedSubscribed)
                    {
                        window.Closed -= OnWindowClosed;
                        _closedSubscribed = false;
                    }

                    OverlayStates.Remove(window);
                }

                if (_hookAttached && _hwndSource != null)
                {
                    try
                    {
                        _hwndSource.RemoveHook(WndProcHook);
                    }
                    catch
                    {
                        // Ignore if HwndSource was already disposed during teardown.
                    }

                    _hwndSource = null;
                    _hookAttached = false;
                }
            }

            private static IntPtr WndProcHook(
                IntPtr hwnd,
                int msg,
                IntPtr wParam,
                IntPtr lParam,
                ref bool handled)
            {
                if ((uint)msg == NativeMethods.WM_MOUSEACTIVATE)
                {
                    handled = true;
                    return new IntPtr(NativeMethods.MA_NOACTIVATE);
                }

                return IntPtr.Zero;
            }
        }
    }
}
