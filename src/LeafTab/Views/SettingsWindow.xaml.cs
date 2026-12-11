using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LeafTab.Interop;
using LeafTab.Services;
using LeafTab.Shared;
using LeafTab.ViewModels;

namespace LeafTab.Views
{
    public partial class SettingsWindow : Window
    {
        private static SettingsWindow? s_activeInstance;

        private readonly AppConfigStore _store;
        private readonly SettingsViewModel _viewModel;
        private readonly DispatcherTimer _saveFeedbackTimer;
        private string _lastVisibleSection = "general";

        private Action? _onOpenUpdateDialog;
        private Action<string>? _onNavigateToFolder;
        private Action<string>? _onRevealFile;
        private Action<string>? _onStatusMessage;

        internal SettingsWindow(
            AppConfigStore? store = null,
            Action? onOpenUpdateDialog = null,
            Action<string>? onNavigateToFolder = null,
            Action<string>? onRevealFile = null,
            Func<bool, (bool Ok, string Message)>? onSetDefaultExplorer = null,
            Action<string>? onStatusMessage = null)
        {
            _store = store ?? AppConfigStore.Current;
            _onOpenUpdateDialog = onOpenUpdateDialog;
            _onNavigateToFolder = onNavigateToFolder;
            _onRevealFile = onRevealFile;
            _onStatusMessage = onStatusMessage;

            _viewModel = new SettingsViewModel(_store, onSetDefaultExplorer, onStatusMessage);
            _viewModel.SaveFeedbackRequested += ShowSaveFeedback;

            _saveFeedbackTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(1800)
            };
            _saveFeedbackTimer.Tick += (_, _) =>
            {
                _saveFeedbackTimer.Stop();
                FadeSaveFeedbackOut();
            };

            InitializeComponent();
            DataContext = _viewModel;

            SourceInitialized += OnSourceInitialized;
            Loaded += OnWindowLoaded;
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewMouseDown += OnPreviewMouseDown;
            Closed += OnWindowClosed;
        }

        internal static void ShowOrActivate(
            Window owner,
            AppConfigStore? store = null,
            Action? onOpenUpdateDialog = null,
            Action<string>? onNavigateToFolder = null,
            Action<string>? onRevealFile = null,
            Func<bool, (bool Ok, string Message)>? onSetDefaultExplorer = null,
            Action<string>? onStatusMessage = null)
        {
            if (s_activeInstance != null)
            {
                s_activeInstance.UpdateCallbacks(
                    onOpenUpdateDialog,
                    onNavigateToFolder,
                    onRevealFile,
                    onSetDefaultExplorer,
                    onStatusMessage);
                s_activeInstance._viewModel.RefreshLiveStates();

                if (s_activeInstance.WindowState == WindowState.Minimized)
                    s_activeInstance.WindowState = WindowState.Normal;

                if (!s_activeInstance.IsVisible)
                    s_activeInstance.Show();

                s_activeInstance.Activate();
                s_activeInstance.Focus();
                return;
            }

            var window = new SettingsWindow(
                store,
                onOpenUpdateDialog,
                onNavigateToFolder,
                onRevealFile,
                onSetDefaultExplorer,
                onStatusMessage);

            if (owner != null && owner.IsLoaded)
            {
                window.Owner = owner;
            }

            s_activeInstance = window;
            window.Show();
            window.Activate();
        }

