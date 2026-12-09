using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using LeafTab.Controls;
using LeafTab.Interop;

namespace LeafTab.Views
{
    public enum TabPreviewVisualMode
    {
        Card = 0,
        MergeCapsule = 1
    }

    public partial class TabDragPreviewWindow : Window
    {
        private const double CardWidthDip = 300.0;
        private const double CardHeightDip = 195.0;
        private const double CapsuleWidthDip = 184.0;
        private const double CapsuleHeightDip = 36.0;

        private const double ShadowPadLeftDip = 22.0;
        private const double ShadowPadTopDip = 16.0;
        private const double ShadowPadRightDip = 22.0;
        private const double ShadowPadBottomDip = 26.0;

        private const double OuterWidthDip = CardWidthDip + ShadowPadLeftDip + ShadowPadRightDip;
        private const double OuterHeightDip = CardHeightDip + ShadowPadTopDip + ShadowPadBottomDip;

        private const double MorphDurationMs = 140.0;
        private const double FlyBackDurationMs = 160.0;

        private static readonly CubicEase s_cubicOutEase = CreateFrozenCubicOut();

        private IntPtr _hwnd;
        private bool _isClosed;
        private bool _isSyncingDpi;
        private bool _hasCursorPosition;
        private int _lastCursorXPx;
        private int _lastCursorYPx;
        private int _currentLeftPx;
        private int _currentTopPx;
        private bool _hasCurrentPosition;
        private double _grabOffsetRatioX = 0.35;

        // Fly-back state (CompositionTarget.Rendering driven for monitor-refresh-locked multi-DPI motion)
        private int _flyBackGeneration;
        private bool _isFlyingBack;
        private Stopwatch? _flyBackWatch;
        private int _flyBackStartLeftPx;
        private int _flyBackStartTopPx;
        private int _flyBackTargetLeftPx;
        private int _flyBackTargetTopPx;
        private Action? _flyBackOnCompleted;

        public IntPtr WindowHandle
        {
            get
            {
                if (_isClosed)
                    return IntPtr.Zero;

                if (_hwnd == IntPtr.Zero)
                    _hwnd = new WindowInteropHelper(this).Handle;

                return _hwnd;
            }
        }

        public TabPreviewVisualMode CurrentMode { get; private set; } = TabPreviewVisualMode.Card;

