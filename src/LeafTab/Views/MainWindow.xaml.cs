using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Shared;

namespace LeafTab.Views
{
    public partial class MainWindow : Window
    {
        private const double TabStripHeightDip = 40.0;
        private const double NavBarHeightDip = 44.0;
        private const double CommandBarHeightDip = 42.0;
        private const double BookmarkBarHeightDip = 32.0;
        private const double BottomStatusBarHeightDip = 28.0;
        private const int MaxClosedTabSnapshots = 20;
        private const int MaxRecentFolders = 15;

        private static readonly CubicEase s_cubicOutEase = CreateFrozenCubicOutEase();

        private static CubicEase CreateFrozenCubicOutEase()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private readonly ObservableCollection<ExplorerTabItem> _tabs = new ObservableCollection<ExplorerTabItem>();
        private readonly ObservableCollection<BookmarkItemViewModel> _bookmarks;
        private readonly AppConfigStore? _sharedStore;
        private readonly Stack<ClosedTabSnapshot> _closedTabs = new Stack<ClosedTabSnapshot>();
        private readonly HashSet<ExplorerTabItem> _movingTabs = new HashSet<ExplorerTabItem>();
        private readonly HashSet<ExplorerTabItem> _closingTabs = new HashSet<ExplorerTabItem>();
        private readonly HashSet<ExplorerTabItem> _deferredMountTabs = new HashSet<ExplorerTabItem>();
        private readonly HashSet<ExplorerTabItem> _awaitingRevealTabs = new HashSet<ExplorerTabItem>();
        private readonly Queue<ExplorerTabItem> _pendingDisposeQueue = new Queue<ExplorerTabItem>();
        private readonly HashSet<ExplorerTabItem> _pendingDisposeTabs = new HashSet<ExplorerTabItem>();
        private readonly List<string> _recentFolders;

        private ExplorerTabItem? _selectedTab;
        private readonly bool _skipSessionPersistence;
        private AppConfig _config = new AppConfig();

        // Idle-managed pre-warmed background "此电脑" host pool (up to 3 while visible, 1 in warm standby)
        private const int MaxPrewarmedThisPcHosts = 3;
        private readonly List<ExplorerBrowserHost> _prewarmedThisPcHosts = new List<ExplorerBrowserHost>(MaxPrewarmedThisPcHosts);
        private readonly DispatcherTimer _prewarmIdleTimer;
        private readonly DispatcherTimer _deferredDisposeTimer;
        private IntPtr _cachedThisPcPidl;
        private bool _enableAutoPrewarm;
        private bool _prewarmScheduled;
        private int _activeOpenAnimCount;

        // Cross-tab OLE file drag hover-to-switch (~380ms)
        private readonly DispatcherTimer _dragHoverSwitchTimer;
        private ExplorerTabItem? _pendingDragHoverTab;

        // Debounce timer for live async search input
        private readonly DispatcherTimer _searchDebounceTimer;
        private ExplorerTabItem? _pendingSearchTab;
        private bool _suppressSearchTextChanged;
        private bool _suppressAddressSuggestUpdate;

        // Debounced background session auto-save timer (protects open tabs & bookmarks against unexpected exit)


        // Event-driven selection sync coalescer (~16ms cooldown, leading + trailing)
        private readonly DispatcherTimer _selectionSyncTimer;
        private bool _selectionSyncQueued;
        private bool _selectionSyncDirtyDuringCooldown;

        // Lightweight periodic UI/selection fallback timer (1000ms for external FS / clipboard updates)
        private readonly DispatcherTimer _statusRefreshTimer;
        private DateTime _transientStatusUntilUtc = DateTime.MinValue;

        // Tab drag-to-reorder, 1A pre-split, 2A/3A cross-window merge & 4A edge snap are coordinated by TabDragCoordinator.Shared.

        private HwndSource? _windowHwndSource;
        private CancellationTokenSource? _addressParseCts;
        private CancellationTokenSource? _addressSuggestCts;
        private int _addressNavRequestId;
        private readonly TaskCompletionSource<bool> _loadedTcs = new TaskCompletionSource<bool>();
        private readonly bool _deferInitialFallbackTab;
        private ExplorerTabItem? _initialAutoFallbackTab;
        private DateTime _initialFallbackCreatedUtc = DateTime.MinValue;
        private string _lastRenderedBreadcrumbKey = string.Empty;
        private string _lastRenderedBreadcrumbContentKey = string.Empty;
        private Guid? _lastRenderedBreadcrumbTabId;
        private int _lastRenderedBreadcrumbDepth;
        private Guid? _suppressNextBreadcrumbSlideTabId;
        private bool _isCurrentFolderStarred;
        private bool _isGlassActive;
        private bool _showBookmarkBar;
        private bool _showPreviewPane;
        private double _previewPaneWidthDip = 340.0;
        private bool _previewMarkdownRawMode;
        private string _lastPreviewSelectionKey = string.Empty;
        private FilePreviewData? _currentPreviewData;
        private CancellationTokenSource? _previewLoadCts;
        private int _previewRequestVersion;
        private bool _enableWarmStandby = true;
        private bool _restorePreviousTabs;
        private string _defaultNewTabLocation = "ThisPc";
        private bool _reuseExistingFolderTab = true;
        private bool _enableSearchCommandBarMorph = true;
        private int _searchInitialLimit = ExplorerBrowserHost.DefaultMaxSearchResults;
        private bool _useTimestampPasteNaming = true;
        private Dictionary<string, string>? _customShortcuts;
        private bool _isRestoringSavedTabs;
        private bool _forceExitProcess;
        private bool _skipSaveOnForceClose;
        private bool _pendingBringActiveTabIntoView;
        private bool _isLoadedCompleted;
        private bool _isClosingWindow;
        private readonly ShellViewRegistration _shellViewRegistration = new ShellViewRegistration();

        public ObservableCollection<ExplorerTabItem> Tabs => _tabs;
        public ExplorerTabItem? SelectedTab => _selectedTab;
        internal bool CanReuseFolderTab(ExplorerTabItem tab) =>
            !tab.IsClosing && !_closingTabs.Contains(tab) && !_movingTabs.Contains(tab) &&
            !ReferenceEquals(_pendingSearchTab, tab);
        internal bool HasPrewarmedHost => _prewarmedThisPcHosts.Count > 0;
        internal bool IsClosingOrClosed => _isClosingWindow;
        internal bool IsStatusPollingActive => _statusRefreshTimer.IsEnabled;
        internal bool IsPreviewPaneOpen => _showPreviewPane && PreviewSidebarBorder.Visibility == Visibility.Visible;
        internal double PreviewPaneWidthDip => _previewPaneWidthDip;
        internal bool RestorePreviousTabs => _restorePreviousTabs;
        internal void SetRestorePreviousTabs(bool enabled) => _restorePreviousTabs = enabled;
        internal string CurrentPreviewKindName => _currentPreviewData?.Kind.ToString() ?? "None";
        internal string CurrentPreviewTitle => _currentPreviewData?.Title ?? string.Empty;
        internal string CurrentPreviewTextContent => _currentPreviewData?.TextContent ?? string.Empty;
        internal IReadOnlyList<string> RecentFolders => _recentFolders;
        internal void RefreshNavigationChromeState() => UpdateNavigationButtonsState();
        internal bool SimulatePreprocessMessageForSelfTest(ref MSG msg)
        {
            bool handled = false;
            ComponentDispatcher_ThreadPreprocessMessage(ref msg, ref handled);
            return handled;
        }
        internal void SyncSelectionAndPreviewForSelfTest() => UpdateCommandBarAndStatus(computeBytes: true);

        public MainWindow() : this(skipSessionPersistence: false, deferInitialFallbackTab: false)
        {
        }

        public MainWindow(bool skipSessionPersistence, bool deferInitialFallbackTab = false)
            : this(skipSessionPersistence, deferInitialFallbackTab, null) { }

        internal MainWindow(AppConfigStore store) : this(false, true, store) { }

        private MainWindow(bool skipSessionPersistence, bool deferInitialFallbackTab, AppConfigStore? store)
        {
            _sharedStore = skipSessionPersistence ? null : store ?? AppConfigStore.Current;
            _bookmarks = _sharedStore?.Bookmarks ?? new ObservableCollection<BookmarkItemViewModel>();
            _recentFolders = _sharedStore?.RecentFolders ?? new List<string>();
            _skipSessionPersistence = skipSessionPersistence;
            _deferInitialFallbackTab = deferInitialFallbackTab;
            _enableAutoPrewarm = !skipSessionPersistence;

            InitializeComponent();

            TabsItemsControl.ItemsSource = _tabs;
            BookmarksItemsControl.ItemsSource = _bookmarks;

            _dragHoverSwitchTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(380)
            };
            _dragHoverSwitchTimer.Tick += DragHoverSwitchTimer_Tick;

            _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(110)
            };
            _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

            _selectionSyncTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _selectionSyncTimer.Tick += (_, _) =>
            {
                _selectionSyncTimer.Stop();
                if (_selectionSyncDirtyDuringCooldown && !_selectionSyncQueued)
                {
                    _selectionSyncDirtyDuringCooldown = false;
                    if (!_isClosingWindow && _selectedTab != null)
                    {
                        UpdateCommandBarAndStatus(computeBytes: true);
                    }
                }
            };