        internal void UpdateCallbacks(
            Action? onOpenUpdateDialog,
            Action<string>? onNavigateToFolder,
            Action<string>? onRevealFile,
            Func<bool, (bool Ok, string Message)>? onSetDefaultExplorer,
            Action<string>? onStatusMessage)
        {
            _onOpenUpdateDialog = onOpenUpdateDialog;
            _onNavigateToFolder = onNavigateToFolder;
            _onRevealFile = onRevealFile;
            _onStatusMessage = onStatusMessage;
            _viewModel.UpdateCallbacks(onSetDefaultExplorer, onStatusMessage);
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && Environment.OSVersion.Version.Build >= 22000)
                {
                    int pref = NativeMethods.DWMWCP_ROUND;
                    NativeMethods.DwmSetWindowAttribute(
                        hwnd,
                        NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                        ref pref,
                        sizeof(int));
                }
            }
            catch
            {
            }
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            SyncChevronAngleImmediate(HealthChevronPath, _viewModel.IsHealthPanelExpanded);
            SyncChevronAngleImmediate(UpdateChevronPath, _viewModel.IsUpdateSectionExpanded);
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _saveFeedbackTimer.Stop();
            _viewModel.SaveFeedbackRequested -= ShowSaveFeedback;
            _viewModel.Dispose();

            if (ReferenceEquals(s_activeInstance, this))
                s_activeInstance = null;

            // Ensure any debounced slider edits flush to disk cleanly on close.
            try { _store.Flush(); } catch { }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
            WindowState = WindowState.Minimized;

        private void CloseButton_Click(object sender, RoutedEventArgs e) =>
            Close();

        private void NavButton_Checked(object sender, RoutedEventArgs e)
        {
            if (PaneGeneral == null || sender is not RadioButton rb)
                return;

            string section = rb.Tag as string ?? "general";
            bool changed = !string.Equals(_lastVisibleSection, section, StringComparison.Ordinal);
            ApplySelectedCategory(section, animate: changed && IsLoaded);
        }

        private void ApplySelectedCategory(string section, bool animate)
        {
            _lastVisibleSection = section;
            _viewModel.ActiveSection = section;

            PaneGeneral.Visibility = section == "general" ? Visibility.Visible : Visibility.Collapsed;
            PaneIntegration.Visibility = section == "integration" ? Visibility.Visible : Visibility.Collapsed;
            PaneSearch.Visibility = section == "search" ? Visibility.Visible : Visibility.Collapsed;
            PanePreview.Visibility = section == "preview" ? Visibility.Visible : Visibility.Collapsed;
            PaneShortcuts.Visibility = section == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;
            PaneAbout.Visibility = section == "about" ? Visibility.Visible : Visibility.Collapsed;

            if (section == "integration")
                _viewModel.RefreshHealthSnapshot();
            else if (section == "search")
                _viewModel.RefreshEverythingStatus(emitFeedback: false);

            ContentScrollViewer?.ScrollToTop();

            FrameworkElement? targetPane = section switch
            {
                "integration" => PaneIntegration,
                "search" => PaneSearch,
                "preview" => PanePreview,
                "shortcuts" => PaneShortcuts,
                "about" => PaneAbout,
                _ => PaneGeneral
            };

            if (targetPane != null)
            {
                AnimateTabPageEntrance(targetPane, animate);
            }
        }

        private static void AnimateTabPageEntrance(FrameworkElement pane, bool animate)
        {
            TranslateTransform translate = EnsureTranslateTransform(pane);
            pane.BeginAnimation(OpacityProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);

            if (!animate || !TabDragWin32Helper.AreClientAreaAnimationsEnabled())
            {
                pane.Opacity = 1.0;
                translate.Y = 0.0;
                return;
            }

            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var fadeIn = new DoubleAnimation(0.0, 1.0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            var slideUp = new DoubleAnimation(12.0, 0.0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };

            pane.Opacity = 1.0;
            translate.Y = 0.0;
            pane.BeginAnimation(OpacityProperty, fadeIn);
            translate.BeginAnimation(TranslateTransform.YProperty, slideUp);
        }

        private void ToggleHealthPanelButton_Click(object sender, RoutedEventArgs e)
        {
            bool nextExpanded = !_viewModel.IsHealthPanelExpanded;
            _viewModel.IsHealthPanelExpanded = nextExpanded;
            AnimateCollapsibleSection(HealthDetailPanel, HealthChevronPath, nextExpanded);
        }

        private void RecheckEverythingButton_Click(object sender, RoutedEventArgs e) =>
            _viewModel.RefreshEverythingStatus(emitFeedback: true);

        private void ShortcutKeycapButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string actionId)
                _viewModel.ToggleShortcutRecording(actionId);
        }

        private void ResetSingleShortcutButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string actionId)
                _viewModel.ResetSingleShortcut(actionId);
        }

        private void ResetAllShortcutsButton_Click(object sender, RoutedEventArgs e) =>
            _viewModel.ResetAllShortcuts();

        private void ToggleUpdateSectionButton_Click(object sender, RoutedEventArgs e)
        {
            bool nextExpanded = !_viewModel.IsUpdateSectionExpanded;
            _viewModel.IsUpdateSectionExpanded = nextExpanded;
            AnimateCollapsibleSection(UpdateDetailPanel, UpdateChevronPath, nextExpanded);
        }

        private static void AnimateCollapsibleSection(FrameworkElement? panel, UIElement? chevron, bool isExpanded)
        {
            bool animationsEnabled = TabDragWin32Helper.AreClientAreaAnimationsEnabled();

            if (chevron != null)
            {
                RotateTransform rotate = EnsureRotateTransform(chevron);
                double currentAngle = rotate.Angle;
                double targetAngle = isExpanded ? 180.0 : 0.0;
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                rotate.Angle = targetAngle;

                if (animationsEnabled && Math.Abs(currentAngle - targetAngle) > 0.1)
                {
                    var rotAnim = new DoubleAnimation(currentAngle, targetAngle, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    };
                    rotate.BeginAnimation(RotateTransform.AngleProperty, rotAnim);
                }
            }

            if (panel != null)
            {
                TranslateTransform translate = EnsureTranslateTransform(panel);
                panel.BeginAnimation(OpacityProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);

                if (isExpanded && animationsEnabled)
                {
                    var duration = TimeSpan.FromMilliseconds(210);
                    var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

                    var fadeAnim = new DoubleAnimation(0.0, 1.0, duration)
                    {
                        EasingFunction = ease,
                        FillBehavior = FillBehavior.Stop
                    };
                    var slideAnim = new DoubleAnimation(-6.0, 0.0, duration)
                    {
                        EasingFunction = ease,
                        FillBehavior = FillBehavior.Stop
                    };

                    panel.Opacity = 1.0;
                    translate.Y = 0.0;
                    panel.BeginAnimation(OpacityProperty, fadeAnim);
                    translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
                }
                else
                {
                    panel.Opacity = 1.0;
                    translate.Y = 0.0;
                }
            }
        }

        private static void SyncChevronAngleImmediate(UIElement? chevron, bool isExpanded)
        {
            if (chevron == null)
                return;

            RotateTransform rotate = EnsureRotateTransform(chevron);
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = isExpanded ? 180.0 : 0.0;
        }

        private static TranslateTransform EnsureTranslateTransform(UIElement element)
        {
            if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
                return existing;

            var created = new TranslateTransform();
            element.RenderTransform = created;
            return created;
        }

        private static RotateTransform EnsureRotateTransform(UIElement element)
        {
            if (element.RenderTransform is RotateTransform existing && !existing.IsFrozen)
                return existing;

            var created = new RotateTransform();
            element.RenderTransform = created;
            return created;
        }

        private void CheckUpdatesNowButton_Click(object sender, RoutedEventArgs e)
        {
            if (_onOpenUpdateDialog != null)
            {
                _onOpenUpdateDialog();
                ShowSaveFeedback("✓ 正在打开检查更新窗口");
            }
            else
            {
                ShowSaveFeedback("✓ 当前模式暂不可检查更新");
            }
        }

        private void OpenRepoLink_Click(object sender, RoutedEventArgs e) =>
            OpenExternalUrl(_viewModel.RepositoryUrl, "已打开 GitHub 仓库");

        private void OpenReleasesLink_Click(object sender, RoutedEventArgs e) =>
            OpenExternalUrl(_viewModel.ReleasesUrl, "已打开版本更新日志");

        private void OpenLogsDirectoryButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string logDir = DiagnosticLog.DirectoryPath;
                Directory.CreateDirectory(logDir);
                if (_onNavigateToFolder != null)
                {
                    _onNavigateToFolder(logDir);
                }
                else
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{logDir}\"") { UseShellExecute = true });
                }
                ShowSaveFeedback("✓ 已打开诊断日志目录");
                _onStatusMessage?.Invoke($"已打开诊断日志目录：{logDir}");
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("settings-open-logs-failed", ex);
                ShowSaveFeedback("打开日志目录失败");
            }
        }

        private void RevealConfigFileButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string cfgPath = AppConfigService.ConfigFilePath;
                string? cfgDir = Path.GetDirectoryName(cfgPath);
                if (!string.IsNullOrEmpty(cfgDir))
                    Directory.CreateDirectory(cfgDir!);

                if (File.Exists(cfgPath))
                {
                    if (_onRevealFile != null)
                    {
                        _onRevealFile(cfgPath);
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{cfgPath}\"") { UseShellExecute = true });
                    }
                    ShowSaveFeedback("✓ 已定位配置文件");
                }
                else if (!string.IsNullOrEmpty(cfgDir))
                {
                    if (_onNavigateToFolder != null)
                    {
                        _onNavigateToFolder(cfgDir!);
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{cfgDir}\"") { UseShellExecute = true });
                    }
                    ShowSaveFeedback("✓ 已打开配置目录");
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("settings-reveal-config-failed", ex);
                ShowSaveFeedback("定位配置文件失败");
            }
        }

        private void OpenExternalUrl(string url, string feedbackText)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                ShowSaveFeedback("✓ " + feedbackText);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("settings-open-url-failed", ex);
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel.RecordingActionId != null)
            {
                e.Handled = true;
                Key key = e.Key == Key.System ? e.SystemKey : e.Key;

                if (key == Key.Escape)
                {
                    _viewModel.CancelShortcutRecording();
                    return;
                }

                if ((key == Key.Back || key == Key.Delete) && Keyboard.Modifiers == ModifierKeys.None)
                {
                    _viewModel.ClearRecordingShortcut();
                    return;
                }

                if (ShortcutConfigService.TryFormatKeyGesture(Keyboard.Modifiers, key, out string canonical))
                {
                    _viewModel.TryCommitRecordedShortcut(canonical);
                }
                return;
            }

            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel.RecordingActionId == null)
                return;

            if (e.OriginalSource is DependencyObject source && IsInsideShortcutKeycapButton(source))
                return;

            _viewModel.CancelShortcutRecording();
        }

        private static bool IsInsideShortcutKeycapButton(DependencyObject source)
        {
            DependencyObject? current = source;
            while (current != null)
            {
                if (current is Button btn && btn.Tag is string tag &&
                    !string.IsNullOrEmpty(ShortcutConfigService.GetDefaultGestureText(tag)))
                {
                    return true;
                }
                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void ShowSaveFeedback(string text)
        {
            if (SaveFeedbackText == null)
                return;

            SaveFeedbackText.BeginAnimation(OpacityProperty, null);
            SaveFeedbackText.Text = text;
            SaveFeedbackText.Opacity = 1.0;

            _saveFeedbackTimer.Stop();
            _saveFeedbackTimer.Start();
        }

        private void FadeSaveFeedbackOut()
        {
            if (SaveFeedbackText == null)
                return;

            var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            SaveFeedbackText.BeginAnimation(OpacityProperty, fade);
        }
    }
}
