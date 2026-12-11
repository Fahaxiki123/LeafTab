using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using LeafTab.Models;
using LeafTab.Shared;

namespace LeafTab.Services
{
    // One UI-thread-owned source of truth. Windows share collections immediately;
    // only disk persistence is debounced, never the propagation of user edits.
    internal sealed class AppConfigStore
    {
        private static AppConfigStore? _current;
        internal static AppConfigStore Current => _current ??= new AppConfigStore(AppConfigService.Load(), c => AppConfigService.Save(c));
        private readonly AppConfig _config;
        private readonly Func<AppConfig, bool> _save;
        private readonly DispatcherTimer _timer;
        internal ObservableCollection<BookmarkItemViewModel> Bookmarks { get; } = new ObservableCollection<BookmarkItemViewModel>();
        internal List<string> RecentFolders { get; }
        internal AppConfig Settings => _config;
        internal bool ConservativeTakeoverMode => _config.ConservativeTakeoverMode;
        internal string DefaultNewTabLocation => _config.DefaultNewTabLocation;
        internal bool ReuseExistingFolderTab => _config.ReuseExistingFolderTab;
        internal bool EnableSearchCommandBarMorph => _config.EnableSearchCommandBarMorph;
        internal int SearchInitialLimit => _config.SearchInitialLimit;
        internal bool PreviewMarkdownDefaultRaw => _config.PreviewMarkdownDefaultRaw;
        internal bool UseTimestampPasteNaming => _config.UseTimestampPasteNaming;
        internal IReadOnlyDictionary<string, string>? CustomShortcuts => _config.CustomShortcuts;
        internal event EventHandler? Changed;

        internal static bool? TryGetCurrentConservativeTakeoverMode() => _current?._config.ConservativeTakeoverMode;

