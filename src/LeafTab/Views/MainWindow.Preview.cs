using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Shared;

namespace LeafTab.Views
{
    public partial class MainWindow
    {
        private const int RemotePreviewTimeoutMs = 3500;
        private const int PreviewSelectionDebounceMs = 70;
        private const int PreviewLoadingGraceMs = 120;
        private const int PreviewSidebarEntranceDurationMs = 220;
        private const double PreviewSidebarEntranceOffsetDip = 24.0;
        private const int PreviewFadeInDurationMs = 185;
        private const double PreviewFadeInOffsetDip = 7.0;
        private const int PreviewLruCacheCapacity = 12;

        private static readonly CubicEase s_previewFadeEase = CreateFrozenPreviewFadeEase();

        private readonly PreviewLruCache _previewCache = new PreviewLruCache(PreviewLruCacheCapacity);
        private bool? _previewMarkdownUserOverrideRaw;
        private bool _previewTextExpanded;
        private bool _previewHtmlShowSource;
        private bool _hasRenderedPreviewVisual;
        private int _previewSidebarAnimVersion;
        private int _previewBodyAnimVersion;

        internal PreviewLruCache PreviewCache => _previewCache;

        private void ClearPreviewCache() => _previewCache.Clear();

        private static CubicEase CreateFrozenPreviewFadeEase()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private void PreviewPaneButton_Click(object sender, RoutedEventArgs e)
        {
            TogglePreviewPane();
            _selectedTab?.BrowserHost.FocusNativeView();
        }

