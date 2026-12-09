using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LeafTab.Interop;

namespace LeafTab.Views
{
    public partial class EdgeSnapPreviewWindow : Window
    {
        private const double ShowDurationMs = 140.0;
        private const double HideDurationMs = 120.0;

        private static readonly CubicEase s_cubicOutEase = CreateFrozenCubicOut();

        private IntPtr _hwnd;
        private bool _isClosed;
        private bool _isSyncingDpi;
        private int _animGeneration;
        private PhysicalRect _lastBoundsPx;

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

        public EdgeSnapSide CurrentSide { get; private set; } = EdgeSnapSide.None;

        public EdgeSnapPreviewWindow()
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
            if (_isClosed || _isSyncingDpi || !IsVisible || _lastBoundsPx.IsEmpty)
                return;

            _isSyncingDpi = true;
            try
            {
                double scaleX = newDpi.DpiScaleX > 0.01 ? newDpi.DpiScaleX : 1.0;
                double scaleY = newDpi.DpiScaleY > 0.01 ? newDpi.DpiScaleY : 1.0;
                Width = Math.Max(120.0, _lastBoundsPx.Width / scaleX);
                Height = Math.Max(120.0, _lastBoundsPx.Height / scaleY);

                IntPtr hwnd = WindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    TabDragWin32Helper.SetWindowBoundsPxNoActivate(hwnd, _lastBoundsPx, topmost: true);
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
            _animGeneration++;
            base.OnClosed(e);
        }

        public void ShowSnap(EdgeSnapSide side, PhysicalRect targetHalfWorkAreaPx)
        {
            if (_isClosed)
                return;

            if (side == EdgeSnapSide.None || targetHalfWorkAreaPx.IsEmpty)
            {
                HideSnap();
                return;
            }

            bool wasVisibleSameSide = IsVisible && CurrentSide == side;
            bool boundsChanged =
                _lastBoundsPx.Left != targetHalfWorkAreaPx.Left ||
                _lastBoundsPx.Top != targetHalfWorkAreaPx.Top ||
                _lastBoundsPx.Right != targetHalfWorkAreaPx.Right ||
                _lastBoundsPx.Bottom != targetHalfWorkAreaPx.Bottom;

            _animGeneration++;
            CurrentSide = side;
            _lastBoundsPx = targetHalfWorkAreaPx;
            SnapHintText.Text = side == EdgeSnapSide.Left ? "松开贴合左半屏" : "松开贴合右半屏";

            if (!IsVisible)
            {
                DpiScale preDpi = VisualTreeHelper.GetDpi(this);
                double scaleX = preDpi.DpiScaleX > 0.01 ? preDpi.DpiScaleX : 1.0;
                double scaleY = preDpi.DpiScaleY > 0.01 ? preDpi.DpiScaleY : 1.0;

                Left = targetHalfWorkAreaPx.Left / scaleX;
                Top = targetHalfWorkAreaPx.Top / scaleY;
                Width = Math.Max(120.0, targetHalfWorkAreaPx.Width / scaleX);
                Height = Math.Max(120.0, targetHalfWorkAreaPx.Height / scaleY);
                Show();
            }

            if (!wasVisibleSameSide || boundsChanged)
            {
                SyncLogicalSizeAndApplyBoundsPx(targetHalfWorkAreaPx);
            }

            if (wasVisibleSameSide)
            {
                // Ensure any interrupted fade-out recovers cleanly to full visibility
                if (SnapFrameHost.Opacity < 0.99)
                {
                    AnimateVisibility(show: true, generation: _animGeneration);
                }
                return;
            }

            AnimateVisibility(show: true, generation: _animGeneration);
        }

        public void HideSnap()
        {
            if (_isClosed)
                return;

            int gen = ++_animGeneration;
            CurrentSide = EdgeSnapSide.None;
            _lastBoundsPx = default;

            if (!IsVisible)
                return;

            AnimateVisibility(show: false, generation: gen);
        }