        internal AppConfigStore(AppConfig config, Func<AppConfig, bool> save)
        {
            _config = config;
            _save = save;
            RecentFolders = new List<string>(config.RecentFolders.Where(s => !string.IsNullOrWhiteSpace(s)).Take(15));
            foreach (var b in config.Bookmarks)
            {
                if (!string.IsNullOrWhiteSpace(b.TargetPath))
                {
                    BookmarkItemViewModel vm = AppConfigService.CreateBookmarkViewModelFast(b.Title, b.TargetPath);
                    vm.ExtensionData = b.ExtensionData;
                    Bookmarks.Add(vm);
                }
            }
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1800) };
            _timer.Tick += (_, _) => Flush();
            Bookmarks.CollectionChanged += (_, _) => { ScheduleSave(); Changed?.Invoke(this, EventArgs.Empty); };
        }

        internal void UpdatePreferences(bool bookmarkBar, bool previewPane, bool warmStandby) =>
            UpdatePreferences(bookmarkBar, previewPane, warmStandby, _config.PreviewPaneWidthDip, _config.RestorePreviousTabs);

        internal void UpdatePreferences(
            bool bookmarkBar,
            bool previewPane,
            bool warmStandby,
            double previewPaneWidthDip,
            bool restorePreviousTabs)
        {
            double sanitizedWidth = (double.IsNaN(previewPaneWidthDip) || double.IsInfinity(previewPaneWidthDip) || previewPaneWidthDip < 220.0)
                ? 340.0
                : Math.Min(1600.0, previewPaneWidthDip);

            bool changed =
                _config.ShowBookmarkBar != bookmarkBar ||
                _config.ShowPreviewPane != previewPane ||
                _config.EnableWarmStandby != warmStandby ||
                Math.Abs(_config.PreviewPaneWidthDip - sanitizedWidth) >= 0.5 ||
                _config.RestorePreviousTabs != restorePreviousTabs;

            _config.ShowBookmarkBar = bookmarkBar;
            _config.ShowPreviewPane = previewPane;
            _config.EnableWarmStandby = warmStandby;
            _config.PreviewPaneWidthDip = sanitizedWidth;
            _config.RestorePreviousTabs = restorePreviousTabs;
            if (!restorePreviousTabs)
            {
                _config.OpenTabs.Clear();
                _config.SelectedTabIndex = 0;
            }

            ScheduleSave();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateSavedTabs(IReadOnlyList<SavedTabConfigItem>? openTabs, int selectedTabIndex)
        {
            _config.OpenTabs.Clear();
            if (_config.RestorePreviousTabs && openTabs != null && openTabs.Count > 0)
            {
                foreach (SavedTabConfigItem item in openTabs)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.CurrentPath))
                    {
                        _config.OpenTabs.Add(item);
                    }
                }
                _config.SelectedTabIndex = Math.Max(0, Math.Min(selectedTabIndex, Math.Max(0, _config.OpenTabs.Count - 1)));
            }
            else
            {
                _config.SelectedTabIndex = 0;
            }
        }

        internal void UpdatePlacement(Rect bounds, bool maximized)
        {
            if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
                !double.IsNaN(bounds.Left) && !double.IsNaN(bounds.Top))
            {
                _config.WindowLeft = bounds.Left; _config.WindowTop = bounds.Top;
                _config.WindowWidth = bounds.Width; _config.WindowHeight = bounds.Height;
            }
            _config.IsMaximized = maximized;
        }

        internal void UpdateAutoCheckForUpdates(bool enabled)
        {
            bool changed = _config.AutoCheckForUpdates != enabled;
            _config.AutoCheckForUpdates = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateSkippedUpdateVersion(string? version)
        {
            string? normalized = string.IsNullOrWhiteSpace(version) ? null : version!.Trim();
            bool changed = !string.Equals(_config.SkippedUpdateVersion, normalized, StringComparison.OrdinalIgnoreCase);
            _config.SkippedUpdateVersion = normalized;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateLastUpdateCheckUtc(DateTimeOffset utcNow)
        {
            _config.LastUpdateCheckUtc = utcNow.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            Flush();
        }

        internal void UpdateConservativeTakeoverMode(bool enabled)
        {
            bool changed = _config.ConservativeTakeoverMode != enabled;
            _config.ConservativeTakeoverMode = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateRestorePreviousTabs(bool enabled)
        {
            bool changed = _config.RestorePreviousTabs != enabled;
            _config.RestorePreviousTabs = enabled;
            if (!enabled)
            {
                _config.OpenTabs.Clear();
                _config.SelectedTabIndex = 0;
            }
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateEnableWarmStandby(bool enabled)
        {
            bool changed = _config.EnableWarmStandby != enabled;
            _config.EnableWarmStandby = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateShowBookmarkBar(bool enabled)
        {
            bool changed = _config.ShowBookmarkBar != enabled;
            _config.ShowBookmarkBar = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdatePreviewPaneWidthDip(double previewPaneWidthDip, bool flushImmediately = false)
        {
            double sanitizedWidth = (double.IsNaN(previewPaneWidthDip) || double.IsInfinity(previewPaneWidthDip) || previewPaneWidthDip < 220.0)
                ? 340.0
                : Math.Min(1600.0, previewPaneWidthDip);
            bool changed = Math.Abs(_config.PreviewPaneWidthDip - sanitizedWidth) >= 0.5;
            _config.PreviewPaneWidthDip = sanitizedWidth;
            if (flushImmediately) Flush();
            else ScheduleSave();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateDefaultNewTabLocation(string? location)
        {
            string normalized = AppConfig.NormalizeDefaultNewTabLocation(location);
            bool changed = !string.Equals(_config.DefaultNewTabLocation, normalized, StringComparison.Ordinal);
            _config.DefaultNewTabLocation = normalized;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateReuseExistingFolderTab(bool enabled)
        {
            bool changed = _config.ReuseExistingFolderTab != enabled;
            _config.ReuseExistingFolderTab = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateEnableSearchCommandBarMorph(bool enabled)
        {
            bool changed = _config.EnableSearchCommandBarMorph != enabled;
            _config.EnableSearchCommandBarMorph = enabled;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateSearchInitialLimit(int limit)
        {
            int normalized = AppConfig.NormalizeSearchInitialLimit(limit);
            bool changed = _config.SearchInitialLimit != normalized;
            _config.SearchInitialLimit = normalized;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdatePreviewMarkdownDefaultRaw(bool rawByDefault)
        {
            bool changed = _config.PreviewMarkdownDefaultRaw != rawByDefault;
            _config.PreviewMarkdownDefaultRaw = rawByDefault;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateUseTimestampPasteNaming(bool useTimestamp)
        {
            bool changed = _config.UseTimestampPasteNaming != useTimestamp;
            _config.UseTimestampPasteNaming = useTimestamp;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateCustomShortcuts(IReadOnlyDictionary<string, string>? customShortcuts)
        {
            Dictionary<string, string>? normalized = null;
            if (customShortcuts != null && customShortcuts.Count > 0)
            {
                var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> kv in customShortcuts)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                        continue;
                    copy[kv.Key.Trim()] = (kv.Value ?? string.Empty).Trim();
                }
                if (copy.Count > 0)
                    normalized = copy;
            }

            bool changed = !AreShortcutDictionariesEqual(_config.CustomShortcuts, normalized);
            _config.CustomShortcuts = normalized;
            Flush();
            if (changed) Changed?.Invoke(this, EventArgs.Empty);
        }

        internal void UpdateSingleCustomShortcut(string actionId, string? canonicalGestureOrNullForDefault)
        {
            if (string.IsNullOrWhiteSpace(actionId))
                return;

            string key = actionId.Trim();
            var next = _config.CustomShortcuts != null
                ? new Dictionary<string, string>(_config.CustomShortcuts, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (canonicalGestureOrNullForDefault == null)
            {
                next.Remove(key);
            }
            else
            {
                next[key] = canonicalGestureOrNullForDefault.Trim();
            }

            UpdateCustomShortcuts(next.Count > 0 ? next : null);
        }

        internal AppConfig CreateSnapshot()
        {
            return new AppConfig
            {
                ExtensionData = _config.ExtensionData,
                Version = _config.Version,
                WindowLeft = _config.WindowLeft,
                WindowTop = _config.WindowTop,
                WindowWidth = _config.WindowWidth,
                WindowHeight = _config.WindowHeight,
                IsMaximized = _config.IsMaximized,
                ShowBookmarkBar = _config.ShowBookmarkBar,
                BookmarksInitialized = _config.BookmarksInitialized,
                ShowPreviewPane = _config.ShowPreviewPane,
                Bookmarks = Bookmarks.Select(b => new BookmarkConfigItem
                {
                    Title = b.Title,
                    TargetPath = b.TargetPath,
                    ExtensionData = b.ExtensionData
                }).ToList(),
                OpenTabs = _config.RestorePreviousTabs
                    ? _config.OpenTabs.Select(t => new SavedTabConfigItem
                    {
                        CurrentPath = t.CurrentPath,
                        HistoryPaths = new List<string>(t.HistoryPaths ?? new List<string>()),
                        HistoryIndex = t.HistoryIndex,
                        ExtensionData = t.ExtensionData
                    }).ToList()
                    : new List<SavedTabConfigItem>(),
                SelectedTabIndex = _config.RestorePreviousTabs ? _config.SelectedTabIndex : 0,
                EnableWarmStandby = _config.EnableWarmStandby,
                RecentFolders = new List<string>(RecentFolders),
                PreviewPaneWidthDip = _config.PreviewPaneWidthDip,
                RestorePreviousTabs = _config.RestorePreviousTabs,
                AutoCheckForUpdates = _config.AutoCheckForUpdates,
                LastUpdateCheckUtc = _config.LastUpdateCheckUtc,
                SkippedUpdateVersion = _config.SkippedUpdateVersion,
                ConservativeTakeoverMode = _config.ConservativeTakeoverMode,
                DefaultNewTabLocation = _config.DefaultNewTabLocation,
                ReuseExistingFolderTab = _config.ReuseExistingFolderTab,
                EnableSearchCommandBarMorph = _config.EnableSearchCommandBarMorph,
                SearchInitialLimit = _config.SearchInitialLimit,
                PreviewMarkdownDefaultRaw = _config.PreviewMarkdownDefaultRaw,
                UseTimestampPasteNaming = _config.UseTimestampPasteNaming,
                CustomShortcuts = _config.CustomShortcuts != null && _config.CustomShortcuts.Count > 0
                    ? new Dictionary<string, string>(_config.CustomShortcuts, StringComparer.OrdinalIgnoreCase)
                    : null
            };
        }

        private static bool AreShortcutDictionariesEqual(
            IReadOnlyDictionary<string, string>? left,
            IReadOnlyDictionary<string, string>? right)
        {
            int leftCount = left?.Count ?? 0;
            int rightCount = right?.Count ?? 0;
            if (leftCount != rightCount)
                return false;
            if (leftCount == 0)
                return true;

            foreach (KeyValuePair<string, string> kv in left!)
            {
                if (!right!.TryGetValue(kv.Key, out string? other) ||
                    !string.Equals(kv.Value, other, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        internal void ScheduleSave() { _timer.Stop(); _timer.Start(); }

        internal bool Flush()
        {
            _timer.Stop();
            _config.BookmarksInitialized = true;
            _config.Bookmarks = Bookmarks.Select(b => new BookmarkConfigItem
            {
                Title = b.Title,
                TargetPath = b.TargetPath,
                ExtensionData = b.ExtensionData
            }).ToList();
            _config.RecentFolders = new List<string>(RecentFolders);
            if (!_config.RestorePreviousTabs)
            {
                // Closing a window intentionally closes its tabs unless opt-in tab restore is enabled.
                _config.OpenTabs.Clear();
                _config.SelectedTabIndex = 0;
            }
            bool saved = _save(_config);
            if (!saved) DiagnosticLog.Write("config-save-failed");
            return saved;
        }
    }
}