        private void PreviewCloseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_showPreviewPane)
            {
                TogglePreviewPane();
                _selectedTab?.BrowserHost.FocusNativeView();
            }
        }

        private void PreviewRawToggleButton_Click(object sender, RoutedEventArgs e)
        {
            FilePreviewData? current = _currentPreviewData;
            if (current != null)
            {
                switch (current.Kind)
                {
                    case FilePreviewKind.Markdown:
                        bool currentlyRaw = _previewMarkdownUserOverrideRaw
                            ?? (_previewMarkdownRawMode || current.MarkdownAutoRawFallback);
                        bool nextRaw = !currentlyRaw;
                        _previewMarkdownUserOverrideRaw = nextRaw;
                        if (!current.MarkdownAutoRawFallback)
                        {
                            _previewMarkdownRawMode = nextRaw;
                        }
                        RenderLoadedPreviewDataCore(current, current.HeaderIcon ?? PreviewHeaderIcon.Source, animateFadeIn: false);
                        break;

                    case FilePreviewKind.HtmlSummary:
                        _previewHtmlShowSource = !_previewHtmlShowSource;
                        RenderLoadedPreviewDataCore(current, current.HeaderIcon ?? PreviewHeaderIcon.Source, animateFadeIn: false);
                        break;

                    case FilePreviewKind.Text:
                        if (current.CanExpandTextPreview)
                        {
                            _previewTextExpanded = !_previewTextExpanded;
                            RenderLoadedPreviewDataCore(current, current.HeaderIcon ?? PreviewHeaderIcon.Source, animateFadeIn: false);
                        }
                        break;
                }
            }
            RestoreNativeFocusFromPreviewChrome(force: true);
        }

        private void PreviewGridSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (PreviewPaneColumn.Width.IsAbsolute && PreviewPaneColumn.Width.Value >= 220)
            {
                _previewPaneWidthDip = PreviewPaneColumn.Width.Value;
                ScheduleSessionSave();
            }
            _selectedTab?.BrowserHost.SyncBrowserRect();
            RestoreNativeFocusFromPreviewChrome(force: true);
        }

        private void PreviewSidebarBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled || IsInteractivePreviewSource(e.OriginalSource as DependencyObject))
                return;

            // A click on non-text preview content explicitly leaves the previous
            // editor. Handle it now, before a later input can choose another target.
            RestoreNativeFocusFromPreviewChrome(force: true);
        }

        private bool IsInteractivePreviewSource(DependencyObject? source)
        {
            for (DependencyObject? current = source; current != null && !ReferenceEquals(current, PreviewSidebarBorder);)
            {
                if (ReferenceEquals(current, PreviewTextBox) || ReferenceEquals(current, PreviewDocumentViewer) ||
                    current is ButtonBase || current is Thumb || current is ScrollBar) return true;
                current = current is FrameworkContentElement content ? content.Parent
                    : (current is Visual || current is System.Windows.Media.Media3D.Visual3D
                        ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current));
            }
            return false;
        }

        private void RestoreNativeFocusFromPreviewChrome(bool force = false)
        {
            if (!_isClosingWindow && !AddressTextBox.IsKeyboardFocusWithin && !SearchTextBox.IsKeyboardFocusWithin &&
                (force || !IsPreviewContentFocused()))
            {
                _selectedTab?.BrowserHost.FocusNativeView();
            }
        }

        private void PreviewOpenDefaultButton_Click(object sender, RoutedEventArgs e)
        {
            FilePreviewData? preview = _currentPreviewData;
            if (_selectedTab == null || preview == null || !preview.CanOpenWithDefaultApp ||
                string.IsNullOrWhiteSpace(preview.FilePath)) return;

            // A native selection can change between status refreshes.
            UpdateCommandBarAndStatus(computeBytes: true);
            if (!ReferenceEquals(preview, _currentPreviewData)) return;

            try
            {
                Process.Start(new ProcessStartInfo(preview.FilePath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetTransientStatus($"无法打开文件：{ex.Message}");
            }
        }

        internal void TogglePreviewPane()
        {
            _showPreviewPane = !_showPreviewPane;
            UpdatePreviewButtonVisual();

            foreach (ExplorerTabItem tab in _tabs)
            {
                tab.BrowserHost.SetPreviewPaneVisible(_showPreviewPane);
            }

            foreach (ExplorerBrowserHost prewarmed in _prewarmedThisPcHosts)
            {
                prewarmed.SetPreviewPaneVisible(_showPreviewPane);
            }

            ApplyPreviewPaneLayout();
            SetTransientStatus(_showPreviewPane ? "已开启右侧预览窗格" : "已关闭右侧预览窗格");
            ScheduleSessionSave();
        }

        private double ComputePreviewMaxWidth()
        {
            double refWidth = ContentSurfaceGrid.ActualWidth > 400 ? ContentSurfaceGrid.ActualWidth
                : (ActualWidth > 400 ? ActualWidth : (!double.IsNaN(Width) && Width > 400 ? Width : 1160));
            return Math.Max(220, Math.Min(refWidth * 0.55, refWidth - 330));
        }

        private void UpdatePreviewPaneWidthForAvailableSpace()
        {
            if (!_showPreviewPane) return;
            double maxWidth = ComputePreviewMaxWidth();
            PreviewPaneColumn.MaxWidth = maxWidth;
            PreviewPaneColumn.Width = new GridLength(Math.Max(220, Math.Min(_previewPaneWidthDip, maxWidth)));
        }

        private void ApplyPreviewPaneLayout()
        {
            bool wasSidebarVisible = PreviewSidebarBorder.Visibility == Visibility.Visible;

            if (_showPreviewPane)
            {
                PreviewGridSplitter.Visibility = Visibility.Visible;
                PreviewSidebarBorder.Visibility = Visibility.Visible;
                PreviewSplitterColumn.Width = new GridLength(5);
                PreviewPaneColumn.MinWidth = 220;

                double maxW = ComputePreviewMaxWidth();
                PreviewPaneColumn.MaxWidth = maxW;
                PreviewPaneColumn.Width = new GridLength(Math.Max(220, Math.Min(_previewPaneWidthDip, maxW)));

                _lastPreviewSelectionKey = string.Empty;
                _selectedTab?.BrowserHost.InvalidateSelectionCache();
            }
            else
            {
                _previewSidebarAnimVersion++;
                ResetPreviewElementMotion(PreviewSidebarBorder);

                CancelPendingPreviewLoad();
                _lastPreviewSelectionKey = string.Empty;
                ClearPreviewBodyContent();

                // Reset MinWidth/MaxWidth before setting Width=0 so Grid column collapses cleanly to zero width.
                PreviewPaneColumn.MinWidth = 0;
                PreviewPaneColumn.MaxWidth = double.PositiveInfinity;
                PreviewSplitterColumn.Width = new GridLength(0);
                PreviewPaneColumn.Width = new GridLength(0);
                PreviewGridSplitter.Visibility = Visibility.Collapsed;
                PreviewSidebarBorder.Visibility = Visibility.Collapsed;
            }

            ContentSurfaceGrid.UpdateLayout();
            _selectedTab?.BrowserHost.SyncBrowserRect();

            if (_isLoadedCompleted &&
                _showPreviewPane &&
                !wasSidebarVisible &&
                !_skipSessionPersistence &&
                TabDragWin32Helper.AreClientAreaAnimationsEnabled())
            {
                AnimatePreviewSidebarEntrance();
            }

            if (_showPreviewPane && _selectedTab != null)
            {
                UpdateCommandBarAndStatus(computeBytes: true);
            }
        }

        private static void ResetPreviewElementMotion(UIElement element)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;

            if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            {
                existing.BeginAnimation(TranslateTransform.XProperty, null);
                existing.BeginAnimation(TranslateTransform.YProperty, null);
                existing.X = 0.0;
                existing.Y = 0.0;
            }

            element.RenderTransform = null;
        }

        private void AnimatePreviewSidebarEntrance()
        {
            int animVersion = ++_previewSidebarAnimVersion;
            ResetPreviewElementMotion(PreviewSidebarBorder);

            var translate = new TranslateTransform(0.0, 0.0);
            PreviewSidebarBorder.RenderTransform = translate;

            var duration = TimeSpan.FromMilliseconds(PreviewSidebarEntranceDurationMs);
            var fadeAnim = new DoubleAnimation(0.0, 1.0, duration)
            {
                EasingFunction = s_previewFadeEase,
                FillBehavior = FillBehavior.Stop
            };
            var slideAnim = new DoubleAnimation(PreviewSidebarEntranceOffsetDip, 0.0, duration)
            {
                EasingFunction = s_previewFadeEase,
                FillBehavior = FillBehavior.Stop
            };
            slideAnim.Completed += (_, _) =>
            {
                if (animVersion == _previewSidebarAnimVersion)
                {
                    PreviewSidebarBorder.RenderTransform = null;
                }
            };

            PreviewSidebarBorder.BeginAnimation(UIElement.OpacityProperty, fadeAnim, HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.XProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        }

        private void CancelPendingPreviewLoad()
        {
            _previewRequestVersion++;
            CancellationTokenSource? active = _previewLoadCts;
            _previewLoadCts = null;
            if (active != null)
            {
                // 仅触发取消而不在此提前 Dispose，由 LoadAndRenderSingleItemPreviewCoreAsync 统一负责生命周期释放
                try { active.Cancel(); } catch { }
            }

            if (_isClosingWindow)
            {
                _previewCache.Clear();
            }
        }

        private void SetPreviewTextBoxContent(string? text)
        {
            PreviewTextBox.IsUndoEnabled = false;
            PreviewTextBox.Text = text ?? string.Empty;
            PreviewTextBox.ScrollToHome();
        }

        private void RevokeCurrentPreviewActionsForTransition()
        {
            _currentPreviewData = null;
            PreviewOpenDefaultButton.Visibility = Visibility.Collapsed;
            PreviewRawToggleButton.Visibility = Visibility.Collapsed;
        }

        private void ShowPreviewLoadingPlaceholder(string? displayName)
        {
            ClearPreviewBodyContent();
            PreviewHeaderTitle.Text = string.IsNullOrWhiteSpace(displayName) ? "预览" : displayName!;
            PreviewHeaderSubtitle.Text = string.Empty;
            PreviewEmptyText.Text = "正在加载预览…";
        }

        private void ClearPreviewBodyContent()
        {
            _currentPreviewData = null;
            _hasRenderedPreviewVisual = false;
            PreviewHeaderIcon.Source = null;
            PreviewHeaderTitle.Text = "预览";
            PreviewHeaderSubtitle.Text = "未选择任何项目";
            PreviewRawToggleButton.Visibility = Visibility.Collapsed;
            PreviewNoticeBanner.Visibility = Visibility.Collapsed;
            PreviewNoticeText.Text = string.Empty;
            PreviewDocumentViewer.Document = null;
            SetPreviewTextBoxContent(string.Empty);
            PreviewImageControl.Source = null;
            PreviewCardIcon.Source = null;
            PreviewMetadataRowsPanel.Children.Clear();
            PreviewCardNote.Text = string.Empty;
            PreviewCardNote.Visibility = Visibility.Collapsed;
            PreviewOpenDefaultButton.Content = "用默认程序打开";
            PreviewOpenDefaultButton.Visibility = Visibility.Collapsed;
            PreviewEmptyText.Text = "选择一个文件以预览内容";
            ShowPreviewBodyElement(PreviewEmptyPanel, animateFadeIn: false);
        }

        private void ShowPreviewBodyElement(UIElement activeElement, bool animateFadeIn = false)
        {
            bool hadPreviewTextFocus = PreviewTextBox.IsKeyboardFocusWithin || PreviewDocumentViewer.IsKeyboardFocusWithin;
            PreviewEmptyPanel.Visibility = ReferenceEquals(activeElement, PreviewEmptyPanel) ? Visibility.Visible : Visibility.Collapsed;
            PreviewDocumentViewer.Visibility = ReferenceEquals(activeElement, PreviewDocumentViewer) ? Visibility.Visible : Visibility.Collapsed;
            PreviewTextBox.Visibility = ReferenceEquals(activeElement, PreviewTextBox) ? Visibility.Visible : Visibility.Collapsed;
            PreviewImagePanel.Visibility = ReferenceEquals(activeElement, PreviewImagePanel) ? Visibility.Visible : Visibility.Collapsed;
            PreviewMetadataScroll.Visibility = ReferenceEquals(activeElement, PreviewMetadataScroll) ? Visibility.Visible : Visibility.Collapsed;

            int revealVersion = ++_previewBodyAnimVersion;
            ResetPreviewElementMotion(activeElement);

            if (animateFadeIn && !_skipSessionPersistence && TabDragWin32Helper.AreClientAreaAnimationsEnabled())
            {
                var translate = new TranslateTransform(0.0, 0.0);
                activeElement.RenderTransform = translate;

                var duration = TimeSpan.FromMilliseconds(PreviewFadeInDurationMs);
                var fade = new DoubleAnimation
                {
                    From = 0.0,
                    To = 1.0,
                    Duration = duration,
                    EasingFunction = s_previewFadeEase,
                    FillBehavior = FillBehavior.Stop
                };
                var slide = new DoubleAnimation
                {
                    From = PreviewFadeInOffsetDip,
                    To = 0.0,
                    Duration = duration,
                    EasingFunction = s_previewFadeEase,
                    FillBehavior = FillBehavior.Stop
                };
                slide.Completed += (_, _) =>
                {
                    if (revealVersion == _previewBodyAnimVersion)
                    {
                        activeElement.RenderTransform = null;
                    }
                };

                activeElement.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
                translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
            }

            if (hadPreviewTextFocus &&
                !(_selectedTab?.BrowserHost.IsNativeFocusInside() ?? false) &&
                !ReferenceEquals(activeElement, PreviewTextBox) &&
                !ReferenceEquals(activeElement, PreviewDocumentViewer) &&
                !AddressTextBox.IsKeyboardFocusWithin &&
                !SearchTextBox.IsKeyboardFocusWithin)
            {
                _selectedTab?.BrowserHost.FocusNativeView();
            }
        }

        private void RefreshPreviewPaneForSelection(
            SelectionStatusInfo sel,
            (string? FileSystemPath, string? DisplayName, bool IsFolder) single)
        {
            if (!_showPreviewPane || _isClosingWindow)
                return;

            string key;
            if (sel.SelectedItems <= 0)
            {
                key = "EMPTY";
            }
            else if (sel.SelectedItems > 1)
            {
                key = $"MULTI|{sel.SelectedItems}|{sel.SelectedSizeBytes}|{sel.HasSizedFileSelection}";
            }
            else
            {
                key = $"ONE|{single.FileSystemPath ?? string.Empty}|{single.DisplayName ?? string.Empty}|{single.IsFolder}";
            }

            if (string.Equals(key, _lastPreviewSelectionKey, StringComparison.Ordinal))
            {
                if (sel.SelectedItems <= 0)
                    PreviewHeaderIcon.Source = _selectedTab?.Icon;
                return;
            }

            _lastPreviewSelectionKey = key;
            _previewMarkdownUserOverrideRaw = null;
            _previewTextExpanded = false;
            _previewHtmlShowSource = false;
            CancelPendingPreviewLoad();

            if (sel.SelectedItems <= 0)
            {
                ClearPreviewBodyContent();
                PreviewHeaderIcon.Source = _selectedTab?.Icon;
                return;
            }

            if (sel.SelectedItems > 1)
            {
                ClearPreviewBodyContent();
                PreviewHeaderTitle.Text = $"已选择 {sel.SelectedItems} 个项目";
                PreviewHeaderSubtitle.Text = sel.HasSizedFileSelection
                    ? $"总大小 {PidlManager.FormatByteSize(sel.SelectedSizeBytes)}"
                    : "多项选择";
                PreviewEmptyText.Text = sel.HasSizedFileSelection
                    ? $"已选择 {sel.SelectedItems} 个项目（共 {PidlManager.FormatByteSize(sel.SelectedSizeBytes)}）"
                    : $"已选择 {sel.SelectedItems} 个项目";
                return;
            }

            // Revoke stale file data & action buttons immediately while keeping the prior preview body visible
            // during the 120 ms anti-flicker grace window so fast local/cached switches never flash empty.
            RevokeCurrentPreviewActionsForTransition();
            if (!_hasRenderedPreviewVisual)
            {
                PreviewHeaderTitle.Text = single.DisplayName ?? "预览";
                PreviewHeaderSubtitle.Text = string.Empty;
            }

            int requestVersion = _previewRequestVersion;
            var cts = new CancellationTokenSource();
            _previewLoadCts = cts;
            _ = LoadAndRenderSingleItemPreviewCoreAsync(
                single.FileSystemPath,
                single.DisplayName,
                single.IsFolder,
                requestVersion,
                cts,
                token => FilePreviewService.LoadPreviewAsync(
                    single.FileSystemPath, single.DisplayName, single.IsFolder, cancellationToken: token),
                RemotePreviewTimeoutMs,
                debounceMs: PreviewSelectionDebounceMs,
                loadingGraceMs: PreviewLoadingGraceMs,
                useCache: true,
                yieldBeforeRender: true,
                animateFadeIn: true);
        }

        internal Task LoadAndRenderSingleItemPreviewAsync(
            string? filePath,
            string? displayName,
            bool isFolder,
            int requestVersion,
            CancellationTokenSource selectionCts,
            Func<CancellationToken, Task<FilePreviewData>> readPreview,
            int remoteTimeoutMs = RemotePreviewTimeoutMs)
        {
            return LoadAndRenderSingleItemPreviewCoreAsync(
                filePath,
                displayName,
                isFolder,
                requestVersion,
                selectionCts,
                readPreview,
                remoteTimeoutMs,
                debounceMs: 0,
                loadingGraceMs: 0,
                useCache: false,
                yieldBeforeRender: false,
                animateFadeIn: false);
        }

        internal async Task<FilePreviewData> LoadPreviewWithCacheAsync(
            string? filePath,
            string? displayName,
            bool isFolder,
            Func<CancellationToken, Task<FilePreviewData>> loader,
            CancellationToken cancellationToken)
        {
            bool canCache = !isFolder && !string.IsNullOrWhiteSpace(filePath) && !IsRemoteNetworkPath(filePath);
            long stampTicks = 0;
            long stampLength = 0;
            bool hasStamp = false;

            if (canCache)
            {
                (hasStamp, stampTicks, stampLength) = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool ok = FilePreviewService.TryReadLocalFileStamp(filePath, out long ticks, out long len);
                    return (ok, ticks, len);
                }, cancellationToken).ConfigureAwait(false);

                if (hasStamp &&
                    _previewCache.TryGetByFileStamp(filePath!, stampTicks, stampLength, out FilePreviewData? cached) &&
                    cached != null)
                {
                    return cached;
                }
            }

            FilePreviewData loaded = await loader(cancellationToken).ConfigureAwait(false);

            if (canCache && loaded != null && IsCacheablePreviewResult(loaded))
            {
                long storeTicks = loaded.HasFileStamp ? loaded.FileLastWriteTimeUtcTicks : stampTicks;
                long storeLength = loaded.HasFileStamp ? loaded.TotalFileBytes : stampLength;
                if (loaded.HasFileStamp || hasStamp)
                {
                    var cacheKey = new FilePreviewCacheKey(filePath!, storeTicks, storeLength, loaded.Kind);
                    _previewCache.Put(cacheKey, loaded);
                }
            }

            return loaded!;
        }

        private static bool IsCacheablePreviewResult(FilePreviewData data)
        {
            if (data == null || data.IsDirectory)
                return false;

            if (data.Kind == FilePreviewKind.Empty || data.Kind == FilePreviewKind.MultiSelection)
                return false;

            if (data.HasFileStamp)
                return true;

            return data.CanOpenWithDefaultApp || string.IsNullOrEmpty(data.StatusMessage);
        }

        private async Task RunPreviewLoadingGracePeriodAsync(
            int requestVersion,
            string? displayName,
            int loadingGraceMs,
            CancellationToken graceToken,
            Func<bool> isLoadFinished)
        {
            try
            {
                await Task.Delay(loadingGraceMs, graceToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (isLoadFinished() ||
                _isClosingWindow ||
                !_showPreviewPane ||
                requestVersion != _previewRequestVersion ||
                graceToken.IsCancellationRequested)
            {
                return;
            }

            ShowPreviewLoadingPlaceholder(displayName);
        }

        private async Task LoadAndRenderSingleItemPreviewCoreAsync(
            string? filePath,
            string? displayName,
            bool isFolder,
            int requestVersion,
            CancellationTokenSource selectionCts,
            Func<CancellationToken, Task<FilePreviewData>> readPreview,
            int remoteTimeoutMs,
            int debounceMs,
            int loadingGraceMs,
            bool useCache,
            bool yieldBeforeRender,
            bool animateFadeIn)
        {
            CancellationToken selectionToken = selectionCts.Token;
            CancellationTokenSource? graceCts = null;
            CancellationTokenSource? readCts = null;
            Task<FilePreviewData>? loadTask = null;
            bool loadFinished = false;
            try
            {
                if (loadingGraceMs > 0)
                {
                    graceCts = CancellationTokenSource.CreateLinkedTokenSource(selectionToken);
                    CancellationToken graceToken = graceCts.Token;
                    _ = RunPreviewLoadingGracePeriodAsync(
                        requestVersion,
                        displayName,
                        loadingGraceMs,
                        graceToken,
                        () => loadFinished);
                }

                if (debounceMs > 0)
                {
                    await Task.Delay(debounceMs, selectionToken).ConfigureAwait(true);
                    if (_isClosingWindow || !_showPreviewPane || requestVersion != _previewRequestVersion || selectionToken.IsCancellationRequested)
                        return;
                }

                Func<CancellationToken, Task<FilePreviewData>> effectiveRead = useCache
                    ? (token => LoadPreviewWithCacheAsync(filePath, displayName, isFolder, readPreview, token))
                    : readPreview;

                FilePreviewData data;
                if (IsRemoteNetworkPath(filePath))
                {
                    readCts = CancellationTokenSource.CreateLinkedTokenSource(selectionToken);
                    loadTask = effectiveRead(readCts.Token);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(selectionToken);
                    Task completed = await Task.WhenAny(
                        loadTask,
                        Task.Delay(remoteTimeoutMs, timeoutCts.Token)).ConfigureAwait(true);
                    timeoutCts.Cancel();

                    if (!ReferenceEquals(completed, loadTask))
                    {
                        selectionToken.ThrowIfCancellationRequested();
                        readCts.Cancel();
                        data = BuildRemotePreviewTimeoutFallback(filePath!, displayName, isFolder);
                    }
                    else
                    {
                        data = await loadTask.ConfigureAwait(true);
                    }
                }
                else
                {
                    data = await effectiveRead(selectionToken).ConfigureAwait(true);
                }

                loadFinished = true;
                if (graceCts != null)
                {
                    try { graceCts.Cancel(); } catch { }
                }

                if (_isClosingWindow || !_showPreviewPane || requestVersion != _previewRequestVersion || selectionToken.IsCancellationRequested)
                    return;

                if (yieldBeforeRender && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (_isClosingWindow || !_showPreviewPane || requestVersion != _previewRequestVersion || selectionToken.IsCancellationRequested)
                        return;
                }

                _currentPreviewData = data;
                RenderLoadedPreviewDataCore(data, data.HeaderIcon, animateFadeIn);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                loadFinished = true;
                if (graceCts != null)
                {
                    try { graceCts.Cancel(); } catch { }
                }

                if (_isClosingWindow || !_showPreviewPane || requestVersion != _previewRequestVersion || selectionToken.IsCancellationRequested) return;
                DiagnosticLog.Write("preview-load-failed", ex);
                ClearPreviewBodyContent();
                PreviewHeaderTitle.Text = displayName ?? "预览";
                PreviewHeaderSubtitle.Text = string.Empty;
                PreviewEmptyText.Text = "无法读取此项目的预览。";
            }
            finally
            {
                loadFinished = true;
                if (graceCts != null)
                {
                    try { graceCts.Cancel(); } catch { }
                    graceCts.Dispose();
                }

                if (ReferenceEquals(_previewLoadCts, selectionCts))
                    _previewLoadCts = null;
                selectionCts.Dispose();

                if (readCts != null && loadTask != null)
                {
                    // A synchronous Shell or file read may outlive the timeout. It still owns its token.
                    _ = loadTask.ContinueWith(
                        t =>
                        {
                            _ = t.Exception;
                            readCts.Dispose();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    readCts?.Dispose();
                }
            }
        }

        private static bool IsRemoteNetworkPath(string? path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   path!.StartsWith(@"\\", StringComparison.Ordinal) &&
                   !path.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase);
        }

        private static FilePreviewData BuildRemotePreviewTimeoutFallback(
            string filePath,
            string? displayName,
            bool isFolder)
        {
            string title = !string.IsNullOrWhiteSpace(displayName)
                ? displayName!
                : Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(title))
                title = filePath;

            string subtitle = isFolder ? "网络文件夹" : "网络项目";
            var card = new FilePreviewData
            {
                Kind = FilePreviewKind.MetadataCard,
                FilePath = filePath,
                Title = title,
                Subtitle = subtitle,
                StatusMessage = "网络路径响应较慢，已跳过深层内容读取以保持窗口流畅。"
            };
            card.MetadataRows.Add(new FilePreviewMetadataRow { Label = "类型", Value = subtitle });
            card.MetadataRows.Add(new FilePreviewMetadataRow { Label = "路径", Value = filePath });
            return card;
        }

        private void RenderLoadedPreviewData(FilePreviewData data, ImageSource? largeIcon)
        {
            RenderLoadedPreviewDataCore(data, largeIcon, animateFadeIn: false);
        }

        private void RenderLoadedPreviewDataCore(FilePreviewData data, ImageSource? largeIcon, bool animateFadeIn)
        {
            _hasRenderedPreviewVisual = true;
            PreviewHeaderIcon.Source = largeIcon ?? _selectedTab?.Icon;
            PreviewHeaderTitle.Text = data.Title;
            PreviewHeaderSubtitle.Text = data.Subtitle;

            bool markdownUseRaw = data.Kind == FilePreviewKind.Markdown &&
                (_previewMarkdownUserOverrideRaw ?? (_previewMarkdownRawMode || data.MarkdownAutoRawFallback));

            string notice = string.Empty;
            string longLineNote = $"单行超过 {FilePreviewService.MaxPreviewDisplayLineLength} 字符已自动截断以防卡顿";
            void AppendNotice(string part)
            {
                if (string.IsNullOrEmpty(part))
                    return;
                notice = string.IsNullOrEmpty(notice) ? part : $"{notice}；{part}";
            }

            switch (data.Kind)
            {
                case FilePreviewKind.HtmlSummary:
                    if (_previewHtmlShowSource)
                    {
                        if (data.IsTruncated)
                        {
                            AppendNotice($"网页文件较大（{PidlManager.FormatByteSize((ulong)Math.Max(0, data.TotalFileBytes))}），仅展示前 96 KB 源码预览");
                        }
                        if (data.HasLongLineTruncation)
                        {
                            AppendNotice(longLineNote);
                        }
                    }
                    break;

                case FilePreviewKind.Text:
                    if (!_previewTextExpanded && data.CanExpandTextPreview)
                    {
                        AppendNotice(data.IsTruncated
                            ? $"文件较大（{PidlManager.FormatByteSize((ulong)Math.Max(0, data.TotalFileBytes))}），当前仅快速展示前部节选（点击「完整预览」可查看前 96 KB）"
                            : $"文本较长（共 {data.TotalDisplayLines} 行），当前仅快速展示前部节选（点击「完整预览」可展开全部内容）");
                    }
                    else if (data.IsTruncated)
                    {
                        AppendNotice($"文件较大（{PidlManager.FormatByteSize((ulong)Math.Max(0, data.TotalFileBytes))}），仅展示前 96 KB 预览内容");
                    }

                    if (data.HasLongLineTruncation)
                    {
                        AppendNotice(longLineNote);
                    }
                    break;

                case FilePreviewKind.Markdown:
                    if (data.IsTruncated)
                    {
                        AppendNotice($"文件较大（{PidlManager.FormatByteSize((ulong)Math.Max(0, data.TotalFileBytes))}），仅展示前 96 KB 预览内容");
                    }
                    if (!string.IsNullOrWhiteSpace(data.MarkdownComplexityNotice))
                    {
                        AppendNotice(markdownUseRaw
                            ? data.MarkdownComplexityNotice
                            : "文档结构较密集，当前仅渲染前部节选排版（点击「源码」可查看完整预览文本）");
                    }
                    if (markdownUseRaw && data.HasLongLineTruncation)
                    {
                        AppendNotice(longLineNote);
                    }
                    break;

                default:
                    if (data.IsTruncated)
                    {
                        AppendNotice($"文件较大（{PidlManager.FormatByteSize((ulong)Math.Max(0, data.TotalFileBytes))}），仅展示前 96 KB 预览内容");
                    }
                    break;
            }

            if (!string.IsNullOrEmpty(notice))
            {
                PreviewNoticeBanner.Visibility = Visibility.Visible;
                PreviewNoticeText.Text = notice;
            }
            else
            {
                PreviewNoticeBanner.Visibility = Visibility.Collapsed;
                PreviewNoticeText.Text = string.Empty;
            }

            switch (data.Kind)
            {
                case FilePreviewKind.Markdown:
                    PreviewImageControl.Source = null;
                    PreviewRawToggleButton.Visibility = Visibility.Visible;
                    PreviewRawToggleButton.Content = markdownUseRaw ? "渲染" : "源码";
                    PreviewRawToggleButton.ToolTip = "切换 Markdown 渲染 / 原始文本";

                    if (markdownUseRaw)
                    {
                        PreviewDocumentViewer.Document = null;
                        SetPreviewTextBoxContent(data.GetDisplayText(expanded: true));
                        ShowPreviewBodyElement(PreviewTextBox, animateFadeIn);
                    }
                    else
                    {
                        try
                        {
                            MarkdownParsedDocument parsed = data.ParsedMarkdown
                                ?? FilePreviewService.ParseMarkdownStructure(data.TextContent);
                            PreviewDocumentViewer.Document = FilePreviewService.BuildMarkdownDocument(parsed, OpenSafePreviewUri);
                            ShowPreviewBodyElement(PreviewDocumentViewer, animateFadeIn);
                        }
                        catch
                        {
                            PreviewDocumentViewer.Document = null;
                            SetPreviewTextBoxContent(data.GetDisplayText(expanded: true));
                            ShowPreviewBodyElement(PreviewTextBox, animateFadeIn);
                        }
                    }
                    break;

                case FilePreviewKind.Text:
                    PreviewImageControl.Source = null;
                    PreviewDocumentViewer.Document = null;
                    if (data.CanExpandTextPreview)
                    {
                        PreviewRawToggleButton.Visibility = Visibility.Visible;
                        PreviewRawToggleButton.Content = _previewTextExpanded ? "精简预览" : "完整预览";
                        PreviewRawToggleButton.ToolTip = _previewTextExpanded ? "切换回快速精简预览" : "展开查看前 96 KB 完整预览";
                    }
                    else
                    {
                        PreviewRawToggleButton.Visibility = Visibility.Collapsed;
                    }
                    SetPreviewTextBoxContent(data.GetDisplayText(expanded: _previewTextExpanded));
                    ShowPreviewBodyElement(PreviewTextBox, animateFadeIn);
                    break;

                case FilePreviewKind.HtmlSummary:
                    PreviewImageControl.Source = null;
                    PreviewDocumentViewer.Document = null;
                    PreviewRawToggleButton.Visibility = Visibility.Visible;
                    PreviewRawToggleButton.Content = _previewHtmlShowSource ? "摘要" : "源码";
                    PreviewRawToggleButton.ToolTip = "切换网页摘要 / 安全源码预览";

                    if (_previewHtmlShowSource)
                    {
                        SetPreviewTextBoxContent(data.GetDisplayText(expanded: true));
                        ShowPreviewBodyElement(PreviewTextBox, animateFadeIn);
                    }
                    else
                    {
                        SetPreviewTextBoxContent(string.Empty);
                        PopulatePreviewMetadataCard(data, largeIcon);
                        ShowPreviewBodyElement(PreviewMetadataScroll, animateFadeIn);
                    }
                    break;

                case FilePreviewKind.Image:
                    PreviewRawToggleButton.Visibility = Visibility.Collapsed;
                    PreviewDocumentViewer.Document = null;
                    SetPreviewTextBoxContent(string.Empty);
                    PreviewImageControl.Source = data.Image;
                    ShowPreviewBodyElement(PreviewImagePanel, animateFadeIn);
                    break;

                default:
                    PreviewImageControl.Source = null;
                    PreviewRawToggleButton.Visibility = Visibility.Collapsed;
                    PreviewDocumentViewer.Document = null;
                    SetPreviewTextBoxContent(string.Empty);
                    PopulatePreviewMetadataCard(data, largeIcon);
                    ShowPreviewBodyElement(PreviewMetadataScroll, animateFadeIn);
                    break;
            }
        }

        private void PopulatePreviewMetadataCard(FilePreviewData data, ImageSource? largeIcon)
        {
            PreviewCardIcon.Source = largeIcon ?? _selectedTab?.Icon;
            PreviewCardTitle.Text = data.Title;
            PreviewCardType.Text = data.Subtitle;

            PreviewMetadataRowsPanel.Children.Clear();
            Brush labelBrush = UiBrushes.Get(Color.FromRgb(0x64, 0x74, 0x8B));
            Brush valueBrush = UiBrushes.Get(Color.FromRgb(0x0F, 0x17, 0x2A));

            for (int i = 0; i < data.MetadataRows.Count; i++)
            {
                FilePreviewMetadataRow meta = data.MetadataRows[i];
                var rowGrid = new Grid
                {
                    Margin = i < data.MetadataRows.Count - 1 ? new Thickness(0, 0, 0, 7) : new Thickness(0)
                };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var lbl = new TextBlock
                {
                    Text = meta.Label,
                    FontSize = 11.5,
                    Foreground = labelBrush,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(lbl, 0);

                var val = new TextBlock
                {
                    Text = meta.Value,
                    FontSize = 11.5,
                    Foreground = valueBrush,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(val, 1);

                rowGrid.Children.Add(lbl);
                rowGrid.Children.Add(val);
                PreviewMetadataRowsPanel.Children.Add(rowGrid);
            }

            if (!string.IsNullOrWhiteSpace(data.StatusMessage))
            {
                PreviewCardNote.Text = data.StatusMessage;
                PreviewCardNote.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewCardNote.Text = string.Empty;
                PreviewCardNote.Visibility = Visibility.Collapsed;
            }

            PreviewOpenDefaultButton.Content = string.IsNullOrWhiteSpace(data.OpenDefaultActionLabel)
                ? "用默认程序打开"
                : data.OpenDefaultActionLabel;
            PreviewOpenDefaultButton.Visibility = data.CanOpenWithDefaultApp ? Visibility.Visible : Visibility.Collapsed;
            PreviewMetadataScroll.ScrollToTop();
        }

        private static void OpenSafePreviewUri(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri)
                return;

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch
            {
            }
        }

        private void UpdatePreviewButtonVisual()
        {
            if (_showPreviewPane)
            {
                PreviewPaneButton.Background = UiBrushes.Get(Color.FromArgb(0x22, 0x00, 0x7A, 0xFF));
                PreviewPaneButton.BorderBrush = UiBrushes.Get(Color.FromArgb(0x48, 0x00, 0x7A, 0xFF));
                PreviewPaneText.Foreground = UiBrushes.Get(Color.FromRgb(0x00, 0x62, 0xCC));
                PreviewPaneText.FontWeight = FontWeights.Medium;
            }
            else
            {
                PreviewPaneButton.Background = Brushes.Transparent;
                PreviewPaneButton.BorderBrush = Brushes.Transparent;
                PreviewPaneText.Foreground = UiBrushes.Get(Color.FromRgb(0x1E, 0x29, 0x3B));
                PreviewPaneText.FontWeight = FontWeights.Normal;
            }
        }
    }
}