        public TabDragPreviewWindow()
        {
            InitializeComponent();
            TabDragWin32Helper.ApplyOverlayNoActivateClickThrough(this);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            if (_isClosed || _isSyncingDpi)
                return;

            _isSyncingDpi = true;
            try
            {
                // Keep logical outer size invariant so PerMonitorV2 WM_DPICHANGED never clips or oversizes the layered card
                Width = OuterWidthDip;
                Height = OuterHeightDip;

                if (IsVisible && !_isFlyingBack && _hasCursorPosition)
                {
                    IntPtr hwnd = WindowHandle;
                    if (hwnd != IntPtr.Zero)
                    {
                        double scaleX = newDpi.DpiScaleX > 0.01 ? newDpi.DpiScaleX : 1.0;
                        double scaleY = newDpi.DpiScaleY > 0.01 ? newDpi.DpiScaleY : 1.0;
                        (int leftPx, int topPx) = ComputeWindowTopLeftPx(_lastCursorXPx, _lastCursorYPx, scaleX, scaleY, CurrentMode);
                        _currentLeftPx = leftPx;
                        _currentTopPx = topPx;
                        _hasCurrentPosition = true;
                        TabDragWin32Helper.MoveWindowPositionPxNoActivate(hwnd, leftPx, topPx);
                    }
                }
            }
            finally
            {
                _isSyncingDpi = false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            CancelFlyBackAnimation();
            base.OnClosed(e);
        }

        public void ShowPreview(
            string title,
            ImageSource? icon,
            BitmapSource? thumbnail,
            string? pathSubtitle,
            TabPreviewVisualMode initialMode,
            int cursorScreenXPx,
            int cursorScreenYPx,
            double grabOffsetRatioX)
        {
            if (_isClosed)
                return;

            CancelFlyBackAnimation();

            string safeTitle = string.IsNullOrWhiteSpace(title) ? "文件夹" : title;
            PreviewTitleText.Text = safeTitle;
            FallbackTitleText.Text = safeTitle;
            FallbackPathText.Text = pathSubtitle ?? string.Empty;
            FallbackPathText.Visibility = string.IsNullOrWhiteSpace(pathSubtitle)
                ? Visibility.Collapsed
                : Visibility.Visible;

            PreviewIconImage.Source = icon;
            PreviewIconImage.Visibility = icon != null ? Visibility.Visible : Visibility.Collapsed;
            FallbackIconImage.Source = icon;
            FallbackIconImage.Visibility = icon != null ? Visibility.Visible : Visibility.Collapsed;

            if (thumbnail != null)
            {
                ThumbnailImage.Source = thumbnail;
                ThumbnailImage.Visibility = Visibility.Visible;
                FallbackCardPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                ThumbnailImage.Source = null;
                ThumbnailImage.Visibility = Visibility.Collapsed;
                FallbackCardPanel.Visibility = Visibility.Visible;
            }

            _grabOffsetRatioX = Clamp(grabOffsetRatioX, 0.12, 0.78);
            _lastCursorXPx = cursorScreenXPx;
            _lastCursorYPx = cursorScreenYPx;
            _hasCursorPosition = true;

            RootFadeContainer.BeginAnimation(OpacityProperty, null);
            RootFadeContainer.Opacity = 1.0;
            RootScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            RootScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootScaleTransform.ScaleX = 1.0;
            RootScaleTransform.ScaleY = 1.0;

            SetVisualModeCore(initialMode, animate: false, repositionAfter: false);

            (double preScaleX, double preScaleY) = GetActiveWindowDpiScale();
            (int initLeftPx, int initTopPx) = ComputeWindowTopLeftPx(cursorScreenXPx, cursorScreenYPx, preScaleX, preScaleY, CurrentMode);

            if (!IsVisible)
            {
                Width = OuterWidthDip;
                Height = OuterHeightDip;
                Left = initLeftPx / preScaleX;
                Top = initTopPx / preScaleY;
                Show();
            }

            // Re-read active DPI after Show() (may have moved to secondary monitor and fired WM_DPICHANGED)
            Width = OuterWidthDip;
            Height = OuterHeightDip;
            (double activeScaleX, double activeScaleY) = GetActiveWindowDpiScale();
            (int leftPx, int topPx) = ComputeWindowTopLeftPx(cursorScreenXPx, cursorScreenYPx, activeScaleX, activeScaleY, CurrentMode);
            _currentLeftPx = leftPx;
            _currentTopPx = topPx;
            _hasCurrentPosition = true;

            IntPtr hwnd = WindowHandle;
            if (hwnd != IntPtr.Zero)
            {
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(hwnd, leftPx, topPx);
            }
        }

        public void UpdateCursorPositionPx(int cursorScreenXPx, int cursorScreenYPx)
        {
            if (_isClosed || _isFlyingBack)
                return;

            _lastCursorXPx = cursorScreenXPx;
            _lastCursorYPx = cursorScreenYPx;
            _hasCursorPosition = true;

            (double scaleX, double scaleY) = GetActiveWindowDpiScale();
            (int leftPx, int topPx) = ComputeWindowTopLeftPx(cursorScreenXPx, cursorScreenYPx, scaleX, scaleY, CurrentMode);
            _currentLeftPx = leftPx;
            _currentTopPx = topPx;
            _hasCurrentPosition = true;

            IntPtr hwnd = WindowHandle;
            if (hwnd != IntPtr.Zero)
            {
                // Move with SWP_NOSIZE so WPF owns the AllowsTransparency surface size across PerMonitorV2 DPI transitions
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(hwnd, leftPx, topPx);
            }
        }

        public void SetVisualMode(TabPreviewVisualMode mode, bool animate = true)
        {
            if (_isClosed)
                return;

            SetVisualModeCore(mode, animate, repositionAfter: true);
        }

        public void FlyBackAndHide(PhysicalRect targetRectPx, Action? onCompleted = null)
        {
            if (_isClosed)
            {
                onCompleted?.Invoke();
                return;
            }

            CancelFlyBackAnimation();

            IntPtr hwnd = WindowHandle;
            if (!IsVisible || hwnd == IntPtr.Zero || targetRectPx.IsEmpty || !TabDragWin32Helper.AreClientAreaAnimationsEnabled())
            {
                HideImmediate();
                onCompleted?.Invoke();
                return;
            }

            (double scaleX, double scaleY) = GetActiveWindowDpiScale();
            if (TabDragWin32Helper.TryGetWindowRectPx(hwnd, out PhysicalRect liveRect))
            {
                _flyBackStartLeftPx = liveRect.Left;
                _flyBackStartTopPx = liveRect.Top;
            }
            else if (_hasCurrentPosition)
            {
                _flyBackStartLeftPx = _currentLeftPx;
                _flyBackStartTopPx = _currentTopPx;
            }
            else
            {
                HideImmediate();
                onCompleted?.Invoke();
                return;
            }

            _flyBackTargetLeftPx = targetRectPx.Left - (int)Math.Round(ShadowPadLeftDip * scaleX);
            _flyBackTargetTopPx = targetRectPx.Top - (int)Math.Round(ShadowPadTopDip * scaleY);
            _flyBackOnCompleted = onCompleted;
            _flyBackGeneration++;
            _isFlyingBack = true;
            _flyBackWatch = Stopwatch.StartNew();

            CompositionTarget.Rendering += OnFlyBackRendering;
        }

        public void HideImmediate()
        {
            CancelFlyBackAnimation();
            _hasCursorPosition = false;
            _hasCurrentPosition = false;

            if (_isClosed)
                return;

            RootFadeContainer.BeginAnimation(OpacityProperty, null);
            RootFadeContainer.Opacity = 1.0;
            RootScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            RootScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootScaleTransform.ScaleX = 1.0;
            RootScaleTransform.ScaleY = 1.0;

            if (IsVisible)
            {
                Hide();
            }
        }

        private void SetVisualModeCore(TabPreviewVisualMode mode, bool animate, bool repositionAfter)
        {
            bool isCapsule = mode == TabPreviewVisualMode.MergeCapsule;
            CurrentMode = mode;

            double targetWidth = isCapsule ? CapsuleWidthDip : CardWidthDip;
            double targetHeight = isCapsule ? CapsuleHeightDip : CardHeightDip;
            double targetThumbOpacity = isCapsule ? 0.0 : 1.0;

            ModeBadgeText.Text = isCapsule ? "合并" : "新窗口";
            PreviewShellBorder.BorderBrush = isCapsule
                ? UiBrushes.Get(Color.FromArgb(0x99, 0x00, 0x7A, 0xFF))
                : UiBrushes.Get(Color.FromArgb(0x2A, 0x0F, 0x17, 0x2A));
            HeaderSurface.Background = isCapsule
                ? UiBrushes.Get(Color.FromArgb(0xF5, 0xF4, 0xF9, 0xFF))
                : UiBrushes.Get(Color.FromArgb(0xCC, 0xDE, 0xE8, 0xF5));
            HeaderSurface.BorderThickness = isCapsule
                ? new Thickness(0)
                : new Thickness(0, 0, 0, 1);

            bool useAnim = animate && IsVisible && TabDragWin32Helper.AreClientAreaAnimationsEnabled();
            if (useAnim)
            {
                var duration = TimeSpan.FromMilliseconds(MorphDurationMs);
                PreviewShellBorder.BeginAnimation(WidthProperty, new DoubleAnimation(targetWidth, duration)
                {
                    EasingFunction = s_cubicOutEase
                });
                PreviewShellBorder.BeginAnimation(HeightProperty, new DoubleAnimation(targetHeight, duration)
                {
                    EasingFunction = s_cubicOutEase
                });
                ThumbnailContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetThumbOpacity, TimeSpan.FromMilliseconds(105))
                {
                    EasingFunction = s_cubicOutEase
                });
            }
            else
            {
                PreviewShellBorder.BeginAnimation(WidthProperty, null);
                PreviewShellBorder.BeginAnimation(HeightProperty, null);
                ThumbnailContainer.BeginAnimation(OpacityProperty, null);
                PreviewShellBorder.Width = targetWidth;
                PreviewShellBorder.Height = targetHeight;
                ThumbnailContainer.Opacity = targetThumbOpacity;
            }

