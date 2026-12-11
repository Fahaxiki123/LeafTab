using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Shared;

namespace LeafTab.ViewModels
{
    internal sealed class SettingsOptionItem<T>
    {
        public T Value { get; }
        public string Label { get; }

        public SettingsOptionItem(T value, string label)
        {
            Value = value;
            Label = label;
        }

        public override string ToString() => Label;
    }

    internal sealed class ShortcutBindingRowViewModel : INotifyPropertyChanged
    {
        private string _effectiveCanonicalGesture;
        private bool _isRecording;
        private bool _hasConflict;

        public string ActionId { get; }
        public string GroupKey { get; }
        public string Title { get; }
        public string Description { get; }
        public string DefaultGesture { get; }

        public ShortcutBindingRowViewModel(ShortcutActionDescriptor descriptor, string effectiveCanonicalGesture)
        {
            ActionId = descriptor.ActionId;
            GroupKey = descriptor.GroupKey;
            Title = descriptor.Title;
            Description = descriptor.Description;
            DefaultGesture = descriptor.DefaultGesture;
            _effectiveCanonicalGesture = effectiveCanonicalGesture ?? string.Empty;
        }

        public string EffectiveCanonicalGesture
        {
            get => _effectiveCanonicalGesture;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_effectiveCanonicalGesture, next, StringComparison.Ordinal))
                {
                    _effectiveCanonicalGesture = next;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(KeycapText));
                    OnPropertyChanged(nameof(IsModifiedFromDefault));
                }
            }
        }

        public bool IsRecording
        {
            get => _isRecording;
            set
            {
                if (_isRecording != value)
                {
                    _isRecording = value;
                    if (!value)
                    {
                        HasConflict = false;
                    }
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(KeycapText));
                }
            }
        }

        public bool HasConflict
        {
            get => _hasConflict;
            set
            {
                if (_hasConflict != value)
                {
                    _hasConflict = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsModifiedFromDefault =>
            !string.Equals(_effectiveCanonicalGesture, DefaultGesture, StringComparison.OrdinalIgnoreCase);

        public string KeycapText
        {
            get
            {
                if (_isRecording)
                    return "请按下组合键…";

                if (string.IsNullOrEmpty(_effectiveCanonicalGesture))
                    return "未绑定";

                return ShortcutConfigService.FormatDisplayGesture(_effectiveCanonicalGesture);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    internal sealed class SettingsViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly AppConfigStore _store;
        private readonly Dispatcher _dispatcher;
        private Func<bool, (bool Ok, string Message)>? _onSetDefaultExplorer;
        private Action<string>? _onStatusMessage;
        private bool _syncingFromStore;
        private bool _disposed;

        private string _activeSection = "general";
        private bool _restorePreviousTabs;
        private string _defaultNewTabLocation = AppConfig.DefaultNewTabLocationThisPc;
        private bool _reuseExistingFolderTab = true;
        private bool _enableWarmStandby = true;
        private bool _showBookmarkBar;

        private bool _defaultExplorerEnabled;
        private bool _conservativeTakeoverMode;
        private bool _contextMenuEnabled;
        private bool _isHealthPanelExpanded = true;
        private bool _delegateExecuteReady;
        private bool _explorerLauncherBridgeReady;
        private bool _conservativeModeActive;
        private bool _isFixedInstallLocation;

        private bool _everythingDetected;
        private string _everythingStatusText = "正在检测本机 Everything…";
        private string _everythingBadgeText = "检测中";
        private bool _enableSearchCommandBarMorph = true;
        private int _searchInitialLimit = 400;

        private double _previewPaneWidthDip = 340.0;
        private bool _previewMarkdownDefaultRaw;

        private bool _useTimestampPasteNaming = true;
        private string? _recordingActionId;
        private string _shortcutConflictMessage = string.Empty;

        private bool _isUpdateSectionExpanded = true;
        private bool _autoCheckForUpdates = true;

        public event PropertyChangedEventHandler? PropertyChanged;
        public event Action<string>? SaveFeedbackRequested;

        public IReadOnlyList<SettingsOptionItem<string>> NewTabLocationOptions { get; } =
            new[]
            {
                new SettingsOptionItem<string>(AppConfig.DefaultNewTabLocationThisPc, "此电脑"),
                new SettingsOptionItem<string>(AppConfig.DefaultNewTabLocationDesktop, "桌面"),
                new SettingsOptionItem<string>(AppConfig.DefaultNewTabLocationDownloads, "下载"),
                new SettingsOptionItem<string>(AppConfig.DefaultNewTabLocationCurrentFolder, "当前标签路径")
            };

        public IReadOnlyList<SettingsOptionItem<int>> SearchInitialLimitOptions { get; } =
            new[]
            {
                new SettingsOptionItem<int>(400, "400 项"),
                new SettingsOptionItem<int>(1000, "1,000 项"),
                new SettingsOptionItem<int>(2500, "2,500 项")
            };

        public IReadOnlyList<SettingsOptionItem<bool>> MarkdownModeOptions { get; } =
            new[]
            {
                new SettingsOptionItem<bool>(false, "排版渲染视图"),
                new SettingsOptionItem<bool>(true, "原始纯文本")
            };

        public IReadOnlyList<SettingsOptionItem<bool>> PasteNamingOptions { get; } =
            new[]
            {
                new SettingsOptionItem<bool>(true, "时间戳（截图_20261211_103000）"),
                new SettingsOptionItem<bool>(false, "简洁序号（剪贴板图片）")
            };

        public ObservableCollection<ShortcutBindingRowViewModel> FileShortcutRows { get; } =
            new ObservableCollection<ShortcutBindingRowViewModel>();

        public ObservableCollection<ShortcutBindingRowViewModel> TabShortcutRows { get; } =
            new ObservableCollection<ShortcutBindingRowViewModel>();

        public SettingsViewModel(
            AppConfigStore store,
            Func<bool, (bool Ok, string Message)>? onSetDefaultExplorer = null,
            Action<string>? onStatusMessage = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _dispatcher = Dispatcher.CurrentDispatcher;
            _onSetDefaultExplorer = onSetDefaultExplorer;
            _onStatusMessage = onStatusMessage;

            VersionDisplayText = BuildVersionDisplayText();
            ConfigFilePathText = AppConfigService.ConfigFilePath;
            DiagnosticLogPathText = DiagnosticLog.DirectoryPath;

            foreach (ShortcutActionDescriptor action in ShortcutConfigService.GetAllActions())
            {
                string effective = ShortcutConfigService.GetEffectiveGestureText(action.ActionId, _store.CustomShortcuts);
                var row = new ShortcutBindingRowViewModel(action, effective);
                if (string.Equals(action.GroupKey, ShortcutConfigService.GroupFiles, StringComparison.Ordinal))
                    FileShortcutRows.Add(row);
                else
                    TabShortcutRows.Add(row);
            }

            SyncFromStore();
            RefreshHealthSnapshot();
            RefreshEverythingStatus(emitFeedback: false);

            _store.Changed += OnStoreChanged;
            ShellIntegrationService.DefaultExplorerChanged += OnDefaultExplorerChanged;
        }

        public string VersionDisplayText { get; }
        public string ConfigFilePathText { get; }
        public string DiagnosticLogPathText { get; }
        public string RepositoryUrl => "https://github.com/" + GitHubAppUpdateService.RepositoryOwnerAndName;
        public string ReleasesUrl => GitHubAppUpdateService.ReleasesHomeUrl;

        public void UpdateCallbacks(
            Func<bool, (bool Ok, string Message)>? onSetDefaultExplorer,
            Action<string>? onStatusMessage)
        {
            _onSetDefaultExplorer = onSetDefaultExplorer;
            _onStatusMessage = onStatusMessage;
        }

        public string ActiveSection
        {
            get => _activeSection;
            set
            {
                string next = string.IsNullOrWhiteSpace(value) ? "general" : value;
                if (!string.Equals(_activeSection, next, StringComparison.Ordinal))
                {
                    CancelShortcutRecording();
                    _activeSection = next;
                    OnPropertyChanged();
                }
            }
        }

        // ==================== TAB 1: GENERAL ====================

        public bool RestorePreviousTabs
        {
            get => _restorePreviousTabs;
            set
            {
                if (SetField(ref _restorePreviousTabs, value) && !_syncingFromStore)
                {
                    _store.UpdateRestorePreviousTabs(value);
                    EmitSaved();
                }
            }
        }

        public string DefaultNewTabLocation
        {
            get => _defaultNewTabLocation;
            set
            {
                string normalized = AppConfig.NormalizeDefaultNewTabLocation(value);
                if (SetField(ref _defaultNewTabLocation, normalized) && !_syncingFromStore)
                {
                    _store.UpdateDefaultNewTabLocation(normalized);
                    EmitSaved();
                }
            }
        }

        public bool ReuseExistingFolderTab
        {
            get => _reuseExistingFolderTab;
            set
            {
                if (SetField(ref _reuseExistingFolderTab, value) && !_syncingFromStore)
                {
                    _store.UpdateReuseExistingFolderTab(value);
                    EmitSaved();
                }
            }
        }

        public bool EnableWarmStandby
        {
            get => _enableWarmStandby;
            set
            {
                if (SetField(ref _enableWarmStandby, value) && !_syncingFromStore)
                {
                    _store.UpdateEnableWarmStandby(value);
                    EmitSaved();
                }
            }
        }

        public bool ShowBookmarkBar
        {
            get => _showBookmarkBar;
            set
            {
                if (SetField(ref _showBookmarkBar, value) && !_syncingFromStore)
                {
                    _store.UpdateShowBookmarkBar(value);
                    EmitSaved();
                }
            }
        }

        // ==================== TAB 2: INTEGRATION ====================

        public bool DefaultExplorerEnabled
        {
            get => _defaultExplorerEnabled;
            set
            {
                if (_syncingFromStore)
                {
                    SetField(ref _defaultExplorerEnabled, value);
                    return;
                }

                if (_defaultExplorerEnabled == value)
                    return;

                (bool ok, string msg) = _onSetDefaultExplorer != null
                    ? _onSetDefaultExplorer(value)
                    : ShellIntegrationService.SetDefaultExplorerEnabled(value, _store.ConservativeTakeoverMode);

                RefreshHealthSnapshot();
                // Always notify so ToggleButton snaps back cleanly if user cancelled or operation failed.
                OnPropertyChanged(nameof(DefaultExplorerEnabled));
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    _onStatusMessage?.Invoke(msg);
                    EmitSaved(ok ? (value ? "已启用默认资源管理器接管" : "已还原系统默认资源管理器") : msg);
                }
                else if (ok)
                {
                    EmitSaved();
                }
            }
        }

        public bool ConservativeTakeoverMode
        {
            get => _conservativeTakeoverMode;
            set
            {
                if (!SetField(ref _conservativeTakeoverMode, value) || _syncingFromStore)
                    return;

                _store.UpdateConservativeTakeoverMode(value);
                if (ShellIntegrationService.IsDefaultExplorerEnabledCore(
                    ShellIntegrationService.DefaultClassesRoot,
                    ShellIntegrationService.GetCurrentExecutablePath(),
                    conservativeMode: true))
                {
                    var res = ShellIntegrationService.SetDefaultExplorerEnabled(true, conservativeMode: value);
                    if (!string.IsNullOrWhiteSpace(res.Message))
                        _onStatusMessage?.Invoke(res.Message);
                }

                RefreshHealthSnapshot();
                EmitSaved(value ? "已切换为保守兼容模式" : "已切换为完整接管模式");
            }
        }

        public bool ContextMenuEnabled
        {
            get => _contextMenuEnabled;
            set
            {
                if (_syncingFromStore)
                {
                    SetField(ref _contextMenuEnabled, value);
                    return;
                }

                if (_contextMenuEnabled == value)
                    return;

                var res = ShellIntegrationService.SetContextMenuEnabled(value);
                RefreshHealthSnapshot();
                OnPropertyChanged(nameof(ContextMenuEnabled));
                if (!string.IsNullOrWhiteSpace(res.Message))
                    _onStatusMessage?.Invoke(res.Message);
                EmitSaved(res.Ok ? (value ? "已添加系统右键菜单" : "已移除系统右键菜单") : res.Message);
            }
        }

        public bool IsHealthPanelExpanded
        {
            get => _isHealthPanelExpanded;
            set => SetField(ref _isHealthPanelExpanded, value);
        }

        public bool DelegateExecuteReady => _delegateExecuteReady;
        public bool ExplorerLauncherBridgeReady => _explorerLauncherBridgeReady;
        public bool ConservativeModeActive => _conservativeModeActive;
        public bool IsFixedInstallLocation => _isFixedInstallLocation;

        public string HealthBadgeText
        {
            get
            {
                if (!_defaultExplorerEnabled && !_delegateExecuteReady)
                    return "已关闭";

                int total = _conservativeTakeoverMode ? 3 : 4;
                int healthy = 0;
                if (_delegateExecuteReady) healthy++;
                if (!_conservativeTakeoverMode && _explorerLauncherBridgeReady) healthy++;
                if (_defaultExplorerEnabled) healthy++;
                if (_isFixedInstallLocation) healthy++;

                if (healthy == total)
                    return _conservativeTakeoverMode ? $"{healthy}/{total} 保守模式" : $"{healthy}/{total} 正常";

                return $"{healthy}/{total} 需注意";
            }
        }

        public bool IsHealthAllGood
        {
            get
            {
                if (!_defaultExplorerEnabled) return false;
                return _delegateExecuteReady &&
                       (_conservativeTakeoverMode ? !_explorerLauncherBridgeReady : _explorerLauncherBridgeReady) &&
                       _isFixedInstallLocation;
            }
        }

        public bool IsHealthWarning =>
            (_defaultExplorerEnabled || _delegateExecuteReady) && !IsHealthAllGood;

        public string BridgeLayerLabel =>
            _conservativeModeActive
                ? "ExplorerLauncher 桥接（保守模式已跳过）"
                : (_explorerLauncherBridgeReady
                    ? "ExplorerLauncher 零闪烁桥接"
                    : "ExplorerLauncher 桥接（未就绪）");

        public string InstallLocationLayerLabel =>
            _isFixedInstallLocation
                ? "运行于固定目录（防误删）"
                : "当前位于临时/下载目录（建议安装至固定目录）";

        public void RefreshHealthSnapshot()
        {
            ShellTakeoverHealthSnapshot snap = ShellIntegrationService.GetHealthSnapshot(
                exePath: null,
                conservativeMode: _store.ConservativeTakeoverMode);

            bool prevSync = _syncingFromStore;
            _syncingFromStore = true;
            try
            {
                SetField(ref _defaultExplorerEnabled, snap.DefaultExplorerEnabled, nameof(DefaultExplorerEnabled));
                SetField(ref _contextMenuEnabled, snap.ContextMenuEnabled, nameof(ContextMenuEnabled));
                SetField(ref _delegateExecuteReady, snap.DelegateExecuteReady, nameof(DelegateExecuteReady));
                SetField(ref _explorerLauncherBridgeReady, snap.ExplorerLauncherBridgeReady, nameof(ExplorerLauncherBridgeReady));
                SetField(ref _conservativeModeActive, snap.ConservativeModeActive, nameof(ConservativeModeActive));
                SetField(ref _isFixedInstallLocation, snap.IsFixedInstallLocation, nameof(IsFixedInstallLocation));

                OnPropertyChanged(nameof(HealthBadgeText));
                OnPropertyChanged(nameof(IsHealthAllGood));
                OnPropertyChanged(nameof(IsHealthWarning));
                OnPropertyChanged(nameof(BridgeLayerLabel));
                OnPropertyChanged(nameof(InstallLocationLayerLabel));
            }
            finally
            {
                _syncingFromStore = prevSync;
            }
        }

        // ==================== TAB 3: SEARCH ====================

        public bool EverythingDetected => _everythingDetected;
        public string EverythingStatusText => _everythingStatusText;
        public string EverythingBadgeText => _everythingBadgeText;

        public void RefreshEverythingStatus(bool emitFeedback = true)
        {
            bool found15 = NativeMethods.FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", null) != IntPtr.Zero;
            bool found14 = !found15 && NativeMethods.FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null) != IntPtr.Zero;
            bool foundIpc = !found15 && !found14 && NativeMethods.FindWindowW("EVERYTHING_IPC", null) != IntPtr.Zero;
            bool available = found15 || found14 || foundIpc || EverythingIpcClient.Shared.IsAvailable;

            _everythingDetected = available;
            if (found15)
            {
                _everythingBadgeText = "已连接 1.5a";
                _everythingStatusText = "已检测到 Everything 1.5a（零 DLL 直连；未索引盘符自动回退多线程扫描）";
            }
            else if (found14 || foundIpc || available)
            {
                _everythingBadgeText = "已连接";
                _everythingStatusText = "已检测到本机 Everything 服务（零 DLL 直连；未索引盘符自动回退多线程扫描）";
            }
            else
            {
                _everythingBadgeText = "未运行";
                _everythingStatusText = "未检测到运行中的 Everything（自动使用内建多线程扫描；启动 Everything 后可即时加速）";
            }

            OnPropertyChanged(nameof(EverythingDetected));
            OnPropertyChanged(nameof(EverythingBadgeText));
            OnPropertyChanged(nameof(EverythingStatusText));

            if (emitFeedback)
                EmitSaved(available ? "已检测到 Everything 服务" : "未检测到 Everything，将使用内建引擎");
        }

        public bool EnableSearchCommandBarMorph
        {
            get => _enableSearchCommandBarMorph;
            set
            {
                if (SetField(ref _enableSearchCommandBarMorph, value) && !_syncingFromStore)
                {
                    _store.UpdateEnableSearchCommandBarMorph(value);
                    EmitSaved();
                }
            }
        }

        public int SearchInitialLimit
        {
            get => _searchInitialLimit;
            set
            {
                int normalized = AppConfig.NormalizeSearchInitialLimit(value);
                if (SetField(ref _searchInitialLimit, normalized) && !_syncingFromStore)
                {
                    _store.UpdateSearchInitialLimit(normalized);
                    EmitSaved();
                }
            }
        }

        // ==================== TAB 4: PREVIEW ====================

        public double PreviewPaneWidthDip
        {
            get => _previewPaneWidthDip;
            set
            {
                double clamped = Math.Round(Math.Max(260.0, Math.Min(520.0, value)));
                if (Math.Abs(_previewPaneWidthDip - clamped) >= 0.5)
                {
                    _previewPaneWidthDip = clamped;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(PreviewPaneWidthReadout));
                    if (!_syncingFromStore)
                    {
                        _store.UpdatePreviewPaneWidthDip(clamped, flushImmediately: false);
                        EmitSaved();
                    }
                }
            }
        }

        public string PreviewPaneWidthReadout => $"{Math.Round(_previewPaneWidthDip):0} px";

        public bool PreviewMarkdownDefaultRaw
        {
            get => _previewMarkdownDefaultRaw;
            set
            {
                if (SetField(ref _previewMarkdownDefaultRaw, value) && !_syncingFromStore)
                {
                    _store.UpdatePreviewMarkdownDefaultRaw(value);
                    EmitSaved();
                }
            }
        }

        // ==================== TAB 5: SHORTCUTS ====================

        public bool UseTimestampPasteNaming
        {
            get => _useTimestampPasteNaming;
            set
            {
                if (SetField(ref _useTimestampPasteNaming, value) && !_syncingFromStore)
                {
                    _store.UpdateUseTimestampPasteNaming(value);
                    EmitSaved();
                }
            }
        }

        public string? RecordingActionId => _recordingActionId;

        public string ShortcutConflictMessage
        {
            get => _shortcutConflictMessage;
            private set
            {
                if (SetField(ref _shortcutConflictMessage, value))
                    OnPropertyChanged(nameof(HasShortcutConflict));
            }
        }

        public bool HasShortcutConflict => !string.IsNullOrEmpty(_shortcutConflictMessage);

        public void ToggleShortcutRecording(string actionId)
        {
            if (string.IsNullOrWhiteSpace(actionId))
                return;

            ShortcutConflictMessage = string.Empty;
            string? next = string.Equals(_recordingActionId, actionId, StringComparison.OrdinalIgnoreCase)
                ? null
                : actionId;
            _recordingActionId = next;
            UpdateShortcutRowRecordingStates();
        }

        public void CancelShortcutRecording()
        {
            if (_recordingActionId == null && string.IsNullOrEmpty(_shortcutConflictMessage))
                return;

            _recordingActionId = null;
            ShortcutConflictMessage = string.Empty;
            UpdateShortcutRowRecordingStates();
        }

        public void ClearRecordingShortcut()
        {
            if (string.IsNullOrEmpty(_recordingActionId))
                return;

            string actionId = _recordingActionId!;
            _recordingActionId = null;
            ShortcutConflictMessage = string.Empty;
            _store.UpdateSingleCustomShortcut(actionId, string.Empty);
            SyncShortcutRowsFromStore();
            EmitSaved("已清除该快捷键（禁用）");
        }

        public bool TryCommitRecordedShortcut(string canonicalGesture)
        {
            if (string.IsNullOrEmpty(_recordingActionId))
                return false;

            string actionId = _recordingActionId!;
            string? conflictId = ShortcutConfigService.FindConflictingActionId(actionId, canonicalGesture, _store.CustomShortcuts);
            if (!string.IsNullOrEmpty(conflictId))
            {
                string displayCombo = ShortcutConfigService.FormatDisplayGesture(canonicalGesture);
                string conflictTitle = ShortcutConfigService.GetActionDisplayName(conflictId!);
                ShortcutConflictMessage = $"快捷键「{displayCombo}」已被「{conflictTitle}」占用，请换一个组合键或先清除原绑定。";
                foreach (ShortcutBindingRowViewModel row in EnumerateAllShortcutRows())
                {
                    row.HasConflict = string.Equals(row.ActionId, actionId, StringComparison.OrdinalIgnoreCase);
                }
                return false;
            }

            _recordingActionId = null;
            ShortcutConflictMessage = string.Empty;

            string defaultGesture = ShortcutConfigService.GetDefaultGestureText(actionId);
            string? persisted = string.Equals(canonicalGesture, defaultGesture, StringComparison.OrdinalIgnoreCase)
                ? null
                : canonicalGesture;
            _store.UpdateSingleCustomShortcut(actionId, persisted);
            SyncShortcutRowsFromStore();
            EmitSaved($"已绑定为 {ShortcutConfigService.FormatDisplayGesture(canonicalGesture)}");
            return true;
        }

        public void ResetSingleShortcut(string actionId)
        {
            if (string.IsNullOrWhiteSpace(actionId))
                return;

            _recordingActionId = null;
            ShortcutConflictMessage = string.Empty;
            _store.UpdateSingleCustomShortcut(actionId, null);
            SyncShortcutRowsFromStore();
            EmitSaved("已恢复默认快捷键");
        }

        public void ResetAllShortcuts()
        {
            _recordingActionId = null;
            ShortcutConflictMessage = string.Empty;
            _store.UpdateCustomShortcuts(null);
            SyncShortcutRowsFromStore();
            EmitSaved("已重置全部快捷键");
        }

        // ==================== TAB 6: ABOUT & UPDATES ====================

        public bool IsUpdateSectionExpanded
        {
            get => _isUpdateSectionExpanded;
            set => SetField(ref _isUpdateSectionExpanded, value);
        }

        public bool AutoCheckForUpdates
        {
            get => _autoCheckForUpdates;
            set
            {
                if (SetField(ref _autoCheckForUpdates, value) && !_syncingFromStore)
                {
                    _store.UpdateAutoCheckForUpdates(value);
                    EmitSaved();
                }
            }
        }

        // ==================== SYNC & CLEANUP ====================

        public void RefreshLiveStates()
        {
            SyncFromStore();
            RefreshHealthSnapshot();
            RefreshEverythingStatus(emitFeedback: false);
        }

        private void OnStoreChanged(object? sender, EventArgs e)
        {
            if (!_disposed)
                SyncFromStore();
        }

        private void OnDefaultExplorerChanged(object? sender, EventArgs e)
        {
            if (_disposed)
                return;

            if (_dispatcher.CheckAccess())
            {
                RefreshHealthSnapshot();
            }
            else
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_disposed) RefreshHealthSnapshot();
                }));
            }
        }

        private void SyncFromStore()
        {
            bool prev = _syncingFromStore;
            _syncingFromStore = true;
            try
            {
                AppConfig cfg = _store.Settings;
                SetField(ref _restorePreviousTabs, cfg.RestorePreviousTabs, nameof(RestorePreviousTabs));
                SetField(ref _defaultNewTabLocation, cfg.DefaultNewTabLocation, nameof(DefaultNewTabLocation));
                SetField(ref _reuseExistingFolderTab, cfg.ReuseExistingFolderTab, nameof(ReuseExistingFolderTab));
                SetField(ref _enableWarmStandby, cfg.EnableWarmStandby, nameof(EnableWarmStandby));
                SetField(ref _showBookmarkBar, cfg.ShowBookmarkBar, nameof(ShowBookmarkBar));
                SetField(ref _conservativeTakeoverMode, cfg.ConservativeTakeoverMode, nameof(ConservativeTakeoverMode));
                SetField(ref _enableSearchCommandBarMorph, cfg.EnableSearchCommandBarMorph, nameof(EnableSearchCommandBarMorph));
                SetField(ref _searchInitialLimit, cfg.SearchInitialLimit, nameof(SearchInitialLimit));

                double clampedPreviewWidth = Math.Round(Math.Max(260.0, Math.Min(520.0, cfg.PreviewPaneWidthDip)));
                if (Math.Abs(_previewPaneWidthDip - clampedPreviewWidth) >= 0.5)
                {
                    _previewPaneWidthDip = clampedPreviewWidth;
                    OnPropertyChanged(nameof(PreviewPaneWidthDip));
                    OnPropertyChanged(nameof(PreviewPaneWidthReadout));
                }

                SetField(ref _previewMarkdownDefaultRaw, cfg.PreviewMarkdownDefaultRaw, nameof(PreviewMarkdownDefaultRaw));
                SetField(ref _useTimestampPasteNaming, cfg.UseTimestampPasteNaming, nameof(UseTimestampPasteNaming));
                SetField(ref _autoCheckForUpdates, cfg.AutoCheckForUpdates, nameof(AutoCheckForUpdates));

                SyncShortcutRowsFromStore();
            }
            finally
            {
                _syncingFromStore = prev;
            }
        }

        private void SyncShortcutRowsFromStore()
        {
            foreach (ShortcutBindingRowViewModel row in EnumerateAllShortcutRows())
            {
                row.EffectiveCanonicalGesture = ShortcutConfigService.GetEffectiveGestureText(row.ActionId, _store.CustomShortcuts);
                row.IsRecording = string.Equals(_recordingActionId, row.ActionId, StringComparison.OrdinalIgnoreCase);
                row.HasConflict = false;
            }
        }

        private void UpdateShortcutRowRecordingStates()
        {
            foreach (ShortcutBindingRowViewModel row in EnumerateAllShortcutRows())
            {
                row.IsRecording = string.Equals(_recordingActionId, row.ActionId, StringComparison.OrdinalIgnoreCase);
                row.HasConflict = false;
            }
        }

        private IEnumerable<ShortcutBindingRowViewModel> EnumerateAllShortcutRows()
        {
            foreach (ShortcutBindingRowViewModel row in FileShortcutRows) yield return row;
            foreach (ShortcutBindingRowViewModel row in TabShortcutRows) yield return row;
        }

        private void EmitSaved(string? message = null) =>
            SaveFeedbackRequested?.Invoke(string.IsNullOrWhiteSpace(message) ? "✓ 设置已保存" : ("✓ " + message!.Trim()));

        private static string BuildVersionDisplayText()
        {
            string version = "0.10.0";
            try
            {
                Assembly asm = typeof(SettingsViewModel).Assembly;
                string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(info))
                {
                    int plusIdx = info!.IndexOf('+');
                    version = (plusIdx > 0 ? info.Substring(0, plusIdx) : info).TrimStart('v', 'V');
                }
                else
                {
                    Version? v = asm.GetName().Version;
                    if (v != null)
                        version = $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
                }
            }
            catch
            {
            }

            return $"版本 {version} · 正式版 · x64（.NET Framework 4.8）";
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _store.Changed -= OnStoreChanged;
            ShellIntegrationService.DefaultExplorerChanged -= OnDefaultExplorerChanged;
        }
    }
}