            _statusRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(1000)
            };
            _statusRefreshTimer.Tick += (_, _) => UpdateCommandBarAndStatus(computeBytes: true);

            _prewarmIdleTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromMilliseconds(900)
            };
            _prewarmIdleTimer.Tick += PrewarmIdleTimer_Tick;

            _deferredDisposeTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromMilliseconds(380)
            };
            _deferredDisposeTimer.Tick += DeferredDisposeTimer_Tick;

            LoadConfigurationAndWindowPlacement();
            if (_sharedStore != null) _sharedStore.Changed += SharedConfigurationChanged;
            if (!_skipSessionPersistence && App.CurrentApp != null)
            {
                App.CurrentApp.AvailableUpdateChanged += OnAppAvailableUpdateChanged;
                ApplyAvailableUpdateIndicator(App.CurrentApp.AvailableUpdate);
            }

            SourceInitialized += MainWindow_SourceInitialized;
            IsVisibleChanged += (_, _) =>
            {
                RefreshShellViewRegistration();
                if (IsVisible && !_skipSessionPersistence)
                {
                    App.CurrentApp?.NotifyWindowReadyForUpdateCheck();
                }
            };
            Loaded += MainWindow_Loaded;
            StateChanged += MainWindow_StateChanged;
            LocationChanged += (_, _) => AddressSuggestPopup.IsOpen = false;
            SizeChanged += (_, _) =>
            {
                AddressSuggestPopup.IsOpen = false;
                UpdatePreviewPaneWidthForAvailableSpace();
            };
            ContentSurfaceGrid.SizeChanged += (_, _) => UpdatePreviewPaneWidthForAvailableSpace();
            BrowserStackGrid.SizeChanged += (_, _) => _selectedTab?.BrowserHost.SyncBrowserRect();
            TabsScrollViewer.ScrollChanged += (_, _) =>
            {
                if (_pendingBringActiveTabIntoView && !_isClosingWindow && _selectedTab != null &&
                    TabsScrollViewer.ScrollableWidth > 0 &&
                    TabsItemsControl.ItemContainerGenerator.ContainerFromItem(_selectedTab) is FrameworkElement activeItem)
                {
                    _pendingBringActiveTabIntoView = false;
                    activeItem.BringIntoView();
                }
            };
            PreviewMouseDown += (_, _) => _selectedTab?.BrowserHost.SuppressNativeFocusRect();
            Activated += (_, _) =>
            {
                UpdateChromeLuminosity(isWindowActive: true);
                SyncStatusTimerState();
                UpdateCommandBarAndStatus(computeBytes: true);
                _selectedTab?.BrowserHost.SuppressNativeFocusRect();
            };
            Deactivated += (_, _) =>
            {
                AddressSuggestPopup.IsOpen = false;
                UpdateChromeLuminosity(isWindowActive: false);
                SyncStatusTimerState();
            };
            Closing += MainWindow_Closing;
            Closed += MainWindow_Closed;
            PreviewKeyDown += (_, e) =>
            {
                ModifierKeys modifiers = Keyboard.Modifiers;
                if (e.Key == Key.Tab && IsActive && !_isClosingWindow &&
                    (modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
                {
                    SwitchRelativeTab(modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Escape && TabDragCoordinator.Shared.IsDragActive)
                {
                    TabDragCoordinator.Shared.CancelActiveDrag(animateFlyBack: true);
                    e.Handled = true;
                }
            };
        }

        private void SyncStatusTimerState()
        {
            bool shouldRun =
                _isLoadedCompleted &&
                !_isClosingWindow &&
                IsVisible &&
                WindowState != WindowState.Minimized &&
                (IsActive || (_selectedTab?.BrowserHost.IsSearchRunning ?? false));

            if (shouldRun)
            {
                if (!_statusRefreshTimer.IsEnabled)
                {
                    _statusRefreshTimer.Start();
                }
            }
            else if (_statusRefreshTimer.IsEnabled)
            {
                _statusRefreshTimer.Stop();
            }
        }

        private void LoadConfigurationAndWindowPlacement()
        {
            if (_skipSessionPersistence)
                return;

            _config = _sharedStore!.Settings;
            _showBookmarkBar = _config.ShowBookmarkBar;
            _showPreviewPane = _config.ShowPreviewPane;
            _previewPaneWidthDip = _config.PreviewPaneWidthDip;
            _enableWarmStandby = _config.EnableWarmStandby;
            _restorePreviousTabs = _config.RestorePreviousTabs;
            _defaultNewTabLocation = string.IsNullOrWhiteSpace(_config.DefaultNewTabLocation) ? "ThisPc" : _config.DefaultNewTabLocation;
            _reuseExistingFolderTab = _config.ReuseExistingFolderTab;
            _enableSearchCommandBarMorph = _config.EnableSearchCommandBarMorph;
            _searchInitialLimit = _config.SearchInitialLimit > 0
                ? _config.SearchInitialLimit
                : ExplorerBrowserHost.DefaultMaxSearchResults;
            _previewMarkdownRawMode = _config.PreviewMarkdownDefaultRaw;
            _useTimestampPasteNaming = _config.UseTimestampPasteNaming;
            _customShortcuts = _config.CustomShortcuts != null
                ? new Dictionary<string, string>(_config.CustomShortcuts, StringComparer.OrdinalIgnoreCase)
                : null;

            BookmarkBarBorder.Visibility = _showBookmarkBar ? Visibility.Visible : Visibility.Collapsed;
            CommandBarSurface.BorderThickness = _showBookmarkBar ? new Thickness(0) : new Thickness(0, 0, 0, 1);
            UpdatePreviewButtonVisual();
            ApplyPreviewPaneLayout();

            if (_config.WindowWidth >= MinWidth && _config.WindowHeight >= MinHeight)
            {
                Width = Math.Min(_config.WindowWidth, SystemParameters.VirtualScreenWidth);
                Height = Math.Min(_config.WindowHeight, SystemParameters.VirtualScreenHeight);
            }

            if (_config.WindowLeft.HasValue && _config.WindowTop.HasValue)
            {
                double left = _config.WindowLeft.Value;
                double top = _config.WindowTop.Value;
                if (left >= SystemParameters.VirtualScreenLeft - 40 &&
                    top >= SystemParameters.VirtualScreenTop - 40 &&
                    left + 200 <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                    top + 120 <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = left;
                    Top = top;
                }
            }

            if (_config.IsMaximized)
            {
                WindowState = WindowState.Maximized;
            }
        }

        private void CaptureOpenTabsSnapshotForStore(bool isWindowClosing = false)
        {
            if (_sharedStore == null || _isRestoringSavedTabs || _skipSaveOnForceClose)
                return;

            if (!_restorePreviousTabs)
            {
                _sharedStore.UpdateSavedTabs(null, 0);
                return;
            }

            // Do not overwrite previously saved tabs when an already-hidden standby window with 0 tabs exits.
            if (!IsVisible && _tabs.Count == 0)
                return;

            var items = new List<SavedTabConfigItem>();
            int selectedIdx = 0;

            if (App.CurrentApp != null)
            {
                if (isWindowClosing && !_forceExitProcess)
                {
                    // If this secondary window is closing while other visible windows remain open, keep remaining windows' tabs.
                    var otherTabs = new List<(ExplorerTabItem Tab, bool IsSelected)>();
                    MainWindow? survivingActive = App.CurrentApp.ManagedWindows.LastOrDefault(w =>
                        !ReferenceEquals(w, this) && w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0 && w.IsActive)
                        ?? App.CurrentApp.ManagedWindows.LastOrDefault(w =>
                            !ReferenceEquals(w, this) && w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0);
                    foreach (MainWindow w in App.CurrentApp.ManagedWindows)
                    {
                        if (!ReferenceEquals(w, this) && w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0)
                        {
                            foreach (ExplorerTabItem t in w.Tabs)
                            {
                                if (w._closingTabs.Contains(t))
                                    continue;
                                otherTabs.Add((t, ReferenceEquals(w, survivingActive) && ReferenceEquals(t, w.SelectedTab)));
                            }
                        }
                    }

                    if (otherTabs.Count > 0)
                    {
                        foreach (var entry in otherTabs)
                        {
                            SavedTabConfigItem exported = entry.Tab.ExportSavedConfig();
                            if (!string.IsNullOrWhiteSpace(exported.CurrentPath))
                            {
                                if (entry.IsSelected) selectedIdx = items.Count;
                                items.Add(exported);
                            }
                        }
                        if (items.Count > 0)
                        {
                            _sharedStore.UpdateSavedTabs(items, selectedIdx);
                        }
                        return;
                    }
                }
                else if (!isWindowClosing)
                {
                    // Live session auto-save: aggregate tabs across all visible open windows so multi-window sessions never clobber one another.
                    MainWindow? activeWin = App.CurrentApp.GetPreferredTargetWindow() ?? this;
                    var allTabs = new List<(ExplorerTabItem Tab, bool IsSelected)>();
                    foreach (MainWindow w in App.CurrentApp.ManagedWindows)
                    {
                        if (w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0)
                        {
                            foreach (ExplorerTabItem t in w.Tabs)
                            {
                                if (w._closingTabs.Contains(t))
                                    continue;
                                allTabs.Add((t, ReferenceEquals(w, activeWin) && ReferenceEquals(t, w.SelectedTab)));
                            }
                        }
                    }

                    if (allTabs.Count > 0)
                    {
                        foreach (var entry in allTabs)
                        {
                            SavedTabConfigItem exported = entry.Tab.ExportSavedConfig();
                            if (!string.IsNullOrWhiteSpace(exported.CurrentPath))
                            {
                                if (entry.IsSelected) selectedIdx = items.Count;
                                items.Add(exported);
                            }
                        }
                        if (items.Count > 0)
                        {
                            _sharedStore.UpdateSavedTabs(items, selectedIdx);
                        }
                        return;
                    }
                }
            }

            if (_tabs.Count == 0)
                return;

            for (int i = 0; i < _tabs.Count; i++)
            {
                ExplorerTabItem tab = _tabs[i];
                if (_closingTabs.Contains(tab))
                    continue;
                SavedTabConfigItem exported = tab.ExportSavedConfig();
                if (!string.IsNullOrWhiteSpace(exported.CurrentPath))
                {
                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        selectedIdx = items.Count;
                    }
                    items.Add(exported);
                }
            }

            if (items.Count > 0)
            {
                _sharedStore.UpdateSavedTabs(items, selectedIdx);
            }
        }

        internal static void SaveUnifiedSessionBeforeExit(IReadOnlyList<MainWindow> windows, MainWindow? preferredWindow)
        {
            if (windows == null || windows.Count == 0)
                return;

            var visibleWithTabs = new List<MainWindow>(windows.Count);
            foreach (MainWindow w in windows)
            {
                if (!w.IsClosingOrClosed && w.Tabs.Count > 0 && (w.IsVisible || windows.Count > 1))
                {
                    visibleWithTabs.Add(w);
                }
            }

            MainWindow? primary = null;
            if (preferredWindow != null && !preferredWindow.IsClosingOrClosed)
            {
                primary = preferredWindow;
            }
            else if (visibleWithTabs.Count > 0)
            {
                primary = visibleWithTabs[visibleWithTabs.Count - 1];
            }
            else
            {
                for (int i = windows.Count - 1; i >= 0; i--)
                {
                    if (!windows[i].IsClosingOrClosed)
                    {
                        primary = windows[i];
                        break;
                    }
                }
            }

            if (primary?._sharedStore == null || primary._skipSessionPersistence)
                return;

            AppConfigStore store = primary._sharedStore;
            store.UpdatePreferences(
                primary._showBookmarkBar,
                primary._showPreviewPane,
                primary._enableWarmStandby,
                primary._previewPaneWidthDip,
                primary._restorePreviousTabs);

            if (!primary._restorePreviousTabs)
            {
                store.UpdateSavedTabs(null, 0);
            }
            else if (visibleWithTabs.Count > 0)
            {
                var items = new List<SavedTabConfigItem>();
                int selectedIdx = 0;
                MainWindow activeWin = visibleWithTabs.Contains(primary) ? primary : visibleWithTabs[visibleWithTabs.Count - 1];

                foreach (MainWindow w in visibleWithTabs)
                {
                    foreach (ExplorerTabItem tab in w.Tabs)
                    {
                        if (w._closingTabs.Contains(tab))
                            continue;
                        SavedTabConfigItem exported = tab.ExportSavedConfig();
                        if (!string.IsNullOrWhiteSpace(exported.CurrentPath))
                        {
                            if (ReferenceEquals(w, activeWin) && ReferenceEquals(tab, w.SelectedTab))
                            {
                                selectedIdx = items.Count;
                            }
                            items.Add(exported);
                        }
                    }
                }

                if (items.Count > 0)
                {
                    store.UpdateSavedTabs(items, selectedIdx);
                }
            }

            MainWindow? placementSource = (primary.IsVisible && !primary._suppressPlacementSaveOnClose)
                ? primary
                : visibleWithTabs.LastOrDefault(w => w.IsVisible && !w._suppressPlacementSaveOnClose);
            if (placementSource != null)
            {
                Rect bounds = placementSource.WindowState == WindowState.Normal
                    ? new Rect(placementSource.Left, placementSource.Top, placementSource.Width, placementSource.Height)
                    : placementSource.RestoreBounds;
                store.UpdatePlacement(bounds, placementSource.WindowState == WindowState.Maximized);
            }

            store.Flush();
        }

        private void SaveConfigurationSnapshot(bool isWindowClosing = false)
        {
            if (_sharedStore == null) return;
            _sharedStore.UpdatePreferences(
                _showBookmarkBar,
                _showPreviewPane,
                _enableWarmStandby,
                _previewPaneWidthDip,
                _restorePreviousTabs);
            CaptureOpenTabsSnapshotForStore(isWindowClosing);
            if (!_suppressPlacementSaveOnClose)
            {
                Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
                _sharedStore.UpdatePlacement(bounds, WindowState == WindowState.Maximized);
            }
            if (!_sharedStore.Flush() && !_isClosingWindow)
                SetTransientStatus("配置保存失败，当前修改仍保留在内存中。", 5000);
        }

        private void SharedConfigurationChanged(object? sender, EventArgs e)
        {
            if (_isClosingWindow || _sharedStore == null) return;
            var cfg = _sharedStore.Settings;
            _enableWarmStandby = cfg.EnableWarmStandby;
            _restorePreviousTabs = cfg.RestorePreviousTabs;
            _defaultNewTabLocation = string.IsNullOrWhiteSpace(cfg.DefaultNewTabLocation) ? "ThisPc" : cfg.DefaultNewTabLocation;
            _reuseExistingFolderTab = cfg.ReuseExistingFolderTab;
            bool morphChanged = _enableSearchCommandBarMorph != cfg.EnableSearchCommandBarMorph;
            _enableSearchCommandBarMorph = cfg.EnableSearchCommandBarMorph;
            _searchInitialLimit = cfg.SearchInitialLimit > 0
                ? cfg.SearchInitialLimit
                : ExplorerBrowserHost.DefaultMaxSearchResults;
            bool mdRawChanged = _previewMarkdownRawMode != cfg.PreviewMarkdownDefaultRaw;
            _previewMarkdownRawMode = cfg.PreviewMarkdownDefaultRaw;
            _useTimestampPasteNaming = cfg.UseTimestampPasteNaming;
            _customShortcuts = cfg.CustomShortcuts != null
                ? new Dictionary<string, string>(cfg.CustomShortcuts, StringComparer.OrdinalIgnoreCase)
                : null;
            bool widthChanged = Math.Abs(_previewPaneWidthDip - cfg.PreviewPaneWidthDip) >= 1.0;
            if (widthChanged)
            {
                _previewPaneWidthDip = cfg.PreviewPaneWidthDip;
            }
            if (_showBookmarkBar != cfg.ShowBookmarkBar)
            {
                _showBookmarkBar = cfg.ShowBookmarkBar;
                BookmarkBarBorder.Visibility = _showBookmarkBar ? Visibility.Visible : Visibility.Collapsed;
                CommandBarSurface.BorderThickness = _showBookmarkBar ? new Thickness(0) : new Thickness(0, 0, 0, 1);
                SyncGlassRegion();
                _selectedTab?.BrowserHost.SyncBrowserRect();
                AnimateBookmarkBarRevealIfEnabled();
            }
            if (mdRawChanged)
            {
                _previewMarkdownUserOverrideRaw = null;
            }
            if (_showPreviewPane != cfg.ShowPreviewPane)
            {
                _showPreviewPane = cfg.ShowPreviewPane;
                foreach (var tab in _tabs) tab.BrowserHost.SetPreviewPaneVisible(_showPreviewPane);
                UpdatePreviewButtonVisual();
                ApplyPreviewPaneLayout();
            }
            else if (widthChanged && _showPreviewPane)
            {
                ApplyPreviewPaneLayout();
            }
            else if (mdRawChanged && _showPreviewPane && _currentPreviewData?.Kind == FilePreviewKind.Markdown)
            {
                _lastPreviewSelectionKey = string.Empty;
                UpdateCommandBarAndStatus(computeBytes: true);
            }
            if (morphChanged)
            {
                SyncSearchFilterBarForActiveTab();
            }
            HydrateBookmarkIconsDeferred();
            UpdateBookmarkStarVisual();
        }

        private void RecordRecentFolder(ExplorerTabItem tab)
        {
            if (tab == null || tab.BrowserHost.IsShowingSearchResults)
                return;

            string path = tab.GetPersistablePath();
            if (string.IsNullOrWhiteSpace(path) ||
                string.Equals(path, "此电脑", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            for (int i = _recentFolders.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_recentFolders[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    _recentFolders.RemoveAt(i);
                }
            }

            _recentFolders.Insert(0, path);
            if (_recentFolders.Count > MaxRecentFolders)
            {
                _recentFolders.RemoveRange(MaxRecentFolders, _recentFolders.Count - MaxRecentFolders);
            }
        }

        private void ScheduleSessionSave()
        {
            if (_skipSessionPersistence || _isClosingWindow || !_isLoadedCompleted || _isRestoringSavedTabs)
                return;

            _sharedStore?.UpdatePreferences(
                _showBookmarkBar,
                _showPreviewPane,
                _enableWarmStandby,
                _previewPaneWidthDip,
                _restorePreviousTabs);
            CaptureOpenTabsSnapshotForStore();
            _sharedStore?.ScheduleSave();
        }

        // ==================== PARTITIONED LIQUID GLASS BACKDROP & WINDOW CHROME ====================

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hideWParam = NativeMethods.MakeUiStateWParam(
                    NativeMethods.UIS_SET,
                    (ushort)(NativeMethods.UISF_HIDEFOCUS | NativeMethods.UISF_HIDEACCEL));
                NativeMethods.SendMessageW(hwnd, NativeMethods.WM_CHANGEUISTATE, hideWParam, IntPtr.Zero);
                NativeMethods.SendMessageW(hwnd, NativeMethods.WM_UPDATEUISTATE, hideWParam, IntPtr.Zero);

                _windowHwndSource = HwndSource.FromHwnd(hwnd);
                _windowHwndSource?.AddHook(MainWindowWndProc);
            }

            (int topPx, int bottomPx) = ComputeGlassMarginsPixels();
            _isGlassActive = WindowBackdropHelper.TryApplyLiquidGlassBackdrop(this, hwnd, topPx, bottomPx);
            UpdateChromeLuminosity(isWindowActive: true);

            ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;
            UpdateMaximizedLayoutMargin();
        }

        private IntPtr MainWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == (int)NativeMethods.WM_APPCOMMAND && !_isClosingWindow)
            {
                int cmd = (int)((lParam.ToInt64() >> 16) & 0x0FFF);
                if (cmd == NativeMethods.APPCOMMAND_BROWSER_BACKWARD)
                {
                    HandleMouseSideButton(NativeMethods.XBUTTON1);
                    handled = true;
                    return new IntPtr(1);
                }
                if (cmd == NativeMethods.APPCOMMAND_BROWSER_FORWARD)
                {
                    HandleMouseSideButton(NativeMethods.XBUTTON2);
                    handled = true;
                    return new IntPtr(1);
                }
            }
            return IntPtr.Zero;
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            SyncGlassRegion();
        }

        private (double TopDip, double BottomDip) ComputeGlassMarginsDip()
        {
            double padTop = RootFrameBorder.Padding.Top;
            double padBottom = RootFrameBorder.Padding.Bottom;

            double topDip = TabStripHeightDip + NavBarHeightDip + CommandBarHeightDip
                            + (_showBookmarkBar ? BookmarkBarHeightDip : 0.0)
                            + padTop;
            double bottomDip = BottomStatusBarHeightDip + padBottom;
            return (topDip, bottomDip);
        }

        private (int TopPx, int BottomPx) ComputeGlassMarginsPixels()
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            (double topDip, double bottomDip) = ComputeGlassMarginsDip();
            return (
                (int)Math.Ceiling(topDip * dpi.DpiScaleY),
                (int)Math.Ceiling(bottomDip * dpi.DpiScaleY));
        }

        private void SyncGlassRegion()
        {
            (double topDip, double bottomDip) = ComputeGlassMarginsDip();
            MainWindowChrome.GlassFrameThickness = new Thickness(0, topDip, 0, bottomDip);
            CommandBarSurface.BorderThickness = _showBookmarkBar ? new Thickness(0) : new Thickness(0, 0, 0, 1);

            if (_isGlassActive)
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                (int topPx, int bottomPx) = ComputeGlassMarginsPixels();
                WindowBackdropHelper.UpdateGlassFrameMargins(hwnd, topPx, bottomPx);
            }
        }

        private void UpdateChromeLuminosity(bool isWindowActive)
        {
            if (!_isGlassActive)
            {
                TabTitleBarSurface.Background = UiBrushes.Get(
                    isWindowActive ? Color.FromRgb(0xE2, 0xEC, 0xF7) : Color.FromRgb(0xEB, 0xF0, 0xF7));
                NavBarSurface.Background = UiBrushes.Get(Color.FromRgb(0xFA, 0xFC, 0xFF));
                CommandBarSurface.Background = UiBrushes.Get(Color.FromRgb(0xF6, 0xFA, 0xFF));
                BookmarkBarBorder.Background = UiBrushes.Get(Color.FromRgb(0xF6, 0xFA, 0xFF));
                BottomStatusBar.Background = UiBrushes.Get(Color.FromRgb(0xF1, 0xF6, 0xFC));
                return;
            }

            TabTitleBarSurface.Background = UiBrushes.Get(
                isWindowActive
                    ? Color.FromArgb(0x96, 0xDE, 0xE8, 0xF5)
                    : Color.FromArgb(0xDC, 0xEA, 0xEF, 0xF7));
            NavBarSurface.Background = UiBrushes.Get(Color.FromArgb(0xE8, 0xFA, 0xFC, 0xFF));
            CommandBarSurface.Background = UiBrushes.Get(Color.FromArgb(0xEC, 0xF5, 0xF9, 0xFF));
            BookmarkBarBorder.Background = UiBrushes.Get(Color.FromArgb(0xEE, 0xF5, 0xF9, 0xFF));
            BottomStatusBar.Background = UiBrushes.Get(Color.FromArgb(0xDC, 0xEF, 0xF5, 0xFC));
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Match standard Windows 11 Explorer window lifecycle:
            // Closing all windows closes those tabs cleanly; opening a specific folder opens ONLY that folder,
            // and opening LeafTab directly opens a single fresh "此电脑" tab.
            if (_tabs.Count == 0 && !_deferInitialFallbackTab)
            {
                EnsureAtLeastOneTabOpen(markAsAutoFallback: true);
            }

            _isLoadedCompleted = true;
            _loadedTcs.TrySetResult(true);
            SyncStatusTimerState();
            HydrateBookmarkIconsDeferred();
            SchedulePrewarmThisPcHost();
            if (IsVisible && !_skipSessionPersistence)
            {
                App.CurrentApp?.NotifyWindowReadyForUpdateCheck();
            }
        }

        public void EnsureAtLeastOneTabOpen(bool markAsAutoFallback = false)
        {
            if (_isClosingWindow || _tabs.Count > 0)
                return;

            IntPtr thisPcPidl = PidlManager.CreateThisPcPidl();
            try
            {
                ExplorerTabItem created = AddNewTab(thisPcPidl, activate: true, animateOpen: false);
                if (markAsAutoFallback)
                {
                    _initialAutoFallbackTab = created;
                    _initialFallbackCreatedUtc = DateTime.UtcNow;
                }
            }
            finally
            {
                PidlManager.Free(ref thisPcPidl);
            }
        }

        private void HydrateBookmarkIconsDeferred()
        {
            if (_bookmarks.Count == 0)
                return;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_isClosingWindow)
                    return;

                foreach (BookmarkItemViewModel bm in _bookmarks)
                {
                    AppConfigService.HydrateBookmarkIcon(bm);
                }
            }));
        }

        internal static void TryPreparseLocalTargetPidl(LaunchTargetItem item)
        {
            if (item == null || (item.PidlBytes != null && item.PidlBytes.Length > 0) || string.IsNullOrWhiteSpace(item.FolderOrAlias))
                return;

            string raw = item.FolderOrAlias.Trim().Trim('"');
            if (raw.StartsWith(@"\\", StringComparison.Ordinal) &&
                !raw.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Warm Shell namespace parsing on the target folder before Show() without blocking on network paths.
            IntPtr pidl = PidlManager.TryParseLocalOrShellFast(raw);
            if (pidl != IntPtr.Zero)
            {
                PidlManager.Free(ref pidl);
            }
        }

        public Task WaitUntilLoadedAsync() => _loadedTcs.Task;

        public void BringWindowToFront()
        {
            if (_isClosingWindow)
                return;

            DiagnosticLog.Write("window-foreground-request");
            if (!IsVisible)
            {
                Show();
            }

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (WindowState == WindowState.Minimized || (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd)))
            {
                if (hwnd != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                }
                else WindowState = WindowState.Normal;
            }

            if (hwnd != IntPtr.Zero && !NativeMethods.IsWindowVisible(hwnd))
            {
                NativeMethods.ShowWindow(
                    hwnd,
                    WindowState == WindowState.Maximized ? NativeMethods.SW_SHOWMAXIMIZED : NativeMethods.SW_SHOW);
            }

            Activate();
            if (hwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() != hwnd)
            {
                NativeMethods.SetForegroundWindow(hwnd);
                // Windows may deny the foreground request from a background COM
                // server. Raise this window once without changing its topmost policy.
                if (NativeMethods.GetForegroundWindow() != hwnd && !Topmost &&
                    (NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64() & NativeMethods.WS_EX_TOPMOST) == 0)
                {
                    const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOOWNERZORDER;
                    if (NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags))
                    {
                        try { NativeMethods.SetForegroundWindow(hwnd); }
                        finally { NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags); }
                    }
                }
            }

            SyncStatusTimerState();
        }

        public async Task<bool> TryRestoreSavedTabsIfEnabledAsync()
        {
            if (_skipSessionPersistence || _isClosingWindow || _sharedStore == null)
                return false;

            AppConfig cfg = _sharedStore.Settings;
            if (!cfg.RestorePreviousTabs || cfg.OpenTabs == null || cfg.OpenTabs.Count == 0)
                return false;

            var snapshot = cfg.OpenTabs.ToArray();
            int savedSelectedIdx = Math.Max(0, Math.Min(cfg.SelectedTabIndex, snapshot.Length - 1));
            var restoredTabs = new List<ExplorerTabItem>(snapshot.Length);
            ExplorerTabItem? preferredTab = null;

            _isRestoringSavedTabs = true;
            try
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    SavedTabConfigItem item = snapshot[i];
                    if (item == null || string.IsNullOrWhiteSpace(item.CurrentPath))
                        continue;

                    (IntPtr pidl, _) = await PidlManager.TryParseAddressAsync(item.CurrentPath, CancellationToken.None);
                    if (pidl == IntPtr.Zero)
                        continue;

                    try
                    {
                        ExplorerTabItem tab = AddNewTab(pidl, activate: false, animateOpen: false);
                        if (item.HistoryPaths != null && item.HistoryPaths.Count > 0)
                        {
                            tab.RestoreHistory(item.HistoryPaths, item.HistoryIndex);
                        }
                        restoredTabs.Add(tab);
                        if (i == savedSelectedIdx)
                        {
                            preferredTab = tab;
                        }
                    }
                    finally
                    {
                        PidlManager.Free(ref pidl);
                    }
                }
            }
            finally
            {
                _isRestoringSavedTabs = false;
            }

            if (restoredTabs.Count == 0)
                return false;

            ExplorerTabItem toActivate = preferredTab ?? restoredTabs[Math.Min(savedSelectedIdx, restoredTabs.Count - 1)];
            ActivateTab(toActivate, focusNativeView: true);
            UpdateNavigationButtonsState();
            ScheduleSessionSave();
            return true;
        }

        public async Task<bool> HandleExternalLaunchRequestAsync(LaunchActionRequest request, bool isInitialLaunch)
        {
            if (_isClosingWindow || request == null || request.IsPassiveStartup)
                return false;

            if (request.IsQuitProcess)
            {
                ForceExitApplication();
                return true;
            }

            bool wakingFromStandby = !IsVisible;
            if (!_isLoadedCompleted)
            {
                BringWindowToFront();
                await WaitUntilLoadedAsync();
            }

            if (request.Targets.Count == 0)
            {
                if (!wakingFromStandby)
                {
                    BringWindowToFront();
                }

                if ((wakingFromStandby || isInitialLaunch) && _tabs.Count == 0)
                {
                    if (!await TryRestoreSavedTabsIfEnabledAsync())
                    {
                        OpenNewThisPcTab();
                    }
                }
                else if (!isInitialLaunch || _tabs.Count == 0)
                {
                    OpenNewThisPcTab();
                }

                if (wakingFromStandby)
                {
                    BringWindowToFront();
                    _selectedTab?.BrowserHost.FocusNativeView();
                }
                return true;
            }

            bool anyOpenedHere = false;
            bool allTargetsSucceeded = true;
            foreach (LaunchTargetItem item in request.Targets)
            {
                IntPtr pidl = item.PidlBytes != null && item.PidlBytes.Length > 0
                    ? PidlManager.NormalizeToBrowsablePidl(PidlManager.FromBytes(item.PidlBytes))
                    : IntPtr.Zero;

                string? parseErr = null;
                if (pidl == IntPtr.Zero && !string.IsNullOrWhiteSpace(item.FolderOrAlias))
                {
                    (pidl, parseErr) = await PidlManager.TryParseAddressAsync(item.FolderOrAlias, CancellationToken.None);
                }

                if (pidl == IntPtr.Zero)
                {
                    allTargetsSucceeded = false;
                    DiagnosticLog.Write("external-open-path-unavailable");
                    if (!wakingFromStandby) BringWindowToFront();
                    SetTransientStatus(parseErr ?? $"无法打开路径：{item.FolderOrAlias}");
                    continue;
                }

                ExplorerTabItem targetTab;
                try
                {
                    // Smart duplicate folder reuse across open windows (unless user disabled reuse or explicitly requested a new window)
                    if (_reuseExistingFolderTab && !request.OpenInNewWindow && !isInitialLaunch && !wakingFromStandby && App.CurrentApp != null)
                    {
                        var existing = App.CurrentApp.TryFindExistingOpenTab(pidl, skipThisPcWhenForeground: true);
                        if (existing.HasValue)
                        {
                            MainWindow ownerWin = existing.Value.Window;
                            ExplorerTabItem existingTab = existing.Value.Tab;
                            ownerWin.BringWindowToFront();
                            ownerWin.ActivateTab(existingTab, focusNativeView: true);

                            bool succeeded = await ownerWin.CompleteExternalTargetAsync(existingTab, pidl, item);
                            allTargetsSucceeded &= succeeded;
                            if (succeeded && item.SelectItemNames.Count == 0)
                            {
                                ownerWin.SetTransientStatus($"已定位到已打开的标签页：{existingTab.Title}");
                            }
                            continue;
                        }
                    }

                    if (!wakingFromStandby && !anyOpenedHere)
                    {
                        BringWindowToFront();
                    }
                    anyOpenedHere = true;

                    bool canReuseInitialFallback =
                        _initialAutoFallbackTab != null &&
                        _tabs.Count == 1 &&
                        ReferenceEquals(_tabs[0], _initialAutoFallbackTab) &&
                        (isInitialLaunch || (DateTime.UtcNow - _initialFallbackCreatedUtc).TotalMilliseconds < 1800);

                    if (canReuseInitialFallback)
                    {
                        targetTab = _initialAutoFallbackTab!;
                        _initialAutoFallbackTab = null;
                        targetTab.SuppressNextHistoryRecord();
                        targetTab.BrowserHost.NavigateToPidl(pidl);
                        ActivateTab(targetTab, focusNativeView: !wakingFromStandby);
                    }
                    else
                    {
                        _initialAutoFallbackTab = null;
                        bool shouldAnimate = !_skipSessionPersistence && !wakingFromStandby && _tabs.Count > 0;
                        targetTab = AddNewTab(pidl, activate: true, animateOpen: shouldAnimate);
                    }

                    if (wakingFromStandby)
                    {
                        wakingFromStandby = false;
                        BringWindowToFront();
                        targetTab.BrowserHost.FocusNativeView();
                    }

                    allTargetsSucceeded &= await CompleteExternalTargetAsync(targetTab, pidl, item);
                }
                catch (Exception ex)
                {
                    allTargetsSucceeded = false;
                    DiagnosticLog.Write("external-open-failed", ex);
                    if (!_isClosingWindow) SetTransientStatus("打开所在位置失败，请重试。");
                }
                finally
                {
                    PidlManager.Free(ref pidl);
                }
            }

            if (wakingFromStandby)
            {
                BringWindowToFront();
            }

            EnsureAtLeastOneTabOpen();
            if (anyOpenedHere && _selectedTab != null)
            {
                _selectedTab.BrowserHost.FocusNativeView();
            }
            return allTargetsSucceeded;
        }

        private async Task<bool> CompleteExternalTargetAsync(ExplorerTabItem tab, IntPtr expectedFolderPidl,
            LaunchTargetItem item)
        {
            if (_isClosingWindow || !_tabs.Contains(tab) ||
                !await tab.BrowserHost.WaitForFolderNavigationAsync(expectedFolderPidl))
            {
                DiagnosticLog.Write("external-open-navigation-unconfirmed");
                return false;
            }
            if (!ReferenceEquals(_selectedTab, tab) || !IsVisible || _isClosingWindow || tab.IsClosing) return false;
            // An already mounted background tab has no NavigationCompleted event.
            // Publish it now instead of waiting for the deferred tab-switch callback.
            if (item.SelectItemNames.Count == 0) RefreshShellViewRegistration();
            if (item.SelectItemNames.Count > 0)
            {
                bool selected = await tab.BrowserHost.SelectChildItemsWhenReadyAsync(item.SelectItemNames);
                if (!selected)
                {
                    DiagnosticLog.Write("external-open-selection-unconfirmed");
                    if (!_isClosingWindow) SetTransientStatus("已打开文件夹，但未能选中全部目标项目。");
                    return false;
                }
                UpdateCommandBarAndStatus(computeBytes: true);
            }
            return !_isClosingWindow && IsVisible && _tabs.Contains(tab) && ReferenceEquals(_selectedTab, tab) &&
                tab.BrowserHost.IsFolderNavigationComplete(expectedFolderPidl);
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            AddressSuggestPopup.IsOpen = false;
            UpdateMaximizedLayoutMargin();
            SyncStatusTimerState();
        }

        private void UpdateMaximizedLayoutMargin()
        {
            if (WindowState == WindowState.Maximized)
            {
                Thickness resize = SystemParameters.WindowResizeBorderThickness;
                RootFrameBorder.Padding = new Thickness(
                    resize.Left + 4,
                    resize.Top + 4,
                    resize.Right + 4,
                    resize.Bottom + 4);
                MaxRestoreButton.ToolTip = "向下还原";
                MaxRestoreGlyph.Data = Geometry.Parse(
                    "M2.4,0.6 H8.1 A0.8,0.8 0 0 1 8.9,1.4 V7.1 M1.4,2.4 H7.1 A0.8,0.8 0 0 1 7.9,3.2 V8.1 A0.8,0.8 0 0 1 7.1,8.9 H1.4 A0.8,0.8 0 0 1 0.6,8.1 V3.2 A0.8,0.8 0 0 1 1.4,2.4 Z");
            }
            else
            {
                RootFrameBorder.Padding = new Thickness(0);
                MaxRestoreButton.ToolTip = "最大化";
                MaxRestoreGlyph.Data = Geometry.Parse(
                    "M1.5,0.6 H8 A0.9,0.9 0 0 1 8.9,1.5 V8 A0.9,0.9 0 0 1 8,8.9 H1.5 A0.9,0.9 0 0 1 0.6,8 V1.5 A0.9,0.9 0 0 1 1.5,0.6 Z");
            }

            SyncGlassRegion();
        }

        // ==================== PRE-WARMED BACKGROUND TAB POOL ====================

        private int GetTargetPrewarmPoolCapacity() => IsVisible ? MaxPrewarmedThisPcHosts : 1;

        private void NotifyTabStripInteraction()
        {
            if (_isClosingWindow || _skipSessionPersistence)
                return;

            // Postpone background prewarm & COM teardown while user is actively opening/closing/switching tabs
            // so WPF tab animations and click handlers never contend with synchronous Shell COM calls.
            if (_prewarmIdleTimer.IsEnabled)
            {
                _prewarmIdleTimer.Stop();
                _prewarmIdleTimer.Interval = TimeSpan.FromMilliseconds(900);
                _prewarmIdleTimer.Start();
            }

            if (_deferredDisposeTimer.IsEnabled)
            {
                _deferredDisposeTimer.Stop();
                _deferredDisposeTimer.Interval = TimeSpan.FromMilliseconds(380);
                _deferredDisposeTimer.Start();
            }
        }

        private void PrewarmIdleTimer_Tick(object? sender, EventArgs e)
        {
            _prewarmIdleTimer.Stop();
            _prewarmScheduled = false;

            if (!_enableAutoPrewarm || _isClosingWindow)
                return;

            if (_closingTabs.Count > 0 || _activeOpenAnimCount > 0 || _pendingDisposeTabs.Count > 0)
            {
                SchedulePrewarmThisPcHost(delayMs: 650);
                return;
            }

            int targetCapacity = GetTargetPrewarmPoolCapacity();
            if (_prewarmedThisPcHosts.Count < targetCapacity)
            {
                EnsurePrewarmedThisPcHostReady();
                if (_prewarmedThisPcHosts.Count < targetCapacity)
                {
                    SchedulePrewarmThisPcHost(delayMs: 750);
                }
            }
        }

        private void SchedulePrewarmThisPcHost(int delayMs = 900)
        {
            if (!_enableAutoPrewarm || _isClosingWindow)
                return;

            if (_prewarmedThisPcHosts.Count >= GetTargetPrewarmPoolCapacity())
                return;

            _prewarmScheduled = true;
            _prewarmIdleTimer.Stop();
            _prewarmIdleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, delayMs));
            _prewarmIdleTimer.Start();
        }

        internal void ScheduleSilentStandbyPrewarm()
        {
            if (!_enableAutoPrewarm || _isClosingWindow || _prewarmedThisPcHosts.Count > 0 || _prewarmScheduled)
                return;

            _prewarmScheduled = true;
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromMilliseconds(600)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _prewarmScheduled = false;
                if (!_enableAutoPrewarm || _isClosingWindow || IsVisible || _tabs.Count > 0 || _prewarmedThisPcHosts.Count > 0)
                    return;

                try
                {
                    ApplyTemplate();
                    double w = Width >= MinWidth ? Width : 1160;
                    double h = Height >= MinHeight ? Height : 760;
                    Measure(new Size(w, h));
                    Arrange(new Rect(0, 0, w, h));
                    if (_cachedThisPcPidl == IntPtr.Zero)
                    {
                        _cachedThisPcPidl = PidlManager.CreateThisPcPidl();
                    }
                    HydrateBookmarkIconsDeferred();
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("silent-standby-prewarm-failed", ex);
                }
            };
            timer.Start();
        }

        internal void EnsurePrewarmedThisPcHostReady()
        {
            if (_isClosingWindow || _prewarmedThisPcHosts.Count >= MaxPrewarmedThisPcHosts)
                return;

            if (_cachedThisPcPidl == IntPtr.Zero)
            {
                _cachedThisPcPidl = PidlManager.CreateThisPcPidl();
            }
            if (_cachedThisPcPidl == IntPtr.Zero)
                return;

            var host = new ExplorerBrowserHost(_cachedThisPcPidl, _showPreviewPane)
            {
                Visibility = Visibility.Hidden
            };
            _prewarmedThisPcHosts.Add(host);
            BrowserStackGrid.Children.Insert(0, host);
        }

        internal void DiscardPrewarmedHost()
        {
            _prewarmIdleTimer.Stop();
            _prewarmScheduled = false;
            if (_prewarmedThisPcHosts.Count == 0)
                return;

            ExplorerBrowserHost[] hosts = _prewarmedThisPcHosts.ToArray();
            _prewarmedThisPcHosts.Clear();
            foreach (ExplorerBrowserHost host in hosts)
            {
                BrowserStackGrid.Children.Remove(host);
                host.Dispose();
            }
        }

        private void TrimPrewarmedPoolTo(int maxKeep)
        {
            while (_prewarmedThisPcHosts.Count > Math.Max(0, maxKeep))
            {
                int last = _prewarmedThisPcHosts.Count - 1;
                ExplorerBrowserHost extra = _prewarmedThisPcHosts[last];
                _prewarmedThisPcHosts.RemoveAt(last);
                BrowserStackGrid.Children.Remove(extra);
                extra.Dispose();
            }
        }

        private ExplorerBrowserHost? TryConsumePrewarmedHost(IntPtr targetPidl)
        {
            if (_prewarmedThisPcHosts.Count == 0 || _cachedThisPcPidl == IntPtr.Zero || targetPidl == IntPtr.Zero)
                return null;

            int last = _prewarmedThisPcHosts.Count - 1;
            ExplorerBrowserHost adopted = _prewarmedThisPcHosts[last];
            _prewarmedThisPcHosts.RemoveAt(last);
            adopted.SetPreviewPaneVisible(_showPreviewPane);
            return adopted;
        }

        private bool TryRecycleClosedHostForPrewarm(ExplorerTabItem tab)
        {
            if (_skipSessionPersistence || !_enableAutoPrewarm || _isClosingWindow || !IsVisible)
                return false;

            if (_prewarmedThisPcHosts.Count >= MaxPrewarmedThisPcHosts || _cachedThisPcPidl == IntPtr.Zero)
                return false;

            ExplorerBrowserHost host = tab.BrowserHost;
            if (host.Handle == IntPtr.Zero ||
                host.DirectUiHwnd == IntPtr.Zero ||
                host.IsShowingSearchResults ||
                host.IsSearchRunning ||
                !BrowserStackGrid.Children.Contains(host))
            {
                return false;
            }

            if (!PidlManager.AreEqual(tab.CurrentPidl, _cachedThisPcPidl) ||
                !host.IsFolderNavigationComplete(_cachedThisPcPidl) ||
                host.GetItemCounts().SelectedItems != 0)
            {
                return false;
            }

            NativeMethods.ShowWindow(host.Handle, NativeMethods.SW_HIDE);
            host.Visibility = Visibility.Hidden;
            tab.DisposeWithoutBrowserHost();
            host.ResetForPrewarmReuse();
            host.SetPreviewPaneVisible(_showPreviewPane);
            _prewarmedThisPcHosts.Add(host);
            return true;
        }

        // ==================== TAB LIFECYCLE, ANIMATION & SESSION HISTORY ====================

        public ExplorerTabItem AddNewTab(IntPtr targetPidl, bool activate = true) =>
            AddNewTab(targetPidl, activate, animateOpen: !_skipSessionPersistence, deferHostMount: false);

        public ExplorerTabItem AddNewTab(IntPtr targetPidl, bool activate, bool animateOpen, bool deferHostMount = false) =>
            AddNewTabCore(targetPidl, activate, animateOpen, deferHostMount, insertIndex: -1);

        internal ExplorerTabItem AddNewTabCore(IntPtr targetPidl, bool activate, bool animateOpen, bool deferHostMount, int insertIndex)
        {
            IntPtr effectivePidl = targetPidl != IntPtr.Zero
                ? PidlManager.Clone(targetPidl)
                : PidlManager.CreateThisPcPidl();

            try
            {
                ExplorerBrowserHost? adoptedHost = deferHostMount ? null : TryConsumePrewarmedHost(effectivePidl);
                var tab = new ExplorerTabItem(effectivePidl, _showPreviewPane, adoptedHost);
                ExplorerBrowserHost host = tab.BrowserHost;

                bool deferColdMountForAnim =
                    animateOpen &&
                    adoptedHost == null &&
                    !deferHostMount &&
                    !_skipSessionPersistence &&
                    TabDragWin32Helper.AreClientAreaAnimationsEnabled();

                host.Visibility = (activate && !deferColdMountForAnim) ? Visibility.Visible : Visibility.Hidden;

                host.NavigationCompleted += (_, args) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    CancelSearchForNavigation(tab);
                    tab.UpdateFromNavigation(args.FolderPidl);
                    RecordRecentFolder(tab);
                    bool allowSlide = _suppressNextBreadcrumbSlideTabId != tab.Id;
                    if (!allowSlide)
                    {
                        _suppressNextBreadcrumbSlideTabId = null;
                    }
                    if (_awaitingRevealTabs.Contains(tab))
                    {
                        RevealMountedColdTab(tab);
                    }
                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        SyncChromeWithSelectedTab(computeBytes: false, allowBreadcrumbSlide: allowSlide);
                        RefreshShellViewRegistration();
                    }
                    ScheduleSessionSave();
                };

                host.NavigationStarting += (_, _) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    CancelSearchForNavigation(tab);
                    if (ReferenceEquals(tab, _selectedTab)) _shellViewRegistration.Dispose();
                };

                host.NavigationFailed += (_, message) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    if (_suppressNextBreadcrumbSlideTabId == tab.Id)
                    {
                        _suppressNextBreadcrumbSlideTabId = null;
                    }
                    if (_awaitingRevealTabs.Contains(tab))
                    {
                        RevealMountedColdTab(tab);
                    }
                    tab.NotifyNavigationFailed();
                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        UpdateNavigationButtonsState();
                    }
                    SetTransientStatus(message);
                };

                host.FolderMiddleClicked += (_, args) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    AddNewTab(args.TargetFolderPidl, activate: false, animateOpen: !_skipSessionPersistence);
                    SetTransientStatus("已在后台新标签页打开文件夹");
                };

                host.BlankAreaDoubleClicked += (_, _) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    _suppressNextBreadcrumbSlideTabId = tab.Id;
                    SetTransientStatus("已返回上一级");
                };

                host.ViewInteractionOccurred += (_, _) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        if (AddressEditGrid.Visibility == Visibility.Visible && host.IsNativeFocusInside())
                            ExitAddressEditMode();
                        UpdateCommandBarAndStatus(computeBytes: true);
                    }
                };

                host.SelectionPossiblyChanged += (_, _) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        ScheduleImmediateSelectionSync();
                    }
                };

                host.SearchStateChanged += (_, _) =>
                {
                    if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                        return;

                    if (_suppressNextBreadcrumbSlideTabId == tab.Id)
                    {
                        _suppressNextBreadcrumbSlideTabId = null;
                    }

                    if (ReferenceEquals(tab, _selectedTab))
                    {
                        if (!host.IsShowingSearchResults)
                        {
                            tab.SearchQuery = string.Empty;
                            tab.ResetSearchFilters();
                            SetSearchBoxTextSilently(string.Empty);
                            SyncSearchFilterBarForActiveTab();
                        }
                        RebuildBreadcrumbBar(tab, allowSlideAnimation: false);
                        UpdateNavigationButtonsState();
                        SyncStatusTimerState();
                        UpdateCommandBarAndStatus(computeBytes: false);
                        RefreshShellViewRegistration();
                    }
                };

                if (insertIndex >= 0 && insertIndex < _tabs.Count)
                {
                    _tabs.Insert(insertIndex, tab);
                }
                else
                {
                    _tabs.Add(tab);
                }
                RecordRecentFolder(tab);

                NotifyTabStripInteraction();
                if (deferColdMountForAnim)
                {
                    _deferredMountTabs.Add(tab);
                }
                else if (!deferHostMount && !BrowserStackGrid.Children.Contains(host))
                {
                    BrowserStackGrid.Children.Add(host);
                }

                if (animateOpen)
                {
                    AnimateNewTabOpen(tab, deferColdMountForAnim ? () => CompleteDeferredColdMount(tab) : null);
                }
                else if (deferColdMountForAnim)
                {
                    CompleteDeferredColdMount(tab);
                }

                if (activate || (!deferHostMount && _selectedTab == null))
                {
                    ActivateTabCore(tab, focusNativeView: true, allowDeferredMount: deferColdMountForAnim);
                }
                else
                {
                    UpdateCommandBarAndStatus(computeBytes: false);
                }

                if (_enableAutoPrewarm && _prewarmedThisPcHosts.Count < GetTargetPrewarmPoolCapacity())
                {
                    SchedulePrewarmThisPcHost(delayMs: 900);
                }

                ScheduleSessionSave();
                return tab;
            }
            finally
            {
                PidlManager.Free(ref effectivePidl);
            }
        }

        private void BringActiveTabIntoViewSoon(ExplorerTabItem tab)
        {
            if (_isClosingWindow || !ReferenceEquals(_selectedTab, tab))
                return;

            if (TabsItemsControl.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement existing &&
                existing.ActualWidth > 0 &&
                TabsScrollViewer.ScrollableWidth > 0)
            {
                _pendingBringActiveTabIntoView = false;
                existing.BringIntoView();
                return;
            }

            _pendingBringActiveTabIntoView = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (_isClosingWindow || !ReferenceEquals(_selectedTab, tab))
                    return;

                if (TabsItemsControl.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement item)
                {
                    _pendingBringActiveTabIntoView = false;
                    item.BringIntoView();
                }
            }));
        }

        private void HideSiblingBrowserHosts(ExplorerTabItem activeTab)
        {
            foreach (ExplorerTabItem item in _tabs)
            {
                if (ReferenceEquals(item, activeTab))
                    continue;

                item.IsSelected = false;
                if (item.BrowserHost.Handle != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(item.BrowserHost.Handle, NativeMethods.SW_HIDE);
                }
                item.BrowserHost.Visibility = Visibility.Hidden;
            }
        }

        private void RevealMountedColdTab(ExplorerTabItem tab)
        {
            if (!_awaitingRevealTabs.Remove(tab))
                return;

            if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab) || !ReferenceEquals(_selectedTab, tab))
            {
                if (tab.BrowserHost.Handle != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(tab.BrowserHost.Handle, NativeMethods.SW_HIDE);
                }
                tab.BrowserHost.Visibility = Visibility.Hidden;
                return;
            }

            // Atomic swap: size & show newly populated ExplorerBrowser on top BEFORE hiding
            // the temporary visual-cover host underneath so there is zero blank white flash.
            tab.BrowserHost.Visibility = Visibility.Visible;
            if (tab.BrowserHost.Handle != IntPtr.Zero)
            {
                tab.BrowserHost.SyncBrowserRect();
                NativeMethods.SetWindowPos(
                    tab.BrowserHost.Handle,
                    NativeMethods.HWND_TOP,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
            HideSiblingBrowserHosts(tab);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!_isClosingWindow && ReferenceEquals(_selectedTab, tab))
                    tab.BrowserHost.FocusNativeView();
            }));
        }

        private void CompleteDeferredColdMount(ExplorerTabItem tab, bool revealImmediately = false)
        {
            bool wasDeferred = _deferredMountTabs.Remove(tab);
            if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
            {
                _awaitingRevealTabs.Remove(tab);
                return;
            }

            if (!wasDeferred)
            {
                if (revealImmediately && _awaitingRevealTabs.Contains(tab))
                {
                    RevealMountedColdTab(tab);
                }
                return;
            }

            if (!ReferenceEquals(_selectedTab, tab))
                return;

            bool hasPaintedBackdrop = false;
            foreach (ExplorerTabItem item in _tabs)
            {
                if (!ReferenceEquals(item, tab) &&
                    !_closingTabs.Contains(item) &&
                    item.BrowserHost.Handle != IntPtr.Zero &&
                    item.BrowserHost.Visibility == Visibility.Visible)
                {
                    hasPaintedBackdrop = true;
                    break;
                }
            }

            bool waitForFirstPaint = hasPaintedBackdrop && !revealImmediately;
            if (!BrowserStackGrid.Children.Contains(tab.BrowserHost))
            {
                // Mount hidden while a painted sibling covers BrowserStackGrid so the unpainted
                // initial Win32 HWND frame never flashes blank white before NavigationCompleted.
                tab.BrowserHost.Visibility = waitForFirstPaint ? Visibility.Hidden : Visibility.Visible;
                BrowserStackGrid.Children.Add(tab.BrowserHost);
            }

            _awaitingRevealTabs.Add(tab);
            if (!waitForFirstPaint || tab.BrowserHost.IsFolderNavigationComplete(tab.CurrentPidl))
            {
                RevealMountedColdTab(tab);
                return;
            }

            // Bounded safety reveal (220ms) for slow/virtual/network targets so the new tab always surfaces promptly.
            var revealFallback = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            revealFallback.Tick += (_, _) =>
            {
                revealFallback.Stop();
                RevealMountedColdTab(tab);
            };
            revealFallback.Start();
        }

        private void AnimateNewTabOpen(ExplorerTabItem tab, Action? onCompleted = null)
        {
            if (_skipSessionPersistence || _isClosingWindow || !TabDragWin32Helper.AreClientAreaAnimationsEnabled())
            {
                onCompleted?.Invoke();
                return;
            }

            TabsItemsControl.UpdateLayout();
            if (TabsItemsControl.ItemContainerGenerator.ContainerFromItem(tab) is UIElement container)
            {
                AdaptiveTabStripPanel.SetOpenProgress(container, 1.0);
                container.Opacity = 1.0;

                var expandAnim = new DoubleAnimation(0.02, 1.0, TimeSpan.FromMilliseconds(165))
                {
                    EasingFunction = s_cubicOutEase,
                    FillBehavior = FillBehavior.Stop
                };
                var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(125))
                {
                    EasingFunction = s_cubicOutEase,
                    FillBehavior = FillBehavior.Stop
                };

                _activeOpenAnimCount++;
                bool finished = false;
                void FinishOpen()
                {
                    if (finished) return;
                    finished = true;
                    _activeOpenAnimCount = Math.Max(0, _activeOpenAnimCount - 1);
                    onCompleted?.Invoke();
                }

                expandAnim.Completed += (_, _) => FinishOpen();
                container.BeginAnimation(AdaptiveTabStripPanel.OpenProgressProperty, expandAnim);
                container.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
                return;
            }

            onCompleted?.Invoke();
        }

        public void ActivateTab(ExplorerTabItem tab, bool focusNativeView = true) =>
            ActivateTabCore(tab, focusNativeView, allowDeferredMount: false);

        private void ActivateTabCore(ExplorerTabItem tab, bool focusNativeView, bool allowDeferredMount)
        {
            if (_isClosingWindow || _closingTabs.Contains(tab) || !_tabs.Contains(tab))
                return;

            NotifyTabStripInteraction();
            if (!allowDeferredMount)
            {
                _deferredMountTabs.Remove(tab);
                _awaitingRevealTabs.Remove(tab);
            }

            bool isDeferredUnmounted = _deferredMountTabs.Contains(tab) && !BrowserStackGrid.Children.Contains(tab.BrowserHost);
            if (!isDeferredUnmounted && !BrowserStackGrid.Children.Contains(tab.BrowserHost))
            {
                BrowserStackGrid.Children.Add(tab.BrowserHost);
            }

            if (!ReferenceEquals(_selectedTab, tab))
            {
                _selectedTab?.BrowserHost.CancelPendingWpfEditorFocus();
                _selectedTab?.BrowserHost.CancelExternalSelection();
            }
            _selectedTab = tab;
            EnsureActiveTabVisible();
            BringActiveTabIntoViewSoon(tab);

            tab.IsSelected = true;
            if (isDeferredUnmounted)
            {
                // Keep the previously visible BrowserHost painted underneath during the 165ms open glide
                // so cold tab opens never flash a blank white canvas before the new host finishes first paint.
                tab.BrowserHost.Visibility = Visibility.Hidden;
                foreach (ExplorerTabItem item in _tabs)
                {
                    if (!ReferenceEquals(item, tab))
                    {
                        item.IsSelected = false;
                    }
                }
            }
            else
            {
                // Sync & bring the newly active host on top BEFORE hiding siblings (zero white flash,
                // and SyncBrowserRect dirty-check makes unchanged-size switches sub-millisecond).
                tab.BrowserHost.Visibility = Visibility.Visible;
                if (tab.BrowserHost.Handle != IntPtr.Zero)
                {
                    tab.BrowserHost.SyncBrowserRect();
                    NativeMethods.SetWindowPos(
                        tab.BrowserHost.Handle,
                        NativeMethods.HWND_TOP,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                }

                HideSiblingBrowserHosts(tab);
            }

            // Defer cross-process IShellWindows COM IPC by one frame so tab clicks never stall UI paint.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_isClosingWindow && ReferenceEquals(_selectedTab, tab))
                {
                    RefreshShellViewRegistration();
                }
            }));

            ExitAddressEditMode();
            SyncChromeWithSelectedTab(computeBytes: false, allowBreadcrumbSlide: false);
            SetSearchBoxTextSilently(tab.SearchQuery);
            SyncSearchFilterBarForActiveTab();
            ScheduleSessionSave();

            if (focusNativeView && !_deferredMountTabs.Contains(tab))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (ReferenceEquals(_selectedTab, tab))
                        tab.BrowserHost.FocusNativeView();
                }));
            }
        }

        private void SyncChromeWithSelectedTab(bool computeBytes = false, bool allowBreadcrumbSlide = false)
        {
            if (_selectedTab == null)
                return;

            if (!AddressTextBox.IsKeyboardFocusWithin)
            {
                AddressTextBox.Text = _selectedTab.AddressText;
            }

            AddressFolderIcon.Source = _selectedTab.Icon;
            Title = string.IsNullOrWhiteSpace(_selectedTab.Title) ? "此电脑" : _selectedTab.Title;
            SearchPlaceholderText.Text = $"在 {_selectedTab.Title} 中搜索";

            RebuildBreadcrumbBar(_selectedTab, allowBreadcrumbSlide);
            UpdateBookmarkStarVisual();
            UpdateNavigationButtonsState();
            UpdateViewModeIndicator();
            UpdateCommandBarAndStatus(computeBytes);
        }

        internal void RefreshShellViewRegistration()
        {
            ExplorerTabItem? tab = _selectedTab;
            if (_skipSessionPersistence || _isClosingWindow || !IsVisible || tab == null ||
                string.IsNullOrWhiteSpace(tab.FileSystemPath) ||
                !ShellIntegrationService.IsDefaultExplorerEnabled() ||
                !tab.BrowserHost.IsFolderNavigationComplete(tab.CurrentPidl))
            {
                _shellViewRegistration.Dispose();
                return;
            }
            _shellViewRegistration.Update(new WindowInteropHelper(this).Handle, tab.CurrentPidl,
                tab.BrowserHost.AcquireShellViewPointer, activate: BringWindowToFront,
                isEnabled: () => !_isClosingWindow && IsVisible && ReferenceEquals(_selectedTab, tab) &&
                    !tab.IsClosing && tab.BrowserHost.IsFolderNavigationComplete(tab.CurrentPidl) &&
                    ShellIntegrationService.IsDefaultExplorerEnabled(),
                onSelection: (child, flags) =>
                {
                    if (!ReferenceEquals(_selectedTab, tab) || _isClosingWindow || tab.IsClosing) return;
                    if ((flags & ShellConstants.SVSI_DESELECTOTHERS) != 0)
                        EnsureShellSelectionWindowVisible(tab);
                    tab.BrowserHost.ObserveShellSelection(child, flags);
                });
        }

        private void EnsureShellSelectionWindowVisible(ExplorerTabItem tab)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (NativeMethods.GetForegroundWindow() != hwnd || NativeMethods.IsIconic(hwnd) ||
                !NativeMethods.IsWindowVisible(hwnd))
                BringWindowToFront();

            // A hidden caller can apply SW_HIDE to our HWND as the Shell command
            // returns. Repair only a native/WPF visibility mismatch, never undo a
            // user minimizing, closing, switching tabs or leaving the app.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (!_isClosingWindow && IsVisible && ReferenceEquals(tab, _selectedTab) && !tab.IsClosing &&
                    !NativeMethods.IsIconic(hwnd) && !NativeMethods.IsWindowVisible(hwnd))
                    BringWindowToFront();
            }));
        }

        private void PushClosedTabSnapshot(ExplorerTabItem tab)
        {
            if (_closedTabs.Count >= MaxClosedTabSnapshots)
            {
                var trimmed = _closedTabs.ToArray();
                _closedTabs.Clear();
                for (int i = Math.Min(trimmed.Length - 1, MaxClosedTabSnapshots - 2); i >= 0; i--)
                    _closedTabs.Push(trimmed[i]);
            }
            _closedTabs.Push(tab.CreateClosedSnapshot());
        }

        private int CountLiveTabs()
        {
            int live = 0;
            foreach (ExplorerTabItem item in _tabs)
            {
                if (!_closingTabs.Contains(item))
                    live++;
            }
            return live;
        }

        private ExplorerTabItem? FindNextLiveTabAfterClosing(int closingIndex, ExplorerTabItem closingTab)
        {
            for (int i = closingIndex + 1; i < _tabs.Count; i++)
            {
                ExplorerTabItem candidate = _tabs[i];
                if (!ReferenceEquals(candidate, closingTab) && !_closingTabs.Contains(candidate))
                    return candidate;
            }

            for (int i = closingIndex - 1; i >= 0; i--)
            {
                ExplorerTabItem candidate = _tabs[i];
                if (!ReferenceEquals(candidate, closingTab) && !_closingTabs.Contains(candidate))
                    return candidate;
            }

            return null;
        }

        private void DeferredDisposeTimer_Tick(object? sender, EventArgs e)
        {
            _deferredDisposeTimer.Stop();

            if (_isClosingWindow)
            {
                FlushPendingDisposedTabs();
                return;
            }

            if (_closingTabs.Count > 0 || _activeOpenAnimCount > 0)
            {
                _deferredDisposeTimer.Interval = TimeSpan.FromMilliseconds(260);
                _deferredDisposeTimer.Start();
                return;
            }

            while (_pendingDisposeQueue.Count > 0)
            {
                ExplorerTabItem next = _pendingDisposeQueue.Dequeue();
                if (_pendingDisposeTabs.Remove(next))
                {
                    BrowserStackGrid.Children.Remove(next.BrowserHost);
                    next.Dispose();
                    break;
                }
            }

            if (_pendingDisposeTabs.Count > 0)
            {
                _deferredDisposeTimer.Interval = TimeSpan.FromMilliseconds(110);
                _deferredDisposeTimer.Start();
            }
            else if (_enableAutoPrewarm && _prewarmedThisPcHosts.Count < GetTargetPrewarmPoolCapacity())
            {
                SchedulePrewarmThisPcHost(delayMs: 700);
            }
        }

        private void DisposeTabDeferredOrImmediate(ExplorerTabItem tab)
        {
            _deferredMountTabs.Remove(tab);
            _awaitingRevealTabs.Remove(tab);

            if (_isClosingWindow || _skipSessionPersistence)
            {
                _pendingDisposeTabs.Remove(tab);
                BrowserStackGrid.Children.Remove(tab.BrowserHost);
                tab.Dispose();
                return;
            }

            if (TryRecycleClosedHostForPrewarm(tab))
            {
                return;
            }

            if (!_pendingDisposeTabs.Add(tab))
                return;

            _pendingDisposeQueue.Enqueue(tab);
            _deferredDisposeTimer.Stop();
            _deferredDisposeTimer.Interval = TimeSpan.FromMilliseconds(380);
            _deferredDisposeTimer.Start();
        }

        private void FlushPendingDisposedTabs()
        {
            _deferredDisposeTimer.Stop();
            _pendingDisposeQueue.Clear();
            if (_pendingDisposeTabs.Count == 0)
                return;

            ExplorerTabItem[] pending = _pendingDisposeTabs.ToArray();
            _pendingDisposeTabs.Clear();
            foreach (ExplorerTabItem tab in pending)
            {
                BrowserStackGrid.Children.Remove(tab.BrowserHost);
                tab.Dispose();
            }
        }

        private void DetachAndDisposeTabFromCurrentWindow(ExplorerTabItem tab)
        {
            if (tab == null)
                return;

            _closingTabs.Remove(tab);
            _deferredMountTabs.Remove(tab);
            int index = _tabs.IndexOf(tab);
            if (index < 0)
                return;

            ClearDragHoverState();

            bool wasSelected = ReferenceEquals(tab, _selectedTab);
            ExplorerTabItem? nextTab = wasSelected ? FindNextLiveTabAfterClosing(index, tab) : null;
            if (wasSelected)
            {
                _shellViewRegistration.Dispose();
            }

            _tabs.RemoveAt(index);

            // Switch to neighbor FIRST before hiding the closing BrowserHost (zero white flash),
            // then recycle or defer synchronous COM teardown until animations/clicks settle.
            if (wasSelected && nextTab != null)
            {
                ActivateTab(nextTab, focusNativeView: true);
            }
            else if (wasSelected)
            {
                _selectedTab = null;
            }

            if (tab.BrowserHost.Handle != IntPtr.Zero)
            {
                NativeMethods.ShowWindow(tab.BrowserHost.Handle, NativeMethods.SW_HIDE);
            }
            tab.BrowserHost.Visibility = Visibility.Hidden;

            // If we just hid a tab that was temporarily covering a deferred/unrevealed cold active tab,
            // surface the active tab immediately so the viewport never falls back to blank white.
            if (!wasSelected && _selectedTab != null &&
                (_deferredMountTabs.Contains(_selectedTab) || _awaitingRevealTabs.Contains(_selectedTab)))
            {
                CompleteDeferredColdMount(_selectedTab, revealImmediately: true);
            }

            if (!wasSelected || nextTab == null)
            {
                UpdateCommandBarAndStatus(computeBytes: false);
            }

            DisposeTabDeferredOrImmediate(tab);
            ScheduleSessionSave();
        }

        public void CloseTab(ExplorerTabItem tab)
        {
            if (tab == null || _closingTabs.Contains(tab))
                return;

            int index = _tabs.IndexOf(tab);
            if (index < 0)
                return;

            if (CountLiveTabs() <= 1)
            {
                Close();
                return;
            }

            PushClosedTabSnapshot(tab);

            FrameworkElement? container = (!_skipSessionPersistence && !_isClosingWindow && TabDragWin32Helper.AreClientAreaAnimationsEnabled())
                ? GetTabContainer(tab)
                : null;

            if (container == null)
            {
                DetachAndDisposeTabFromCurrentWindow(tab);
                return;
            }

            AnimateAndCloseTab(tab, index, container);
        }

        private void AnimateAndCloseTab(ExplorerTabItem tab, int index, FrameworkElement container)
        {
            NotifyTabStripInteraction();
            _closingTabs.Add(tab);
            _deferredMountTabs.Remove(tab);
            tab.IsClosing = true;
            if (ReferenceEquals(TabDragCoordinator.Shared.ActiveDraggedTab, tab))
            {
                TabDragCoordinator.Shared.CancelActiveDrag(animateFlyBack: false);
            }
            ClearDragHoverState();
            container.IsHitTestVisible = false;

            bool wasSelected = ReferenceEquals(tab, _selectedTab);
            ExplorerTabItem? nextTab = wasSelected ? FindNextLiveTabAfterClosing(index, tab) : null;
            if (wasSelected)
            {
                _shellViewRegistration.Dispose();
                if (nextTab != null)
                {
                    ActivateTab(nextTab, focusNativeView: true);
                }
                else
                {
                    tab.IsSelected = false;
                    _selectedTab = null;
                }
            }
            else
            {
                tab.IsSelected = false;
            }

            if (tab.BrowserHost.Handle != IntPtr.Zero)
            {
                NativeMethods.ShowWindow(tab.BrowserHost.Handle, NativeMethods.SW_HIDE);
            }
            tab.BrowserHost.Visibility = Visibility.Hidden;

            // If we just hid a tab that was temporarily covering a deferred/unrevealed cold active tab,
            // surface the active tab immediately so the viewport never falls back to blank white.
            if (!wasSelected && _selectedTab != null &&
                (_deferredMountTabs.Contains(_selectedTab) || _awaitingRevealTabs.Contains(_selectedTab)))
            {
                CompleteDeferredColdMount(_selectedTab, revealImmediately: true);
            }

            if (!wasSelected || nextTab == null)
            {
                UpdateCommandBarAndStatus(computeBytes: false);
            }

            ScheduleSessionSave();

            double startProgress = AdaptiveTabStripPanel.GetOpenProgress(container);
            if (double.IsNaN(startProgress) || startProgress <= 0.01)
                startProgress = 1.0;
            double startOpacity = double.IsNaN(container.Opacity) ? 1.0 : container.Opacity;

            // Fade opacity out cleanly within 90ms while still wide (zero squished micro-box),
            // and glide slot width smoothly all the way to 0.0px over 160ms (zero 10px end-snap).
            var collapseAnim = new DoubleAnimation(startProgress, 0.0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = s_cubicOutEase
            };
            var fadeAnim = new DoubleAnimation(startOpacity, 0.0, TimeSpan.FromMilliseconds(90))
            {
                EasingFunction = s_cubicOutEase
            };

            bool completed = false;
            void FinishClose()
            {
                if (completed)
                    return;
                completed = true;

                container.BeginAnimation(AdaptiveTabStripPanel.OpenProgressProperty, null);
                container.BeginAnimation(UIElement.OpacityProperty, null);
                container.IsHitTestVisible = true;
                AdaptiveTabStripPanel.SetOpenProgress(container, 1.0);
                container.Opacity = 1.0;

                if (_isClosingWindow || !_closingTabs.Remove(tab))
                    return;

                int currentIdx = _tabs.IndexOf(tab);
                if (currentIdx >= 0)
                {
                    _tabs.RemoveAt(currentIdx);
                }
                DisposeTabDeferredOrImmediate(tab);
                if (wasSelected && _selectedTab == null)
                {
                    UpdateCommandBarAndStatus(computeBytes: false);
                }
                ScheduleSessionSave();
            }

            collapseAnim.Completed += (_, _) => FinishClose();
            container.BeginAnimation(AdaptiveTabStripPanel.OpenProgressProperty, collapseAnim);
            container.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        }

        public ExplorerTabItem? DuplicateTab(ExplorerTabItem sourceTab)
        {
            if (sourceTab == null || !_tabs.Contains(sourceTab))
                return null;

            ClosedTabSnapshot snap = sourceTab.CreateClosedSnapshot();
            IntPtr pidl = sourceTab.CurrentPidl != IntPtr.Zero
                ? PidlManager.Clone(sourceTab.CurrentPidl)
                : PidlManager.CreateThisPcPidl();

            try
            {
                int srcIdx = _tabs.IndexOf(sourceTab);
                ExplorerTabItem dup = AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence);
                dup.RestoreHistoryFromSnapshot(snap);

                int dupIdx = _tabs.IndexOf(dup);
                if (srcIdx >= 0 && dupIdx >= 0 && dupIdx != srcIdx + 1 && srcIdx + 1 < _tabs.Count)
                {
                    _tabs.Move(dupIdx, srcIdx + 1);
                }

                UpdateNavigationButtonsState();
                ScheduleSessionSave();
                return dup;
            }
            finally
            {
                PidlManager.Free(ref pidl);
            }
        }

        private enum MovedTabRestoreOutcome
        {
            Ready,
            UserInteracted,
            Failed
        }

        public Task<MainWindow?> MoveTabToNewWindowAsync(ExplorerTabItem tab, Point? screenTopLeftDip = null)
        {
            App? app = App.CurrentApp;
            if (app == null) return Task.FromResult<MainWindow?>(null);
            return TransferTabAsync(
                tab,
                (pidl, snapshot) => app.OpenTabInIndependentWindowAsync(
                    pidl, snapshot, cascadeFrom: screenTopLeftDip.HasValue ? null : this, screenTopLeftDip: screenTopLeftDip),
                closeNewWindowOnFailure: true);
        }

        internal Task<MainWindow?> TransferTabAsync(
            ExplorerTabItem tab,
            Func<IntPtr, ClosedTabSnapshot, Task<(MainWindow Window, ExplorerTabItem Tab)>> openWindow,
            bool closeNewWindowOnFailure = false) =>
            TransferTabAsync(tab, openWindow, closeNewWindowOnFailure, allowSingleTabTransfer: false);

        internal async Task<MainWindow?> TransferTabAsync(
            ExplorerTabItem tab,
            Func<IntPtr, ClosedTabSnapshot, Task<(MainWindow Window, ExplorerTabItem Tab)>> openWindow,
            bool closeNewWindowOnFailure,
            bool allowSingleTabTransfer)
        {
            if (tab == null || !_tabs.Contains(tab) || (!allowSingleTabTransfer && _tabs.Count <= 1) || !_movingTabs.Add(tab))
                return null;

            string sourceQuery = tab.SearchQuery;
            int sourceSearchVersion = tab.BrowserHost.SearchRequestVersion;
            bool deferredSearch = _searchDebounceTimer.IsEnabled && ReferenceEquals(_pendingSearchTab, tab);
            if (deferredSearch)
            {
                _searchDebounceTimer.Stop();
                _pendingSearchTab = null;
            }

            IntPtr clonedPidl = IntPtr.Zero;
            bool sourceConsumed = false;
            bool sourceQueryChanged = false;
            void OnSourcePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(ExplorerTabItem.SearchQuery)) sourceQueryChanged = true;
            }
            tab.PropertyChanged += OnSourcePropertyChanged;
            bool SourceStillMatches() =>
                !sourceQueryChanged && !_isClosingWindow && _tabs.Contains(tab) &&
                tab.BrowserHost.SearchRequestVersion == sourceSearchVersion &&
                PidlManager.AreEqual(tab.CurrentPidl, clonedPidl) &&
                !tab.BrowserHost.HasRequestedDifferentFolder(clonedPidl);

            try
            {
                clonedPidl = tab.CurrentPidl != IntPtr.Zero ? PidlManager.Clone(tab.CurrentPidl) : PidlManager.CreateThisPcPidl();
                int maxResults = tab.BrowserHost.IsShowingSearchResults
                    ? tab.BrowserHost.CurrentSearchMaxResults : ExplorerBrowserHost.DefaultMaxSearchResults;
                var (destination, moved) = await openWindow(clonedPidl, tab.CreateClosedSnapshot());
                MovedTabRestoreOutcome outcome = await destination.RestoreMovedTabViewCoreAsync(moved, clonedPidl, sourceQuery, maxResults);
                if (outcome == MovedTabRestoreOutcome.Failed)
                {
                    if (closeNewWindowOnFailure && !ReferenceEquals(destination, this) &&
                        !destination.IsClosingOrClosed && destination.Tabs.Contains(moved))
                    {
                        if (destination.Tabs.Count == 1)
                        {
                            destination.PrepareForForceExit(skipPerWindowSave: true);
                            destination.Close();
                        }
                        else destination.DetachAndDisposeTabFromCurrentWindow(moved);
                    }
                    if (!_isClosingWindow) SetTransientStatus("目标视图未就绪，已保留原标签页。");
                    return null;
                }

                if (SourceStillMatches())
                {
                    if (_tabs.Count == 1) Close();
                    else DetachAndDisposeTabFromCurrentWindow(tab);
                    sourceConsumed = true;
                }
                return destination;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("move-tab-failed", ex);
                SetTransientStatus("移动标签页失败，已保留原标签页。");
                return null;
            }
            finally
            {
                tab.PropertyChanged -= OnSourcePropertyChanged;
                bool resume = deferredSearch && !sourceConsumed && SourceStillMatches();
                PidlManager.Free(ref clonedPidl);
                _movingTabs.Remove(tab);
                if (resume && _pendingSearchTab == null)
                {
                    _pendingSearchTab = tab;
                    _searchDebounceTimer.Start();
                }
                else if (resume && !ReferenceEquals(_pendingSearchTab, tab))
                {
                    // Another tab now owns the window's timer. Run the suspended request independently.
                    _ = RunDebouncedSearchAsync(tab);
                }
            }
        }

        internal async Task<bool> RestoreMovedTabViewAsync(ExplorerTabItem tab, IntPtr folder, string query, int maxResults) =>
            await RestoreMovedTabViewCoreAsync(tab, folder, query, maxResults) != MovedTabRestoreOutcome.Failed;

        private async Task<MovedTabRestoreOutcome> RestoreMovedTabViewCoreAsync(ExplorerTabItem tab, IntPtr folder, string query, int maxResults)
        {
            var host = tab.BrowserHost;
            int searchVersion = host.SearchRequestVersion;
            bool editedQuery = !string.IsNullOrEmpty(tab.SearchQuery);
            void OnSearchTextChanged(object sender, TextChangedEventArgs e)
            {
                if (!_suppressSearchTextChanged && ReferenceEquals(tab, _selectedTab)) editedQuery = true;
            }
            MovedTabRestoreOutcome CheckOutcome(bool completed)
            {
                if (_isClosingWindow || !_tabs.Contains(tab)) return MovedTabRestoreOutcome.Failed;
                if (editedQuery || host.SearchRequestVersion != searchVersion || host.HasRequestedDifferentFolder(folder))
                    return MovedTabRestoreOutcome.UserInteracted;
                return completed ? MovedTabRestoreOutcome.Ready : MovedTabRestoreOutcome.Failed;
            }

            SearchTextBox.TextChanged += OnSearchTextChanged;
            try
            {
                bool navigated = await host.WaitForFolderNavigationAsync(folder);
                // NavigationCompleted updates the tab and search box in a posted dispatcher callback.
                await Dispatcher.Yield(DispatcherPriority.Background);
                var outcome = CheckOutcome(navigated && host.IsFolderNavigationComplete(folder));
                string normalizedQuery = (query ?? string.Empty).Trim();
                if (outcome != MovedTabRestoreOutcome.Ready || normalizedQuery.Length == 0) return outcome;

                tab.SearchQuery = normalizedQuery;
                if (ReferenceEquals(tab, _selectedTab)) SetSearchBoxTextSilently(normalizedQuery);
                bool completed = await host.StartSearchForMoveAsync(normalizedQuery, folder, tab.FileSystemPath, maxResults);
                return CheckOutcome(completed);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("move-tab-restore-failed", ex);
                return CheckOutcome(false);
            }
            finally { SearchTextBox.TextChanged -= OnSearchTextChanged; }
        }

        private void CloseTabsToRight(ExplorerTabItem pivotTab)
        {
            int pivotIdx = _tabs.IndexOf(pivotTab);
            if (pivotIdx < 0 || pivotIdx >= _tabs.Count - 1)
                return;

            ClearDragHoverState();
            var victims = new List<ExplorerTabItem>();
            bool selectedWasRemoved = false;

            for (int i = _tabs.Count - 1; i > pivotIdx; i--)
            {
                ExplorerTabItem victim = _tabs[i];
                bool alreadyClosing = _closingTabs.Remove(victim);
                if (ReferenceEquals(victim, _selectedTab))
                {
                    selectedWasRemoved = true;
                }
                if (!alreadyClosing)
                {
                    PushClosedTabSnapshot(victim);
                }
                _tabs.RemoveAt(i);
                victims.Add(victim);
            }

            if (selectedWasRemoved && _tabs.Count > 0)
            {
                ActivateTab(pivotTab, focusNativeView: true);
            }

            foreach (ExplorerTabItem victim in victims)
            {
                if (victim.BrowserHost.Handle != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(victim.BrowserHost.Handle, NativeMethods.SW_HIDE);
                }
                victim.BrowserHost.Visibility = Visibility.Hidden;
                DisposeTabDeferredOrImmediate(victim);
            }

            if (!selectedWasRemoved)
            {
                UpdateCommandBarAndStatus(computeBytes: false);
            }

            ScheduleSessionSave();
        }

        private void CloseOtherTabs(ExplorerTabItem keepTab)
        {
            if (!_tabs.Contains(keepTab) || _tabs.Count <= 1)
                return;

            ClearDragHoverState();
            var victims = new List<ExplorerTabItem>();

            for (int i = _tabs.Count - 1; i >= 0; i--)
            {
                ExplorerTabItem candidate = _tabs[i];
                if (ReferenceEquals(candidate, keepTab))
                    continue;

                bool alreadyClosing = _closingTabs.Remove(candidate);
                if (!alreadyClosing)
                {
                    PushClosedTabSnapshot(candidate);
                }
                _tabs.RemoveAt(i);
                victims.Add(candidate);
            }

            bool switched = !ReferenceEquals(_selectedTab, keepTab);
            if (switched)
            {
                ActivateTab(keepTab, focusNativeView: true);
            }

            foreach (ExplorerTabItem candidate in victims)
            {
                if (candidate.BrowserHost.Handle != IntPtr.Zero)
                {
                    NativeMethods.ShowWindow(candidate.BrowserHost.Handle, NativeMethods.SW_HIDE);
                }
                candidate.BrowserHost.Visibility = Visibility.Hidden;
                DisposeTabDeferredOrImmediate(candidate);
            }

            if (!switched)
            {
                UpdateCommandBarAndStatus(computeBytes: false);
            }

            ScheduleSessionSave();
        }

        public bool ReopenLastClosedTab()
        {
            while (_closedTabs.Count > 0)
            {
                ClosedTabSnapshot snap = _closedTabs.Pop();
                IntPtr pidl = PidlManager.FromBytes(snap.CurrentPidlBytes);
                if (pidl == IntPtr.Zero && !string.IsNullOrWhiteSpace(snap.CurrentPath))
                {
                    pidl = PidlManager.TryParseLocalOrShellFast(snap.CurrentPath);
                }

                if (pidl != IntPtr.Zero)
                {
                    try
                    {
                        ExplorerTabItem reopened = AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence);
                        reopened.RestoreHistoryFromSnapshot(snap);
                        UpdateNavigationButtonsState();
                        SetTransientStatus($"已恢复标签页：{reopened.Title}");
                        return true;
                    }
                    finally
                    {
                        PidlManager.Free(ref pidl);
                    }
                }
            }

            SetTransientStatus("没有可恢复的已关闭标签页");
            return false;
        }

        // ==================== GLOBAL KEYBOARD ACCELERATORS & MOUSE SIDE BUTTONS ====================

        internal bool HandleMouseSideButton(int xButton)
        {
            if (_selectedTab == null || _isClosingWindow)
                return false;

            if (AddressEditGrid.Visibility == Visibility.Visible)
            {
                ExitAddressEditMode();
            }

            if (xButton == NativeMethods.XBUTTON1)
            {
                bool wasSearch = _selectedTab.BrowserHost.IsShowingSearchResults;
                bool moved = _selectedTab.NavigateHistoryStep(-1);
                if (moved && !wasSearch)
                {
                    _suppressNextBreadcrumbSlideTabId = _selectedTab.Id;
                }
                UpdateNavigationButtonsState();
                return moved;
            }

            if (xButton == NativeMethods.XBUTTON2)
            {
                if (_suppressNextBreadcrumbSlideTabId == _selectedTab.Id)
                {
                    _suppressNextBreadcrumbSlideTabId = null;
                }
                bool moved = _selectedTab.NavigateHistoryStep(+1);
                UpdateNavigationButtonsState();
                return moved;
            }

            return false;
        }

        private async Task OpenNewWindowFromShortcutAsync()
        {
            if (App.CurrentApp == null)
                return;

            IntPtr targetPidl = _selectedTab != null && _selectedTab.CurrentPidl != IntPtr.Zero
                ? _selectedTab.CurrentPidl
                : IntPtr.Zero;

            await App.CurrentApp.OpenNewIndependentWindowAsync(
                targetPidl,
                historySnapshot: null,
                cascadeFrom: this);
        }

        private void OpenTerminalInActiveTab()
        {
            OpenTerminalAtPath(_selectedTab?.FileSystemPath);
        }

        private void OpenTerminalAtPath(string? folderPath)
        {
            QuickLaunchAndInstallService.OpenPreferredTerminal(folderPath, out string statusMsg);
            if (!string.IsNullOrEmpty(statusMsg))
            {
                SetTransientStatus(statusMsg);
            }
        }

        private bool IsPreviewContentFocused() =>
            PreviewSidebarBorder.Visibility == Visibility.Visible &&
            (PreviewTextBox.IsKeyboardFocusWithin || PreviewDocumentViewer.IsKeyboardFocusWithin);

        private void ComponentDispatcher_ThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            if (handled || _isClosingWindow || !IsVisible)
                return;

            IntPtr myHwnd = new WindowInteropHelper(this).Handle;
            if (myHwnd == IntPtr.Zero || msg.hwnd == IntPtr.Zero)
                return;

            // Multi-window isolation: only handle messages belonging to THIS window or its native child HWNDs
            IntPtr rootHwnd = msg.hwnd == myHwnd
                ? myHwnd
                : NativeMethods.GetAncestor(msg.hwnd, NativeMethods.GA_ROOT);
            if (rootHwnd != myHwnd)
                return;

            // Swallow trailing right-click / context menu immediately after right-click cancels a tab drag
            if ((msg.message == NativeMethods.WM_RBUTTONUP || msg.message == 0x00A5 /* WM_NCRBUTTONUP */ || msg.message == 0x007B /* WM_CONTEXTMENU */) &&
                TabDragCoordinator.Shared.ShouldSuppressContextMenu())
            {
                handled = true;
                return;
            }

            // Intercept Mouse Side Buttons (XBUTTON1 = Back, XBUTTON2 = Forward) over both native ExplorerBrowser and WPF chrome
            if (msg.message == NativeMethods.WM_XBUTTONDOWN ||
                msg.message == NativeMethods.WM_NCXBUTTONDOWN ||
                msg.message == NativeMethods.WM_XBUTTONUP ||
                msg.message == NativeMethods.WM_NCXBUTTONUP)
            {
                int xButton = (int)((msg.wParam.ToInt64() >> 16) & 0xFFFF);
                if (xButton == NativeMethods.XBUTTON1 || xButton == NativeMethods.XBUTTON2)
                {
                    if (msg.message == NativeMethods.WM_XBUTTONUP || msg.message == NativeMethods.WM_NCXBUTTONUP)
                    {
                        HandleMouseSideButton(xButton);
                    }
                    handled = true;
                    return;
                }
            }

            if (msg.message != NativeMethods.WM_KEYDOWN && msg.message != NativeMethods.WM_SYSKEYDOWN)
                return;

            int vk = (int)msg.wParam.ToInt64();
            ModifierKeys mods = Keyboard.Modifiers;
            string? matchedAction = ShortcutConfigService.MatchAction(mods, vk, _customShortcuts);
            bool isNativeEditFocused = _selectedTab?.BrowserHost.IsNativeEditControlFocused() ?? false;
            bool windowShortcut =
                (mods == ModifierKeys.Control &&
                    (vk == 0x09 || vk == 'T' || vk == 'N' || vk == 'W' || vk == 'L' || vk == 'E' || vk == 0xBC)) ||
                (mods == (ModifierKeys.Control | ModifierKeys.Shift) && (vk == 0x09 || vk == 0x21 || vk == 0x22)) ||
                matchedAction == ShortcutConfigService.ActionFocusSearch ||
                matchedAction == ShortcutConfigService.ActionOpenTerminal ||
                matchedAction == ShortcutConfigService.ActionReopenTab;

            if (isNativeEditFocused && !windowShortcut)
            {
                // Let the native editor receive text/editing keys; do not dispatch window
                // navigation, refresh or creation commands against an in-progress rename.
                handled = (mods == ModifierKeys.Alt && (vk == 0x25 || vk == 0x27 || vk == 0x26)) ||
                    (mods == ModifierKeys.None && (vk == 0x73 || vk == 0x74)) ||
                    matchedAction == ShortcutConfigService.ActionNewFolder ||
                    matchedAction == ShortcutConfigService.ActionCopyPath ||
                    matchedAction == ShortcutConfigService.ActionPasteAsFile ||
                    (mods == ModifierKeys.Control && vk == 0x0D);
                return;
            }

            bool inWpfTextBox = !(_selectedTab?.BrowserHost.IsNativeFocusInside() ?? false) &&
                               (AddressTextBox.IsKeyboardFocusWithin ||
                                SearchTextBox.IsKeyboardFocusWithin ||
                                IsPreviewContentFocused());

            if (mods == ModifierKeys.None && vk == 0x1B && inWpfTextBox && IsPreviewContentFocused())
            {
                _selectedTab?.BrowserHost.FocusNativeView();
                handled = true;
                return;
            }

            if (matchedAction != null)
            {
                switch (matchedAction)
                {
                    case ShortcutConfigService.ActionPasteAsFile:
                        if (!inWpfTextBox && !isNativeEditFocused)
                        {
                            TryPasteClipboardAsFileInActiveTab();
                            handled = true;
                            return;
                        }
                        break;

                    case ShortcutConfigService.ActionOpenTerminal:
                        OpenTerminalInActiveTab();
                        handled = true;
                        return;

                    case ShortcutConfigService.ActionNewFolder:
                        if (!inWpfTextBox && !isNativeEditFocused)
                        {
                            _ = CreateNewItemInActiveTabAsync(NewItemKind.Folder);
                            handled = true;
                            return;
                        }
                        break;

                    case ShortcutConfigService.ActionCopyPath:
                        if (!inWpfTextBox && !isNativeEditFocused)
                        {
                            CopySelectedItemPathsToClipboard();
                            handled = true;
                            return;
                        }
                        break;

                    case ShortcutConfigService.ActionFocusSearch:
                        FocusSearchBox();
                        handled = true;
                        return;

                    case ShortcutConfigService.ActionToggleBookmarks:
                        ToggleBookmarkBar();
                        handled = true;
                        return;

                    case ShortcutConfigService.ActionReopenTab:
                        ReopenLastClosedTab();
                        handled = true;
                        return;
                }
            }

            if (mods == ModifierKeys.Control)
            {
                if (vk == 0xBC) // Ctrl + , (Settings)
                {
                    OpenSettingsWindow();
                    handled = true;
                    return;
                }
                if (vk == 0x0D && !inWpfTextBox && _selectedTab?.BrowserHost.IsShowingSearchResults == true) // Ctrl + Enter
                {
                    _ = OpenSelectedSearchItemLocationAsync();
                    handled = true;
                    return;
                }
                if (vk == 'T')
                {
                    OpenNewThisPcTab();
                    handled = true;
                    return;
                }
                if (vk == 'N')
                {
                    _ = OpenNewWindowFromShortcutAsync();
                    handled = true;
                    return;
                }
                if (vk == 'W')
                {
                    if (_selectedTab != null) CloseTab(_selectedTab);
                    handled = true;
                    return;
                }
                if (vk == 'L')
                {
                    EnterAddressEditMode();
                    handled = true;
                    return;
                }
                if (vk == 'E')
                {
                    FocusSearchBox();
                    handled = true;
                    return;
                }
                if (vk == 'D' && !inWpfTextBox)
                {
                    ToggleBookmarkForCurrentFolder();
                    handled = true;
                    return;
                }
                if (vk == 0x09) // Tab
                {
                    SwitchRelativeTab(+1);
                    handled = true;
                    return;
                }
            }
            else if (mods == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (vk == 0x09) // Ctrl+Shift+Tab
                {
                    SwitchRelativeTab(-1);
                    handled = true;
                    return;
                }
                if (vk == 0x21) // Ctrl+Shift+PageUp: move active tab left
                {
                    MoveSelectedTabByOffset(-1);
                    handled = true;
                    return;
                }
                if (vk == 0x22) // Ctrl+Shift+PageDown: move active tab right
                {
                    MoveSelectedTabByOffset(+1);
                    handled = true;
                    return;
                }
            }
            else if (mods == ModifierKeys.Alt)
            {
                if (vk == 'D')
                {
                    EnterAddressEditMode();
                    handled = true;
                    return;
                }
                if (vk == 0x25 && _selectedTab != null && !inWpfTextBox) // Alt+Left
                {
                    bool wasSearch = _selectedTab.BrowserHost.IsShowingSearchResults;
                    if (_selectedTab.NavigateHistoryStep(-1) && !wasSearch)
                    {
                        _suppressNextBreadcrumbSlideTabId = _selectedTab.Id;
                    }
                    UpdateNavigationButtonsState();
                    handled = true;
                    return;
                }
                if (vk == 0x27 && _selectedTab != null && !inWpfTextBox) // Alt+Right
                {
                    if (_suppressNextBreadcrumbSlideTabId == _selectedTab.Id)
                    {
                        _suppressNextBreadcrumbSlideTabId = null;
                    }
                    _selectedTab.NavigateHistoryStep(+1);
                    UpdateNavigationButtonsState();
                    handled = true;
                    return;
                }
                if (vk == 0x26 && _selectedTab != null && !inWpfTextBox) // Alt+Up
                {
                    bool wasSearch = _selectedTab.BrowserHost.IsShowingSearchResults;
                    if (_selectedTab.BrowserHost.NavigateUp() && !wasSearch)
                    {
                        _suppressNextBreadcrumbSlideTabId = _selectedTab.Id;
                    }
                    handled = true;
                    return;
                }
                if (vk == 0x20) // Alt+Space
                {
                    WindowBackdropHelper.ShowSystemMenuAtScreenPoint(this, PointToScreen(new Point(14, TabStripHeightDip)));
                    handled = true;
                    return;
                }
            }
            else if (mods == ModifierKeys.None && !inWpfTextBox)
            {
                if (vk == 0x74 && _selectedTab != null) // F5
                {
                    RefreshActiveTab(focusNativeView: false);
                    handled = true;
                    return;
                }
                if (vk == 0x73) // F4
                {
                    EnterAddressEditMode();
                    handled = true;
                    return;
                }
            }

            if (!inWpfTextBox && _selectedTab != null)
            {
                if (msg.message == NativeMethods.WM_KEYDOWN &&
                    !_selectedTab.BrowserHost.IsNativeFocusInside() &&
                    NativeMethods.GetFocus() == myHwnd &&
                    vk != 0x10 && vk != 0x11 && vk != 0x12 && vk != 0x5B && vk != 0x5C)
                {
                    _selectedTab.BrowserHost.FocusNativeView();
                    IntPtr newFocus = NativeMethods.GetFocus();
                    if (newFocus != IntPtr.Zero && _selectedTab.BrowserHost.IsNativeFocusInside())
                    {
                        msg.hwnd = newFocus;
                    }
                }

                if (_selectedTab.BrowserHost.TryTranslateShellAccelerator(ref msg))
                {
                    handled = true;
                }
            }
        }

        private void SwitchRelativeTab(int delta)
        {
            if (_selectedTab == null)
                return;

            var liveTabs = new List<ExplorerTabItem>(_tabs.Count);
            foreach (ExplorerTabItem item in _tabs)
            {
                if (!_closingTabs.Contains(item))
                    liveTabs.Add(item);
            }
            if (liveTabs.Count <= 1)
                return;

            int current = liveTabs.IndexOf(_selectedTab);
            if (current < 0)
                current = 0;
            int next = (current + delta % liveTabs.Count + liveTabs.Count) % liveTabs.Count;
            ActivateTab(liveTabs[next], focusNativeView: true);
        }

        private IntPtr CreateDefaultNewTabPidl()
        {
            if (string.Equals(_defaultNewTabLocation, "Desktop", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr desktop = PidlManager.CreateDesktopPidl();
                if (desktop != IntPtr.Zero)
                    return desktop;
            }
            else if (string.Equals(_defaultNewTabLocation, "Downloads", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr downloads = PidlManager.CreateKnownFolderPidl(NativeMethods.FOLDERID_Downloads);
                if (downloads != IntPtr.Zero)
                    return downloads;
            }
            else if (string.Equals(_defaultNewTabLocation, "CurrentFolder", StringComparison.OrdinalIgnoreCase))
            {
                if (_selectedTab != null && _selectedTab.CurrentPidl != IntPtr.Zero)
                {
                    IntPtr cloned = PidlManager.Clone(_selectedTab.CurrentPidl);
                    if (cloned != IntPtr.Zero)
                        return cloned;
                }
            }

            if (_cachedThisPcPidl != IntPtr.Zero)
            {
                return PidlManager.Clone(_cachedThisPcPidl);
            }

            return PidlManager.CreateThisPcPidl();
        }

        public ExplorerTabItem OpenNewThisPcTab()
        {
            if (string.Equals(_defaultNewTabLocation, "ThisPc", StringComparison.OrdinalIgnoreCase) &&
                _cachedThisPcPidl != IntPtr.Zero)
            {
                return AddNewTab(_cachedThisPcPidl, activate: true, animateOpen: !_skipSessionPersistence);
            }

            IntPtr pidl = CreateDefaultNewTabPidl();
            try
            {
                return AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence);
            }
            finally
            {
                PidlManager.Free(ref pidl);
            }
        }

        // ==================== TAB GESTURES, DRAG TEAR-OUT & RIGHT-CLICK MENU ====================

        private void TabPill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is ExplorerTabItem tab)
            {
                if (e.ClickCount == 2)
                {
                    TabDragCoordinator.Shared.CancelActiveDrag(animateFlyBack: false);
                    fe.Cursor = null;
                    e.Handled = true;
                    CloseTab(tab);
                    return;
                }

                ActivateTab(tab, focusNativeView: true);
                TabDragCoordinator.Shared.BeginTabPress(this, tab, fe, e);
                e.Handled = true;
            }
        }

        private void TabPill_MouseMove(object sender, MouseEventArgs e)
        {
            if (sender is FrameworkElement fe)
            {
                TabDragCoordinator.Shared.OnTabMouseMove(this, fe, e);
            }
        }

        private void TabPill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && TabDragCoordinator.Shared.IsDragActive)
            {
                TabDragCoordinator.Shared.CompleteTabDrag(this, fe);
                e.Handled = true;
            }
        }

        private void TabPill_LostMouseCapture(object sender, MouseEventArgs e) =>
            TabDragCoordinator.Shared.OnLostMouseCapture(this, sender as FrameworkElement);

        private void BookmarkScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is ScrollViewer scroll && scroll.ScrollableWidth > 0)
            {
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
                e.Handled = true;
            }
        }

        private void TabPill_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (TabDragCoordinator.Shared.ShouldSuppressContextMenu())
            {
                e.Handled = true;
                return;
            }

            if (sender is not FrameworkElement fe || fe.DataContext is not ExplorerTabItem tab)
                return;

            e.Handled = true;
            int tabIdx = _tabs.IndexOf(tab);
            var menu = CreateLiquidGlassContextMenu(fe);

            var miNewTab = new MenuItem { Header = "新建标签页", InputGestureText = "Ctrl+T" };
            miNewTab.Click += (_, _) => OpenNewThisPcTab();
            menu.Items.Add(miNewTab);

            var miDuplicate = new MenuItem { Header = "复制标签页" };
            miDuplicate.Click += (_, _) => DuplicateTab(tab);
            menu.Items.Add(miDuplicate);

            var miMoveToWin = new MenuItem
            {
                Header = "移动到新窗口",
                IsEnabled = _tabs.Count > 1
            };
            miMoveToWin.Click += async (_, _) => await MoveTabToNewWindowAsync(tab);
            menu.Items.Add(miMoveToWin);

            var otherVisibleWindows = new List<MainWindow>();
            if (App.CurrentApp != null)
            {
                foreach (MainWindow w in App.CurrentApp.ManagedWindows)
                {
                    if (!ReferenceEquals(w, this) && w.IsVisible && !w.IsClosingOrClosed && w.Tabs.Count > 0)
                    {
                        otherVisibleWindows.Add(w);
                    }
                }
            }

            var miMoveToOther = new MenuItem
            {
                Header = "移动到其他窗口",
                IsEnabled = otherVisibleWindows.Count > 0
            };
            for (int i = 0; i < otherVisibleWindows.Count; i++)
            {
                MainWindow targetWin = otherVisibleWindows[i];
                string activeTitle = targetWin.SelectedTab?.Title ?? targetWin.Tabs[0].Title;
                string safeTitle = activeTitle.Replace("_", "__");
                var subItem = new MenuItem
                {
                    Header = $"{safeTitle}（{targetWin.Tabs.Count} 个标签）"
                };
                subItem.Click += async (_, _) =>
                    await MergeTabIntoWindowAsync(tab, targetWin, targetWin.Tabs.Count, allowSingleTabTransfer: true);
                miMoveToOther.Items.Add(subItem);
            }
            menu.Items.Add(miMoveToOther);

            var miMergeAll = new MenuItem
            {
                Header = "合并所有窗口到此窗口",
                IsEnabled = otherVisibleWindows.Count > 0
            };
            miMergeAll.Click += async (_, _) => await MergeAllOtherWindowsIntoThisAsync();
            menu.Items.Add(miMergeAll);

            var miOpenInWin = new MenuItem
            {
                Header = "在新窗口中打开",
                InputGestureText = "Ctrl+N"
            };
            miOpenInWin.Click += async (_, _) =>
            {
                if (App.CurrentApp != null)
                {
                    await App.CurrentApp.OpenNewIndependentWindowAsync(
                        tab.CurrentPidl,
                        historySnapshot: null,
                        cascadeFrom: this);
                }
            };
            menu.Items.Add(miOpenInWin);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miCopyPath = new MenuItem
            {
                Header = "复制文件夹路径",
                IsEnabled = !string.IsNullOrWhiteSpace(tab.AddressText)
            };
            miCopyPath.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(tab.AddressText))
                {
                    try
                    {
                        Clipboard.SetText(tab.AddressText);
                        SetTransientStatus($"已复制目录路径：{tab.AddressText}");
                    }
                    catch { }
                }
            };
            menu.Items.Add(miCopyPath);

            var miOpenTerminal = new MenuItem
            {
                Header = "在此处打开终端",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionOpenTerminal, _customShortcuts),
                IsEnabled = !string.IsNullOrWhiteSpace(tab.FileSystemPath)
            };
            miOpenTerminal.Click += (_, _) => OpenTerminalAtPath(tab.FileSystemPath);
            menu.Items.Add(miOpenTerminal);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miClose = new MenuItem { Header = "关闭标签页", InputGestureText = "Ctrl+W" };
            miClose.Click += (_, _) => CloseTab(tab);
            menu.Items.Add(miClose);

            var miCloseRight = new MenuItem
            {
                Header = "关闭右侧标签页",
                IsEnabled = tabIdx >= 0 && tabIdx < _tabs.Count - 1
            };
            miCloseRight.Click += (_, _) => CloseTabsToRight(tab);
            menu.Items.Add(miCloseRight);

            var miCloseOthers = new MenuItem
            {
                Header = "关闭其他标签页",
                IsEnabled = _tabs.Count > 1
            };
            miCloseOthers.Click += (_, _) => CloseOtherTabs(tab);
            menu.Items.Add(miCloseOthers);

            menu.IsOpen = true;
        }

        private void TabPill_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle &&
                sender is FrameworkElement fe &&
                fe.DataContext is ExplorerTabItem tab)
            {
                e.Handled = true;
                CloseTab(tab);
            }
        }

        private void TabStrip_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_tabs.Count <= 1)
                return;

            if (TabsScrollViewer.ScrollableWidth > 0)
                TabsScrollViewer.ScrollToHorizontalOffset(TabsScrollViewer.HorizontalOffset - e.Delta);
            else
                SwitchRelativeTab(e.Delta > 0 ? -1 : +1);
            e.Handled = true;
        }

        private void CloseTabButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is ExplorerTabItem tab)
            {
                CloseTab(tab);
                e.Handled = true;
            }
        }

        private void NewTabButton_Click(object sender, RoutedEventArgs e) => OpenNewThisPcTab();

        // ==================== CROSS-TAB FILE DRAG HOVER-TO-SWITCH ====================

        private void TabPill_DragEnter(object sender, DragEventArgs e) => HandleTabDragHover(sender, e);
        private void TabPill_DragOver(object sender, DragEventArgs e) => HandleTabDragHover(sender, e);

        private void HandleTabDragHover(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;

            if (sender is not FrameworkElement fe || fe.DataContext is not ExplorerTabItem targetTab)
                return;

            if (ReferenceEquals(targetTab, _selectedTab))
            {
                ClearDragHoverState();
                return;
            }

            if (!ReferenceEquals(_pendingDragHoverTab, targetTab))
            {
                ClearDragHoverState();
                _pendingDragHoverTab = targetTab;
                _pendingDragHoverTab.IsDragHoverTarget = true;
                _dragHoverSwitchTimer.Stop();
                _dragHoverSwitchTimer.Start();
            }
        }

        private void TabPill_DragLeave(object sender, DragEventArgs e)
        {
            if (sender is FrameworkElement fe &&
                fe.DataContext is ExplorerTabItem tab &&
                ReferenceEquals(tab, _pendingDragHoverTab))
            {
                ClearDragHoverState();
            }
        }

        private void TabPill_Drop(object sender, DragEventArgs e)
        {
            ClearDragHoverState();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        private void DragHoverSwitchTimer_Tick(object? sender, EventArgs e)
        {
            _dragHoverSwitchTimer.Stop();
            ExplorerTabItem? target = _pendingDragHoverTab;
            ClearDragHoverState();

            if (target != null && !ReferenceEquals(target, _selectedTab))
            {
                ActivateTab(target, focusNativeView: false);
                SetTransientStatus($"已切换至「{target.Title}」，请移入下方列表松手完成拖放");
            }
        }

        private void ClearDragHoverState()
        {
            _dragHoverSwitchTimer.Stop();
            if (_pendingDragHoverTab != null)
            {
                _pendingDragHoverTab.IsDragHoverTarget = false;
                _pendingDragHoverTab = null;
            }
        }

        // ==================== LIQUID GLASS COMMAND BAR ACTIONS & DROPDOWNS ====================

        private ContextMenu CreateLiquidGlassContextMenu(UIElement placementTarget)
        {
            var menu = new ContextMenu
            {
                Style = (Style)FindResource("LiquidGlassContextMenuStyle"),
                PlacementTarget = placementTarget,
                Placement = PlacementMode.Bottom,
                VerticalOffset = 4
            };

            menu.Opened += (_, _) => AnimateLiquidGlassMenuOpen(menu);
            menu.Closed += (_, _) =>
            {
                ResetLiquidGlassMenuSurface(menu);
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (!_isClosingWindow &&
                        !AddressTextBox.IsKeyboardFocusWithin &&
                        !SearchTextBox.IsKeyboardFocusWithin &&
                        !IsPreviewContentFocused())
                    {
                        _selectedTab?.BrowserHost.FocusNativeView();
                    }
                }));
            };

            return menu;
        }

        private void AnimateLiquidGlassMenuOpen(ContextMenu menu)
        {
            if (_skipSessionPersistence || _isClosingWindow || !TabDragWin32Helper.AreClientAreaAnimationsEnabled())
                return;

            menu.ApplyTemplate();
            if (menu.Template?.FindName("MenuSurfaceBorder", menu) is not Border surface)
                return;

            // Template-instantiated Freezables with literal defaults may be frozen by WPF;
            // replace with a mutable TransformGroup on the border instance before animating.
            ScaleTransform scale;
            TranslateTransform translate;
            if (surface.RenderTransform is TransformGroup existingGroup &&
                !existingGroup.IsFrozen &&
                existingGroup.Children.Count >= 2 &&
                existingGroup.Children[0] is ScaleTransform existingScale && !existingScale.IsFrozen &&
                existingGroup.Children[1] is TranslateTransform existingTranslate && !existingTranslate.IsFrozen)
            {
                scale = existingScale;
                translate = existingTranslate;
            }
            else
            {
                scale = new ScaleTransform(1.0, 1.0);
                translate = new TranslateTransform(0.0, 0.0);
                var group = new TransformGroup();
                group.Children.Add(scale);
                group.Children.Add(translate);
                surface.RenderTransformOrigin = new Point(0.5, 0.0);
                surface.RenderTransform = group;
            }

            var duration = new Duration(TimeSpan.FromMilliseconds(175));
            var opacityAnim = new DoubleAnimation(0.0, 1.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };
            var scaleXAnim = new DoubleAnimation(0.95, 1.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };
            var scaleYAnim = new DoubleAnimation(0.95, 1.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };
            var translateYAnim = new DoubleAnimation(-6.0, 0.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };

            surface.Opacity = 1.0;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            translate.Y = 0.0;

            surface.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim);
            translate.BeginAnimation(TranslateTransform.YProperty, translateYAnim);
        }

        private static void ResetLiquidGlassMenuSurface(ContextMenu menu)
        {
            if (menu.Template?.FindName("MenuSurfaceBorder", menu) is not Border surface)
                return;

            surface.BeginAnimation(UIElement.OpacityProperty, null);
            surface.Opacity = 1.0;
            if (surface.RenderTransform is TransformGroup group && !group.IsFrozen)
            {
                if (group.Children.Count > 0 && group.Children[0] is ScaleTransform scale && !scale.IsFrozen)
                {
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    scale.ScaleX = 1.0;
                    scale.ScaleY = 1.0;
                }
                if (group.Children.Count > 1 && group.Children[1] is TranslateTransform translate && !translate.IsFrozen)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0.0;
                }
            }
        }

        private Separator CreateLiquidGlassMenuSeparator() =>
            new Separator { Style = (Style)FindResource("LiquidGlassMenuSeparatorStyle") };

        private static Image? CreateMenuIcon(ImageSource? source)
        {
            if (source == null)
                return null;

            var img = new Image
            {
                Width = 16,
                Height = 16,
                Source = source
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        private void NewItemDropdownButton_Click(object sender, RoutedEventArgs e)
        {
            var menu = CreateLiquidGlassContextMenu(NewItemDropdownButton);

            var miFolder = new MenuItem
            {
                Header = "文件夹",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionNewFolder, _customShortcuts),
                Icon = CreateMenuIcon(PidlManager.ExtractTypeSmallIcon("folder", isDirectory: true))
            };
            miFolder.Click += async (_, _) => await CreateNewItemInActiveTabAsync(NewItemKind.Folder);
            menu.Items.Add(miFolder);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miTxt = new MenuItem
            {
                Header = "文本文档 (.txt)",
                Icon = CreateMenuIcon(PidlManager.ExtractTypeSmallIcon(".txt", isDirectory: false))
            };
            miTxt.Click += async (_, _) => await CreateNewItemInActiveTabAsync(NewItemKind.TextDocument);
            menu.Items.Add(miTxt);

            var miMd = new MenuItem
            {
                Header = "Markdown 文档 (.md)",
                Icon = CreateMenuIcon(PidlManager.ExtractTypeSmallIcon(".md", isDirectory: false))
            };
            miMd.Click += async (_, _) => await CreateNewItemInActiveTabAsync(NewItemKind.MarkdownDocument);
            menu.Items.Add(miMd);

            var miZip = new MenuItem
            {
                Header = "压缩文件夹 (.zip)",
                Icon = CreateMenuIcon(PidlManager.ExtractTypeSmallIcon(".zip", isDirectory: false))
            };
            miZip.Click += async (_, _) => await CreateNewItemInActiveTabAsync(NewItemKind.ZipArchive);
            menu.Items.Add(miZip);

            menu.IsOpen = true;
        }

        private async Task CreateNewItemInActiveTabAsync(NewItemKind kind)
        {
            if (_selectedTab == null)
                return;

            (bool ok, string? msg) = await _selectedTab.BrowserHost.TryCreateNewItemAsync(kind, _selectedTab.FileSystemPath);
            if (!string.IsNullOrEmpty(msg))
            {
                SetTransientStatus(msg!);
            }
            else if (!ok)
            {
                SetTransientStatus("当前位置不支持新建项目");
            }
            UpdateCommandBarAndStatus(computeBytes: false);
        }

        private void CutButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TryInvokeSelectionVerb("cut"))
            {
                SetTransientStatus("已剪切选中项目");
                UpdateCommandBarAndStatus(computeBytes: false);
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TryInvokeSelectionVerb("copy"))
            {
                SetTransientStatus("已复制选中项目");
                UpdateCommandBarAndStatus(computeBytes: false);
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void PasteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TryInvokeBackgroundVerb("paste"))
            {
                UpdateCommandBarAndStatus(computeBytes: false);
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void RenameButton_Click(object sender, RoutedEventArgs e)
        {
            _selectedTab?.BrowserHost.TryBeginInlineRename();
        }

        private void ShareCopyPathButton_Click(object sender, RoutedEventArgs e)
        {
            CopySelectedItemPathsToClipboard();
            _selectedTab?.BrowserHost.FocusNativeView();
        }

        private void CopySelectedItemPathsToClipboard()
        {
            if (_selectedTab == null)
                return;

            List<string> paths = _selectedTab.BrowserHost.GetSelectedPaths();
            if (paths.Count == 0)
                return;

            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, paths));
                SetTransientStatus(paths.Count == 1
                    ? $"已复制路径：{paths[0]}"
                    : $"已复制 {paths.Count} 个项目的路径");
            }
            catch
            {
            }
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TryInvokeSelectionVerb("delete"))
            {
                UpdateCommandBarAndStatus(computeBytes: false);
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void SortDropdownButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab == null)
                return;

            (PROPERTYKEY curKey, int curDir) = _selectedTab.BrowserHost.GetCurrentSortState();
            var menu = CreateLiquidGlassContextMenu(sender as UIElement ?? SortDropdownButton);

            void AddSortKeyItem(string title, PROPERTYKEY key)
            {
                var mi = new MenuItem
                {
                    Header = title,
                    IsChecked = curKey.Equals(key)
                };
                mi.Click += (_, _) =>
                {
                    _selectedTab?.BrowserHost.TrySetSortState(key, null);
                    _selectedTab?.BrowserHost.FocusNativeView();
                };
                menu.Items.Add(mi);
            }

            AddSortKeyItem("名称", PropertyKeys.ItemNameDisplay);
            if (_selectedTab.BrowserHost.IsShowingSearchResults)
            {
                AddSortKeyItem("所在文件夹", PropertyKeys.ItemFolderPathDisplay);
            }
            AddSortKeyItem("修改日期", PropertyKeys.DateModified);
            AddSortKeyItem("类型", PropertyKeys.ItemTypeText);
            AddSortKeyItem("大小", PropertyKeys.Size);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miAsc = new MenuItem { Header = "递增", IsChecked = curDir == ShellConstants.SORT_ASCENDING };
            miAsc.Click += (_, _) =>
            {
                _selectedTab?.BrowserHost.TrySetSortState(null, ShellConstants.SORT_ASCENDING);
                _selectedTab?.BrowserHost.FocusNativeView();
            };
            menu.Items.Add(miAsc);

            var miDesc = new MenuItem { Header = "递减", IsChecked = curDir == ShellConstants.SORT_DESCENDING };
            miDesc.Click += (_, _) =>
            {
                _selectedTab?.BrowserHost.TrySetSortState(null, ShellConstants.SORT_DESCENDING);
                _selectedTab?.BrowserHost.FocusNativeView();
            };
            menu.Items.Add(miDesc);

            menu.IsOpen = true;
        }

        private void ViewDropdownButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab == null)
                return;

            ExplorerViewStyle curStyle = _selectedTab.BrowserHost.GetCurrentViewStyle();
            (bool showExt, bool showHidden) = PidlManager.GetShellVisibilityFlags();

            var menu = CreateLiquidGlassContextMenu(sender as UIElement ?? ViewDropdownButton);

            void AddStyleItem(string label, ExplorerViewStyle style)
            {
                var mi = new MenuItem
                {
                    Header = label,
                    IsChecked = curStyle == style
                };
                mi.Click += (_, _) =>
                {
                    if (_selectedTab != null && _selectedTab.BrowserHost.TrySetViewStyle(style))
                    {
                        UpdateViewModeIndicator();
                        _selectedTab.BrowserHost.FocusNativeView();
                    }
                };
                menu.Items.Add(mi);
            }

            AddStyleItem("超大图标", ExplorerViewStyle.ExtraLargeIcons);
            AddStyleItem("大图标", ExplorerViewStyle.LargeIcons);
            AddStyleItem("中等图标", ExplorerViewStyle.MediumIcons);
            AddStyleItem("小图标", ExplorerViewStyle.SmallIcons);
            AddStyleItem("列表", ExplorerViewStyle.List);
            AddStyleItem("详细信息", ExplorerViewStyle.Details);
            AddStyleItem("平铺", ExplorerViewStyle.Tiles);
            AddStyleItem("内容", ExplorerViewStyle.Content);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miExt = new MenuItem { Header = "文件扩展名", IsChecked = showExt };
            miExt.Click += (_, _) =>
            {
                PidlManager.SetShellVisibilityFlags(showExtensions: !showExt, showHidden: null);
                RefreshAllTabs();
                SetTransientStatus(!showExt ? "已显示文件扩展名" : "已隐藏文件扩展名");
            };
            menu.Items.Add(miExt);

            var miHidden = new MenuItem { Header = "隐藏的项目", IsChecked = showHidden };
            miHidden.Click += (_, _) =>
            {
                PidlManager.SetShellVisibilityFlags(showExtensions: null, showHidden: !showHidden);
                RefreshAllTabs();
                SetTransientStatus(!showHidden ? "已显示隐藏的项目" : "已不显示隐藏的项目");
            };
            menu.Items.Add(miHidden);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miBookmarkBar = new MenuItem
            {
                Header = "书签栏",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionToggleBookmarks, _customShortcuts),
                IsChecked = _showBookmarkBar
            };
            miBookmarkBar.Click += (_, _) => ToggleBookmarkBar();
            menu.Items.Add(miBookmarkBar);

            var miPreview = new MenuItem
            {
                Header = "预览窗格",
                IsChecked = _showPreviewPane
            };
            miPreview.Click += (_, _) => TogglePreviewPane();
            menu.Items.Add(miPreview);

            menu.IsOpen = true;
        }

        private void MoreMenuButton_Click(object sender, RoutedEventArgs e)
        {
            var menu = CreateLiquidGlassContextMenu(sender as UIElement ?? MoreMenuButton);

            if (_selectedTab?.BrowserHost.IsShowingSearchResults == true)
            {
                var miOpenLoc = new MenuItem
                {
                    Header = "打开文件所在位置",
                    InputGestureText = "Ctrl+Enter",
                    IsEnabled = _selectedTab.BrowserHost.GetItemCounts().SelectedItems == 1
                };
                miOpenLoc.Click += async (_, _) => await OpenSelectedSearchItemLocationAsync();
                menu.Items.Add(miOpenLoc);
                menu.Items.Add(CreateLiquidGlassMenuSeparator());
            }

            var miSelectAll = new MenuItem { Header = "全选", InputGestureText = "Ctrl+A" };
            miSelectAll.Click += (_, _) =>
            {
                _selectedTab?.BrowserHost.SelectAllItems();
                UpdateCommandBarAndStatus(computeBytes: true);
            };
            menu.Items.Add(miSelectAll);

            var miClearSel = new MenuItem { Header = "取消全部选择" };
            miClearSel.Click += (_, _) =>
            {
                _selectedTab?.BrowserHost.ClearSelection();
                UpdateCommandBarAndStatus(computeBytes: false);
            };
            menu.Items.Add(miClearSel);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miAddBm = new MenuItem { Header = "收藏当前目录到书签栏", InputGestureText = "Ctrl+D" };
            miAddBm.Click += (_, _) => ToggleBookmarkForCurrentFolder();
            menu.Items.Add(miAddBm);

            var miToggleBmBar = new MenuItem
            {
                Header = _showBookmarkBar ? "隐藏书签栏" : "显示书签栏",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionToggleBookmarks, _customShortcuts)
            };
            miToggleBmBar.Click += (_, _) => ToggleBookmarkBar();
            menu.Items.Add(miToggleBmBar);

            var miReopen = new MenuItem
            {
                Header = "重新打开关闭的标签页",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionReopenTab, _customShortcuts),
                IsEnabled = _closedTabs.Count > 0
            };
            miReopen.Click += (_, _) => ReopenLastClosedTab();
            menu.Items.Add(miReopen);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miOpenNewWin = new MenuItem
            {
                Header = "打开新窗口",
                InputGestureText = "Ctrl+N"
            };
            miOpenNewWin.Click += async (_, _) => await OpenNewWindowFromShortcutAsync();
            menu.Items.Add(miOpenNewWin);

            var miOpenTerminal = new MenuItem
            {
                Header = "在此处打开终端",
                InputGestureText = ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionOpenTerminal, _customShortcuts),
                IsEnabled = _selectedTab != null && !string.IsNullOrWhiteSpace(_selectedTab.FileSystemPath)
            };
            miOpenTerminal.Click += (_, _) => OpenTerminalInActiveTab();
            menu.Items.Add(miOpenTerminal);

            var miCopyFolder = new MenuItem { Header = "复制当前目录路径" };
            miCopyFolder.Click += (_, _) =>
            {
                if (_selectedTab != null && !string.IsNullOrWhiteSpace(_selectedTab.AddressText))
                {
                    try
                    {
                        Clipboard.SetText(_selectedTab.AddressText);
                        SetTransientStatus($"已复制目录路径：{_selectedTab.AddressText}");
                    }
                    catch { }
                }
            };
            menu.Items.Add(miCopyFolder);

            var miProps = new MenuItem { Header = "属性", InputGestureText = "Alt+Enter" };
            miProps.Click += (_, _) =>
            {
                if (_selectedTab == null) return;
                if (_selectedTab.BrowserHost.GetItemCounts().SelectedItems > 0)
                    _selectedTab.BrowserHost.TryInvokeSelectionVerb("properties");
                else
                    _selectedTab.BrowserHost.TryInvokeBackgroundVerb("properties");
            };
            menu.Items.Add(miProps);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miSettings = new MenuItem
            {
                Header = "设置…",
                InputGestureText = "Ctrl+,"
            };
            miSettings.Click += (_, _) => OpenSettingsWindow();
            menu.Items.Add(miSettings);

            var miQuitAll = new MenuItem
            {
                Header = "彻底退出 LeafTab"
            };
            miQuitAll.Click += (_, _) => ForceExitApplication();
            menu.Items.Add(miQuitAll);

            menu.IsOpen = true;
        }

        internal void OpenSettingsWindow()
        {
            if (_isClosingWindow)
                return;

            SettingsWindow.ShowOrActivate(
                this,
                _sharedStore,
                onOpenUpdateDialog: () => App.CurrentApp?.ShowUpdateDialog(this),
                onNavigateToFolder: path => _ = OpenFolderPathInNewTabAsync(path),
                onRevealFile: path => _ = RevealFileInNewTabAsync(path),
                onSetDefaultExplorer: enable => ToggleDefaultExplorerWithSafetyPrompt(enable),
                onStatusMessage: msg => SetTransientStatus(msg, 3600));
        }

        internal (bool Ok, string Message) ToggleDefaultExplorerWithSafetyPrompt(bool enable)
        {
            if (enable)
            {
                string currentExe = ShellIntegrationService.GetCurrentExecutablePath();
                if (QuickLaunchAndInstallService.IsVolatileLaunchLocation(currentExe))
                {
                    string fixedExe = QuickLaunchAndInstallService.GetRecommendedInstallExePath();
                    MessageBoxResult choice = MessageBox.Show(
                        this,
                        $"检测到当前 LeafTab 正在临时或易清理目录中运行：\n{currentExe}\n\n" +
                        "如果直接在此位置设为默认资源管理器，日后清理「下载 / 桌面 / 临时文件夹」删除该文件后，会导致系统文件夹无法打开。\n\n" +
                        $"是否自动将 LeafTab 安装到固定目录并设为默认？（推荐）\n固定目录：{fixedExe}\n\n" +
                        "• 点击「是」：自动复制到固定目录、创建开始菜单快捷方式并无缝切换\n" +
                        "• 点击「否」：仍在当前位置直接注册\n" +
                        "• 点击「取消」：暂不设置",
                        "LeafTab 默认资源管理器安全提示",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Question,
                        MessageBoxResult.Yes);

                    if (choice == MessageBoxResult.Cancel)
                        return (false, "已取消默认资源管理器设置。");

                    if (choice == MessageBoxResult.Yes)
                    {
                        SaveConfigurationSnapshot();
                        if ((_sharedStore != null && !_sharedStore.Flush()) || !AppConfigService.PrepareInstalledConfig())
                        {
                            const string migrateErr = "配置迁移未完成，已保留当前程序和书签，请稍后重试。";
                            SetTransientStatus(migrateErr, 5000);
                            return (false, migrateErr);
                        }
                        if (!QuickLaunchAndInstallService.InstallToFixedLocation(
                                currentExe,
                                out string installedExe,
                                out string? copyErr))
                        {
                            MessageBox.Show(
                                this,
                                $"复制到固定目录失败：{copyErr}",
                                "LeafTab",
                                MessageBoxButton.OK,
                                MessageBoxImage.Warning);
                            return (false, $"复制到固定目录失败：{copyErr}");
                        }

                        if (ShellIntegrationService.IsContextMenuEnabled())
                        {
                            ShellIntegrationService.SetContextMenuEnabledForExe(true, installedExe);
                        }

                        var installRes = ShellIntegrationService.SetDefaultExplorerEnabledForExe(true, installedExe);
                        if (!installRes.Ok)
                        {
                            SetTransientStatus(installRes.Message, durationMs: 4500);
                            return installRes;
                        }

                        SaveConfigurationSnapshot();
                        App.CurrentApp?.HandoffToFixedInstallationAndExit(installedExe);
                        return installRes;
                    }
                }
            }

            var res = ShellIntegrationService.SetDefaultExplorerEnabled(enable);
            SetTransientStatus(res.Message, durationMs: 4200);
            RefreshShellViewRegistration();
            return res;
        }

        private async Task OpenFolderPathInNewTabAsync(string? folderPath)
        {
            if (_isClosingWindow || string.IsNullOrWhiteSpace(folderPath))
                return;

            try
            {
                string trimmed = folderPath!.Trim();
                if (!Directory.Exists(trimmed))
                {
                    Directory.CreateDirectory(trimmed);
                }

                (IntPtr pidl, string? err) = await PidlManager.TryParseAddressAsync(trimmed, CancellationToken.None);
                if (_isClosingWindow)
                {
                    PidlManager.Free(ref pidl);
                    return;
                }

                if (pidl != IntPtr.Zero)
                {
                    try
                    {
                        BringWindowToFront();
                        AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence);
                        SetTransientStatus($"已打开目录：{trimmed}");
                    }
                    finally
                    {
                        PidlManager.Free(ref pidl);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(err))
                {
                    SetTransientStatus(err!);
                }
            }
            catch (Exception ex)
            {
                SetTransientStatus($"无法打开目录：{ex.Message}");
            }
        }

        private async Task RevealFileInNewTabAsync(string? filePath)
        {
            if (_isClosingWindow || string.IsNullOrWhiteSpace(filePath))
                return;

            try
            {
                string fullPath = System.IO.Path.GetFullPath(filePath!.Trim());
                bool isDir = Directory.Exists(fullPath);
                string? parentDir = isDir ? fullPath : System.IO.Path.GetDirectoryName(fullPath);
                string? fileName = isDir ? null : System.IO.Path.GetFileName(fullPath);

                if (string.IsNullOrWhiteSpace(parentDir))
                    return;
                if (!Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                (IntPtr pidl, string? err) = await PidlManager.TryParseAddressAsync(parentDir, CancellationToken.None);
                if (_isClosingWindow)
                {
                    PidlManager.Free(ref pidl);
                    return;
                }

                if (pidl == IntPtr.Zero)
                {
                    if (!string.IsNullOrWhiteSpace(err))
                        SetTransientStatus(err!);
                    return;
                }

                ExplorerTabItem targetTab;
                try
                {
                    BringWindowToFront();
                    targetTab = AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence);
                }
                finally
                {
                    PidlManager.Free(ref pidl);
                }

                if (!string.IsNullOrWhiteSpace(fileName) && File.Exists(fullPath))
                {
                    await targetTab.BrowserHost.SelectChildItemWhenReadyAsync(fileName!);
                    if (!_isClosingWindow && ReferenceEquals(_selectedTab, targetTab))
                    {
                        UpdateCommandBarAndStatus(computeBytes: true);
                    }
                }

                SetTransientStatus($"已定位到：{fullPath}");
            }
            catch (Exception ex)
            {
                SetTransientStatus($"无法定位文件：{ex.Message}");
            }
        }

        private void TryPasteClipboardAsFileInActiveTab()
        {
            if (_selectedTab == null || _isClosingWindow)
                return;

            if (_selectedTab.BrowserHost.IsShowingSearchResults ||
                string.IsNullOrWhiteSpace(_selectedTab.FileSystemPath) ||
                !Directory.Exists(_selectedTab.FileSystemPath))
            {
                SetTransientStatus("当前位置不支持粘贴剪贴板为文件。", 3000);
                return;
            }

            (bool ok, string? createdFileName, string message) =
                ClipboardPasteFileService.TryPasteClipboardAsFile(_selectedTab.FileSystemPath!, _useTimestampPasteNaming);

            if (!string.IsNullOrWhiteSpace(message))
            {
                SetTransientStatus(message, 3500);
            }

            if (ok && !string.IsNullOrWhiteSpace(createdFileName))
            {
                _ = _selectedTab.BrowserHost.SelectCreatedFileAndBeginRenameAsync(createdFileName!);
            }
        }

        private void RefreshAllTabs()
        {
            FastFileSearchService.Shared.InvalidateCache();
            var windows = App.CurrentApp?.ManagedWindows.Where(w => !w.IsClosingOrClosed).ToArray()
                ?? new[] { this };
            if (!windows.Contains(this)) windows = windows.Concat(new[] { this }).ToArray();
            foreach (MainWindow window in windows) window.RefreshTabsForShellSettings();
        }

        private void RefreshTabsForShellSettings()
        {
            _lastPreviewSelectionKey = string.Empty;
            foreach (ExplorerTabItem tab in _tabs)
            {
                if (tab.BrowserHost.IsShowingSearchResults &&
                    (!string.IsNullOrWhiteSpace(tab.SearchQuery) || tab.HasActiveSearchFilters))
                {
                    string query = tab.SearchQuery;
                    tab.BrowserHost.RefreshBrowseView();
                    _ = ExecuteSearchOnTabAsync(tab, query);
                }
                else tab.BrowserHost.RefreshView();
            }
            UpdateCommandBarAndStatus(computeBytes: true);
            if (_showPreviewPane && _selectedTab != null)
            {
                SchedulePostRefreshPreviewSync(_selectedTab);
            }
        }

        private void DetailsViewButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TrySetViewStyle(ExplorerViewStyle.Details))
            {
                UpdateViewModeIndicator();
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void IconViewButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedTab != null && _selectedTab.BrowserHost.TrySetViewStyle(ExplorerViewStyle.LargeIcons))
            {
                UpdateViewModeIndicator();
                _selectedTab.BrowserHost.FocusNativeView();
            }
        }

        private void UpdateViewModeIndicator()
        {
            if (_selectedTab == null)
                return;

            ExplorerViewStyle style = _selectedTab.BrowserHost.GetCurrentViewStyle();
            bool isIcons = style == ExplorerViewStyle.ExtraLargeIcons ||
                           style == ExplorerViewStyle.LargeIcons ||
                           style == ExplorerViewStyle.MediumIcons ||
                           style == ExplorerViewStyle.Tiles;

            Brush activeStroke = UiBrushes.Get(Color.FromRgb(0x00, 0x7A, 0xFF));
            Brush inactiveStroke = UiBrushes.Get(Color.FromRgb(0x64, 0x74, 0x8B));
            Brush activeBg = UiBrushes.Get(Color.FromArgb(0x22, 0x00, 0x7A, 0xFF));

            DetailsQuickGlyph.Stroke = isIcons ? inactiveStroke : activeStroke;
            IconsQuickGlyph.Stroke = isIcons ? activeStroke : inactiveStroke;
            DetailsQuickButton.Background = isIcons ? Brushes.Transparent : activeBg;
            IconsQuickButton.Background = isIcons ? activeBg : Brushes.Transparent;
        }

        // ==================== COLLAPSIBLE BOOKMARK BAR ====================

        public void ToggleBookmarkBar()
        {
            _showBookmarkBar = !_showBookmarkBar;
            BookmarkBarBorder.Visibility = _showBookmarkBar ? Visibility.Visible : Visibility.Collapsed;
            SyncGlassRegion();
            _selectedTab?.BrowserHost.SyncBrowserRect();
            AnimateBookmarkBarRevealIfEnabled();
            _selectedTab?.BrowserHost.FocusNativeView();
            SetTransientStatus(_showBookmarkBar ? "已显示书签栏 (Ctrl+Shift+B)" : "已隐藏书签栏 (Ctrl+Shift+B)");
            ScheduleSessionSave();
        }

        private void AnimateBookmarkBarRevealIfEnabled()
        {
            BookmarkBarBorder.BeginAnimation(UIElement.OpacityProperty, null);
            if (BookmarkBarBorder.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            {
                existing.BeginAnimation(TranslateTransform.YProperty, null);
                existing.Y = 0.0;
            }
            BookmarkBarBorder.Opacity = 1.0;

            if (!_showBookmarkBar || _skipSessionPersistence || _isClosingWindow || !TabDragWin32Helper.AreClientAreaAnimationsEnabled())
                return;

            TranslateTransform translate;
            if (BookmarkBarBorder.RenderTransform is TranslateTransform mutable && !mutable.IsFrozen)
            {
                translate = mutable;
            }
            else
            {
                translate = new TranslateTransform(0.0, 0.0);
                BookmarkBarBorder.RenderTransform = translate;
            }

            var duration = new Duration(TimeSpan.FromMilliseconds(190));
            var opacityAnim = new DoubleAnimation(0.0, 1.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };
            var slideAnim = new DoubleAnimation(-6.0, 0.0, duration)
            {
                EasingFunction = s_cubicOutEase,
                FillBehavior = FillBehavior.Stop
            };

            BookmarkBarBorder.Opacity = 1.0;
            translate.Y = 0.0;
            BookmarkBarBorder.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
            translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        }

        private BookmarkItemViewModel? FindBookmarkMatching(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            foreach (BookmarkItemViewModel bm in _bookmarks)
            {
                if (string.Equals(bm.TargetPath, path, StringComparison.OrdinalIgnoreCase))
                    return bm;
            }
            return null;
        }

        private void UpdateBookmarkStarVisual()
        {
            if (_selectedTab == null)
                return;

            string curPath = _selectedTab.GetPersistablePath();
            _isCurrentFolderStarred = FindBookmarkMatching(curPath) != null;

            if (_isCurrentFolderStarred)
            {
                BookmarkStarGlyph.Stroke = UiBrushes.Get(Color.FromRgb(0x00, 0x7A, 0xFF));
                BookmarkStarGlyph.Fill = UiBrushes.Get(Color.FromRgb(0x00, 0x7A, 0xFF));
                BookmarkStarButton.ToolTip = "从书签栏移除此文件夹 (Ctrl+D)";
            }
            else
            {
                BookmarkStarGlyph.Stroke = UiBrushes.Get(Color.FromRgb(0x64, 0x74, 0x8B));
                BookmarkStarGlyph.Fill = Brushes.Transparent;
                BookmarkStarButton.ToolTip = "收藏此文件夹到书签栏 (Ctrl+D)";
            }

            UpdateBookmarkStarOpacity(animate: false);
        }

        private void BookmarkStarButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleBookmarkForCurrentFolder();
            _selectedTab?.BrowserHost.FocusNativeView();
        }

        private void ToggleBookmarkForCurrentFolder()
        {
            if (_selectedTab == null || _selectedTab.BrowserHost.IsShowingSearchResults)
                return;

            string targetPath = _selectedTab.GetPersistablePath();
            if (string.IsNullOrWhiteSpace(targetPath))
                return;

            BookmarkItemViewModel? existing = FindBookmarkMatching(targetPath);
            if (existing != null)
            {
                _bookmarks.Remove(existing);
                UpdateBookmarkStarVisual();
                SetTransientStatus($"已从书签栏移除：{existing.Title}");
                ScheduleSessionSave();
                return;
            }

            _bookmarks.Add(new BookmarkItemViewModel
            {
                Title = _selectedTab.Title,
                TargetPath = targetPath,
                Icon = _selectedTab.Icon
            });

            if (!_showBookmarkBar)
            {
                _showBookmarkBar = true;
                BookmarkBarBorder.Visibility = Visibility.Visible;
                SyncGlassRegion();
                _selectedTab.BrowserHost.SyncBrowserRect();
                AnimateBookmarkBarRevealIfEnabled();
            }

            UpdateBookmarkStarVisual();
            SetTransientStatus($"已收藏到书签栏：{_selectedTab.Title}");
            ScheduleSessionSave();
        }

        private async void BookmarkItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is BookmarkItemViewModel bm)
            {
                await NavigateAddressInputAsync(bm.TargetPath);
            }
        }

        private async void BookmarkItem_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Middle &&
                sender is Button btn &&
                btn.Tag is BookmarkItemViewModel bm)
            {
                e.Handled = true;
                (IntPtr pidl, string? err) = await PidlManager.TryParseAddressAsync(bm.TargetPath, CancellationToken.None);
                if (pidl != IntPtr.Zero)
                {
                    try
                    {
                        AddNewTab(pidl, activate: false, animateOpen: !_skipSessionPersistence);
                        SetTransientStatus($"已在后台打开书签：{bm.Title}");
                    }
                    finally
                    {
                        PidlManager.Free(ref pidl);
                    }
                }
                else if (!string.IsNullOrEmpty(err))
                {
                    SetTransientStatus(err!);
                }
            }
        }

        private void BookmarkItem_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not BookmarkItemViewModel bm)
                return;

            e.Handled = true;
            var menu = CreateLiquidGlassContextMenu(btn);

            var miOpenNew = new MenuItem { Header = "在新标签页中打开" };
            miOpenNew.Click += async (_, _) =>
            {
                (IntPtr pidl, _) = await PidlManager.TryParseAddressAsync(bm.TargetPath, CancellationToken.None);
                if (pidl != IntPtr.Zero)
                {
                    try { AddNewTab(pidl, activate: true, animateOpen: !_skipSessionPersistence); }
                    finally { PidlManager.Free(ref pidl); }
                }
            };
            menu.Items.Add(miOpenNew);

            menu.Items.Add(CreateLiquidGlassMenuSeparator());

            var miRemove = new MenuItem { Header = "从书签栏移除" };
            miRemove.Click += (_, _) =>
            {
                _bookmarks.Remove(bm);
                UpdateBookmarkStarVisual();
                SetTransientStatus($"已移除书签：{bm.Title}");
                ScheduleSessionSave();
            };
            menu.Items.Add(miRemove);

            menu.IsOpen = true;
        }

        private void BookmarkBar_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Link;
            else
                e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        private void BookmarkBar_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                int added = 0;
                foreach (string path in dropped)
                {
                    if (Directory.Exists(path) && FindBookmarkMatching(path) == null)
                    {
                        string title = System.IO.Path.GetFileName(path.TrimEnd('\\'));
                        if (string.IsNullOrWhiteSpace(title)) title = path;
                        _bookmarks.Add(AppConfigService.CreateBookmarkViewModel(title, path));
                        added++;
                    }
                }

                if (added > 0)
                {
                    UpdateBookmarkStarVisual();
                    SetTransientStatus($"已添加 {added} 个文件夹到书签栏");
                    ScheduleSessionSave();
                }
            }
            e.Handled = true;
        }

        // ==================== STATUS BAR & COMMAND BAR SELECTION SYNC ====================

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MaxRestoreButton_Click(object sender, RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => Close();

        public void SetTransientStatus(string message, int durationMs = 2800)
        {
            StatusTransientText.Text = message;
            _transientStatusUntilUtc = DateTime.UtcNow.AddMilliseconds(durationMs);
        }

        private void ScheduleImmediateSelectionSync()
        {
            if (_isClosingWindow || _selectedTab == null)
                return;

            if (_selectionSyncTimer.IsEnabled || _selectionSyncQueued)
            {
                _selectionSyncDirtyDuringCooldown = true;
                return;
            }

            _selectionSyncQueued = true;
            _selectionSyncTimer.Start();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                _selectionSyncQueued = false;
                _selectionSyncDirtyDuringCooldown = false;
                if (!_isClosingWindow && _selectedTab != null)
                {
                    UpdateCommandBarAndStatus(computeBytes: true);
                }
            }));
        }

        private void UpdateCommandBarAndStatus(bool computeBytes = true)
        {
            if (_isClosingWindow || _selectedTab == null)
                return;

            if (DateTime.UtcNow >= _transientStatusUntilUtc)
            {
                string searchHint = (IsSearchFilterBarActive() && SearchTextBox.IsKeyboardFocusWithin)
                    ? "Tab 切换类型 · Alt+1~5 直达 · Alt+T 时间 · Esc 退出"
                    : string.Empty;
                if (!string.Equals(StatusTransientText.Text, searchHint, StringComparison.Ordinal))
                {
                    StatusTransientText.Text = searchHint;
                }
            }

            ExplorerBrowserHost host = _selectedTab.BrowserHost;
            SelectionStatusInfo sel = host.GetSelectionStatus(computeBytes || _showPreviewPane);

            if (_showPreviewPane)
            {
                RefreshPreviewPaneForSelection(sel, host.GetCachedSingleSelection());
            }

            bool isRealFsFolder = !string.IsNullOrWhiteSpace(_selectedTab.FileSystemPath) && !host.IsShowingSearchResults;
            bool hasSelection = sel.SelectedItems > 0;

            NewItemDropdownButton.IsEnabled = isRealFsFolder;
            CutButton.IsEnabled = hasSelection;
            CopyButton.IsEnabled = hasSelection;
            RenameButton.IsEnabled = sel.SelectedItems == 1;
            ShareCopyPathButton.IsEnabled = hasSelection;
            DeleteButton.IsEnabled = hasSelection;
            PasteButton.IsEnabled = isRealFsFolder && CanPasteFromClipboardSafe();
            OpenItemLocationButton.Visibility = host.IsShowingSearchResults ? Visibility.Visible : Visibility.Collapsed;
            OpenItemLocationButton.IsEnabled = host.IsShowingSearchResults && sel.SelectedItems == 1;
            SyncSearchFilterBarForActiveTab(sel);

            if (host.IsShowingSearchResults && host.IsSearchRunning)
            {
                SearchLoadMoreButton.Visibility = Visibility.Collapsed;
                StatusLeftText.Text = $"正在搜索… 已找到 {host.SearchMatchCount} 个项目";
                return;
            }

            SearchLoadMoreButton.Visibility = (host.IsShowingSearchResults && host.CanLoadMoreSearchResults)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (sel.SelectedItems > 0)
            {
                StatusLeftText.Text = sel.HasSizedFileSelection
                    ? $"{sel.TotalItems} 个项目  ·  已选择 {sel.SelectedItems} 个项目（{PidlManager.FormatByteSize(sel.SelectedSizeBytes)}）"
                    : $"{sel.TotalItems} 个项目  ·  已选择 {sel.SelectedItems} 个项目";
            }
            else if (host.IsShowingSearchResults)
            {
                string backendLabel = host.LastSearchBackend switch
                {
                    SearchBackendKind.Everything => "Everything 极速索引",
                    SearchBackendKind.MemoryCache or SearchBackendKind.NativeFastScan => "极速扫描",
                    _ => string.Empty
                };

                string? notice = host.LastSearchNotice;
                if (sel.TotalItems == 0 && !string.IsNullOrWhiteSpace(notice))
                {
                    StatusLeftText.Text = notice!;
                }
                else if (host.IsSearchTruncated)
                {
                    string baseText = !string.IsNullOrEmpty(backendLabel)
                        ? $"已显示前 {sel.TotalItems} 个匹配项目  ·  {backendLabel} ({host.LastSearchElapsedMs} ms)"
                        : $"已显示前 {sel.TotalItems} 个匹配项目（可继续加载更多或输入更精确关键词）";
                    StatusLeftText.Text = !string.IsNullOrWhiteSpace(notice) ? $"{baseText}  ·  {notice}" : baseText;
                }
                else if (!string.IsNullOrEmpty(backendLabel))
                {
                    string baseText = $"{sel.TotalItems} 个项目  ·  {backendLabel} ({host.LastSearchElapsedMs} ms)";
                    StatusLeftText.Text = !string.IsNullOrWhiteSpace(notice) ? $"{baseText}  ·  {notice}" : baseText;
                }
                else
                {
                    StatusLeftText.Text = !string.IsNullOrWhiteSpace(notice)
                        ? $"{sel.TotalItems} 个项目  ·  {notice}"
                        : $"{sel.TotalItems} 个项目";
                }
            }
            else
            {
                StatusLeftText.Text = $"{sel.TotalItems} 个项目";
            }
        }

        private static uint _clipboardSequence = uint.MaxValue;
        private static bool _clipboardHasFiles;
        private static bool CanPasteFromClipboardSafe()
        {
            uint current = NativeMethods.GetClipboardSequenceNumber();
            if (current != 0 && current == _clipboardSequence) return _clipboardHasFiles;
            try
            {
                _clipboardHasFiles = Clipboard.ContainsFileDropList() || Clipboard.ContainsData("Shell IDList Array");
                _clipboardSequence = current;
                return _clipboardHasFiles;
            }
            catch { _clipboardSequence = uint.MaxValue; return false; }
        }

        public void PrepareForForceExit(bool skipPerWindowSave = false)
        {
            _forceExitProcess = true;
            if (skipPerWindowSave)
            {
                _skipSaveOnForceClose = true;
            }
        }

        public void ForceExitApplication()
        {
            _forceExitProcess = true;
            if (App.CurrentApp != null)
            {
                App.CurrentApp.ForceExitAllWindows();
                return;
            }
            Close();
            Application.Current?.Shutdown();
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            TabDragCoordinator.Shared.NotifyWindowClosingOrClosed(this);
            if (_skipSessionPersistence || _forceExitProcess || !_enableWarmStandby)
                return;

            bool shouldStandby = App.CurrentApp?.ShouldWindowEnterWarmStandby(this) ?? true;
            if (!shouldStandby)
                return;

            e.Cancel = true;
            EnterWarmStandby();
        }

        private void EnterWarmStandby()
        {
            _shellViewRegistration.Dispose();
            SaveConfigurationSnapshot(isWindowClosing: true);

            _statusRefreshTimer.Stop();
            _selectionSyncTimer.Stop();
            _selectionSyncQueued = false;
            _selectionSyncDirtyDuringCooldown = false;
            _searchDebounceTimer.Stop();
            ClearDragHoverState();

            CancelPendingPreviewLoad();
            ClearPreviewCache();
            _lastPreviewSelectionKey = string.Empty;
            ClearPreviewBodyContent();

            _addressParseCts?.Cancel();
            ExitAddressEditMode();

            // Hide window immediately for 0ms perceived close, then release all tab COM browsers cleanly
            Hide();

            _closingTabs.Clear();
            _deferredMountTabs.Clear();
            _awaitingRevealTabs.Clear();
            _activeOpenAnimCount = 0;
            _prewarmIdleTimer.Stop();
            _prewarmScheduled = false;
            foreach (ExplorerTabItem tab in _tabs)
            {
                BrowserStackGrid.Children.Remove(tab.BrowserHost);
                _pendingDisposeTabs.Remove(tab);
                tab.Dispose();
            }
            _tabs.Clear();
            FlushPendingDisposedTabs();
            TrimPrewarmedPoolTo(1);
            _selectedTab = null;
            _initialAutoFallbackTab = null;
            _lastRenderedBreadcrumbKey = string.Empty;
            _lastRenderedBreadcrumbContentKey = string.Empty;
            _lastRenderedBreadcrumbTabId = null;
            _lastRenderedBreadcrumbDepth = 0;
            _suppressNextBreadcrumbSlideTabId = null;
            _closedTabs.Clear();

            // Keep 1 prewarmed host ready so the next folder open completes in ~40ms
            SchedulePrewarmThisPcHost(delayMs: 250);
        }

        private void OnAppAvailableUpdateChanged(AppReleaseInfo? release)
        {
            if (_isClosingWindow)
                return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => ApplyAvailableUpdateIndicator(release)));
                return;
            }
            ApplyAvailableUpdateIndicator(release);
        }

        private void ApplyAvailableUpdateIndicator(AppReleaseInfo? release)
        {
            if (_isClosingWindow)
                return;

            if (release != null)
            {
                MoreMenuUpdateDot.Visibility = Visibility.Visible;
                StatusUpdatePillButton.Content = string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UpdateStrings.StatusPillUpdateAvailableFormat,
                    release.Version);
                StatusUpdatePillButton.ToolTip = string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    UpdateStrings.StatusPillToolTipFormat,
                    release.Version);
                StatusUpdatePillButton.Visibility = Visibility.Visible;
            }
            else
            {
                MoreMenuUpdateDot.Visibility = Visibility.Collapsed;
                StatusUpdatePillButton.Visibility = Visibility.Collapsed;
            }
        }

        private void StatusUpdatePillButton_Click(object sender, RoutedEventArgs e) =>
            App.CurrentApp?.ShowUpdateDialog(this);

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            if (App.CurrentApp != null)
            {
                App.CurrentApp.AvailableUpdateChanged -= OnAppAvailableUpdateChanged;
            }
            TabDragCoordinator.Shared.NotifyWindowClosingOrClosed(this);
            if (_cachedTabStripPanel != null)
            {
                _cachedTabStripPanel.LayoutSlotsUpdated -= TabStripPanel_LayoutSlotsUpdated;
                _cachedTabStripPanel = null;
            }
            _shellViewRegistration.Dispose();
            if (_sharedStore != null) _sharedStore.Changed -= SharedConfigurationChanged;
            AddressSuggestPopup.IsOpen = false;
            if (!_skipSaveOnForceClose)
            {
                SaveConfigurationSnapshot(isWindowClosing: true);
            }

            _isClosingWindow = true;
            _loadedTcs.TrySetResult(false);
            _statusRefreshTimer.Stop();
            _selectionSyncTimer.Stop();
            _selectionSyncQueued = false;
            _selectionSyncDirtyDuringCooldown = false;
            _searchDebounceTimer.Stop();
            ClearDragHoverState();

            CancelPendingPreviewLoad();
            ClearPreviewBodyContent();

            _addressParseCts?.Cancel();
            _addressParseCts?.Dispose();
            _addressSuggestCts?.Cancel();
            _addressSuggestCts?.Dispose();

            _windowHwndSource?.RemoveHook(MainWindowWndProc);
            _windowHwndSource = null;
            ComponentDispatcher.ThreadPreprocessMessage -= ComponentDispatcher_ThreadPreprocessMessage;

            DiscardPrewarmedHost();
            PidlManager.Free(ref _cachedThisPcPidl);

            _closingTabs.Clear();
            _deferredMountTabs.Clear();
            _awaitingRevealTabs.Clear();
            _activeOpenAnimCount = 0;
            foreach (ExplorerTabItem tab in _tabs)
            {
                _pendingDisposeTabs.Remove(tab);
                tab.Dispose();
            }
            _tabs.Clear();
            FlushPendingDisposedTabs();
            BrowserStackGrid.Children.Clear();
        }
    }
}