            if (repositionAfter && _hasCursorPosition && IsVisible)
            {
                UpdateCursorPositionPx(_lastCursorXPx, _lastCursorYPx);
            }
        }

        private (double ScaleX, double ScaleY) GetActiveWindowDpiScale()
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0.01 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0.01 ? dpi.DpiScaleY : 1.0;
            return (scaleX, scaleY);
        }

        private (int LeftPx, int TopPx) ComputeWindowTopLeftPx(
            int cursorScreenXPx,
            int cursorScreenYPx,
            double scaleX,
            double scaleY,
            TabPreviewVisualMode mode)
        {
            double leftPx;
            double topPx;

            if (mode == TabPreviewVisualMode.MergeCapsule)
            {
                double anchorXDip = Clamp(_grabOffsetRatioX, 0.15, 0.72) * CapsuleWidthDip;
                leftPx = cursorScreenXPx - (ShadowPadLeftDip + anchorXDip) * scaleX;
                // Hang compact merge capsule neatly below cursor so Row 0 ghost placeholder stays unobstructed
                topPx = cursorScreenYPx + (18.0 - ShadowPadTopDip) * scaleY;
            }
            else
            {
                double anchorXDip = Clamp(_grabOffsetRatioX, 0.12, 0.72) * CardWidthDip;
                leftPx = cursorScreenXPx - (ShadowPadLeftDip + anchorXDip) * scaleX;
                topPx = cursorScreenYPx - (ShadowPadTopDip + 18.0) * scaleY;
            }

            return ((int)Math.Round(leftPx), (int)Math.Round(topPx));
        }

        private void OnFlyBackRendering(object? sender, EventArgs e)
        {
            if (!_isFlyingBack || _isClosed || _flyBackWatch == null)
            {
                CancelFlyBackAnimation();
                return;
            }

            int gen = _flyBackGeneration;
            double rawT = _flyBackWatch.Elapsed.TotalMilliseconds / FlyBackDurationMs;
            double t = Clamp(rawT, 0.0, 1.0);
            double inv = 1.0 - t;
            double eased = 1.0 - (inv * inv * inv); // CubicOut

            int curLeft = (int)Math.Round(_flyBackStartLeftPx + (_flyBackTargetLeftPx - _flyBackStartLeftPx) * eased);
            int curTop = (int)Math.Round(_flyBackStartTopPx + (_flyBackTargetTopPx - _flyBackStartTopPx) * eased);
            _currentLeftPx = curLeft;
            _currentTopPx = curTop;

            IntPtr hwnd = WindowHandle;
            if (hwnd != IntPtr.Zero)
            {
                TabDragWin32Helper.MoveWindowPositionPxNoActivate(hwnd, curLeft, curTop);
            }

            RootFadeContainer.Opacity = Math.Max(0.0, 1.0 - eased);
            double scale = 1.0 - 0.14 * eased;
            RootScaleTransform.ScaleX = scale;
            RootScaleTransform.ScaleY = scale;

            if (t >= 1.0)
            {
                Action? callback = _flyBackOnCompleted;
                int expectedAfterCancel = gen + 1;
                CancelFlyBackAnimation();

                if (!_isClosed && _flyBackGeneration == expectedAfterCancel)
                {
                    _hasCursorPosition = false;
                    _hasCurrentPosition = false;
                    RootFadeContainer.Opacity = 1.0;
                    RootScaleTransform.ScaleX = 1.0;
                    RootScaleTransform.ScaleY = 1.0;
                    if (IsVisible)
                    {
                        Hide();
                    }
                    callback?.Invoke();
                }
            }
        }

        private void CancelFlyBackAnimation()
        {
            _flyBackGeneration++;
            if (_isFlyingBack)
            {
                _isFlyingBack = false;
                CompositionTarget.Rendering -= OnFlyBackRendering;
            }
            _flyBackWatch?.Stop();
            _flyBackWatch = null;
            _flyBackOnCompleted = null;
        }

        private static double Clamp(double value, double min, double max)
        {
            if (double.IsNaN(value)) return min;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static CubicEase CreateFrozenCubicOut()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }
    }
}