        private void SyncLogicalSizeAndApplyBoundsPx(PhysicalRect boundsPx)
        {
            if (_isClosed || boundsPx.IsEmpty)
                return;

            IntPtr hwnd = WindowHandle;
            if (hwnd == IntPtr.Zero)
                return;

            _isSyncingDpi = true;
            try
            {
                TabDragWin32Helper.SetWindowBoundsPxNoActivate(hwnd, boundsPx, topmost: true);

                // Re-read the window's active DPI after SetWindowPos (which may have crossed into a new DPI monitor)
                DpiScale activeDpi = VisualTreeHelper.GetDpi(this);
                double scaleX = activeDpi.DpiScaleX > 0.01 ? activeDpi.DpiScaleX : 1.0;
                double scaleY = activeDpi.DpiScaleY > 0.01 ? activeDpi.DpiScaleY : 1.0;

                double logicalW = Math.Max(120.0, boundsPx.Width / scaleX);
                double logicalH = Math.Max(120.0, boundsPx.Height / scaleY);
                if (Math.Abs(Width - logicalW) > 0.5) Width = logicalW;
                if (Math.Abs(Height - logicalH) > 0.5) Height = logicalH;

                if (TabDragWin32Helper.TryGetWindowRectPx(hwnd, out PhysicalRect currentPx) &&
                    (currentPx.Left != boundsPx.Left || currentPx.Top != boundsPx.Top ||
                     currentPx.Right != boundsPx.Right || currentPx.Bottom != boundsPx.Bottom))
                {
                    TabDragWin32Helper.SetWindowBoundsPxNoActivate(hwnd, boundsPx, topmost: true);
                }
            }
            finally
            {
                _isSyncingDpi = false;
            }
        }

        private void AnimateVisibility(bool show, int generation)
        {
            bool useAnim = TabDragWin32Helper.AreClientAreaAnimationsEnabled();
            if (!useAnim)
            {
                SnapFrameHost.BeginAnimation(OpacityProperty, null);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);

                SnapFrameHost.Opacity = show ? 1.0 : 0.0;
                SnapScaleTransform.ScaleX = show ? 1.0 : 0.96;
                SnapScaleTransform.ScaleY = show ? 1.0 : 0.96;

                if (!show && IsVisible)
                {
                    Hide();
                }
                return;
            }

            if (show)
            {
                var duration = TimeSpan.FromMilliseconds(ShowDurationMs);
                var fadeIn = new DoubleAnimation(SnapFrameHost.Opacity, 1.0, duration)
                {
                    EasingFunction = s_cubicOutEase
                };
                var scaleX = new DoubleAnimation(0.96, 1.0, duration)
                {
                    EasingFunction = s_cubicOutEase
                };
                var scaleY = new DoubleAnimation(0.96, 1.0, duration)
                {
                    EasingFunction = s_cubicOutEase
                };

                SnapFrameHost.BeginAnimation(OpacityProperty, fadeIn);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
            }
            else
            {
                var duration = TimeSpan.FromMilliseconds(HideDurationMs);
                var fadeOut = new DoubleAnimation(SnapFrameHost.Opacity, 0.0, duration)
                {
                    EasingFunction = s_cubicOutEase
                };
                fadeOut.Completed += (_, _) =>
                {
                    if (!_isClosed && generation == _animGeneration && CurrentSide == EdgeSnapSide.None && IsVisible)
                    {
                        Hide();
                    }
                };
                var scaleX = new DoubleAnimation(SnapScaleTransform.ScaleX, 0.97, duration)
                {
                    EasingFunction = s_cubicOutEase
                };
                var scaleY = new DoubleAnimation(SnapScaleTransform.ScaleY, 0.97, duration)
                {
                    EasingFunction = s_cubicOutEase
                };

                SnapFrameHost.BeginAnimation(OpacityProperty, fadeOut);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
                SnapScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
            }
        }

        private static CubicEase CreateFrozenCubicOut()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }
    }
}
