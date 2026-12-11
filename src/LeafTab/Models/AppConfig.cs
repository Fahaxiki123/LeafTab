using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Windows.Media;

namespace LeafTab.Models
{
    [DataContract]
    public sealed class AppConfig : IExtensibleDataObject
    {
        public ExtensionDataObject? ExtensionData { get; set; }

        [DataMember(Order = 1)]
        public int Version { get; set; } = 1;

        [DataMember(Order = 2)]
        public double? WindowLeft { get; set; }

        [DataMember(Order = 3)]
        public double? WindowTop { get; set; }

        [DataMember(Order = 4)]
        public double WindowWidth { get; set; } = 1160;

        [DataMember(Order = 5)]
        public double WindowHeight { get; set; } = 740;

        [DataMember(Order = 6)]
        public bool IsMaximized { get; set; }

        [DataMember(Order = 7)]
        public bool ShowBookmarkBar { get; set; }

        [DataMember(Order = 8)]
        public bool BookmarksInitialized { get; set; }

        [DataMember(Order = 9)]
        public bool ShowPreviewPane { get; set; }

        [DataMember(Order = 10)]
        public List<BookmarkConfigItem> Bookmarks { get; set; } = new List<BookmarkConfigItem>();

        [DataMember(Order = 11)]
        public List<SavedTabConfigItem> OpenTabs { get; set; } = new List<SavedTabConfigItem>();

        [DataMember(Order = 12)]
        public int SelectedTabIndex { get; set; }

        [DataMember(Order = 13)]
        public bool EnableWarmStandby { get; set; } = true;

        [DataMember(Order = 14)]
        public List<string> RecentFolders { get; set; } = new List<string>();

        [DataMember(Order = 15)]
        public double PreviewPaneWidthDip { get; set; } = 340.0;

        [DataMember(Order = 16)]
        public bool RestorePreviousTabs { get; set; }

        [DataMember(Order = 17)]
        public bool AutoCheckForUpdates { get; set; } = true;

        [DataMember(Order = 18)]
        public string? LastUpdateCheckUtc { get; set; }

        [DataMember(Order = 19)]
        public string? SkippedUpdateVersion { get; set; }

        [DataMember(Order = 20, EmitDefaultValue = false)]
        public bool ConservativeTakeoverMode { get; set; }

        [DataMember(Order = 21)]
        public string DefaultNewTabLocation { get; set; } = DefaultNewTabLocationThisPc;

        [DataMember(Order = 22)]
        public bool ReuseExistingFolderTab { get; set; } = true;

        [DataMember(Order = 23)]
        public bool EnableSearchCommandBarMorph { get; set; } = true;

        [DataMember(Order = 24)]
        public int SearchInitialLimit { get; set; } = 400;

        [DataMember(Order = 25, EmitDefaultValue = false)]
        public bool PreviewMarkdownDefaultRaw { get; set; }

        [DataMember(Order = 26)]
        public bool UseTimestampPasteNaming { get; set; } = true;

        [DataMember(Order = 27, EmitDefaultValue = false)]
        public Dictionary<string, string>? CustomShortcuts { get; set; }

        internal const string DefaultNewTabLocationThisPc = "ThisPc";
        internal const string DefaultNewTabLocationDesktop = "Desktop";
        internal const string DefaultNewTabLocationDownloads = "Downloads";
        internal const string DefaultNewTabLocationCurrentFolder = "CurrentFolder";

        internal static string NormalizeDefaultNewTabLocation(string? location)
        {
            if (string.IsNullOrWhiteSpace(location))
                return DefaultNewTabLocationThisPc;

            string trimmed = location!.Trim();
            if (string.Equals(trimmed, DefaultNewTabLocationDesktop, StringComparison.OrdinalIgnoreCase))
                return DefaultNewTabLocationDesktop;
            if (string.Equals(trimmed, DefaultNewTabLocationDownloads, StringComparison.OrdinalIgnoreCase))
                return DefaultNewTabLocationDownloads;
            if (string.Equals(trimmed, DefaultNewTabLocationCurrentFolder, StringComparison.OrdinalIgnoreCase))
                return DefaultNewTabLocationCurrentFolder;
            return DefaultNewTabLocationThisPc;
        }

        internal static int NormalizeSearchInitialLimit(int limit) =>
            limit == 1000 ? 1000 : (limit == 2500 ? 2500 : 400);

        internal static Dictionary<string, string>? NormalizeCustomShortcuts(IDictionary<string, string>? shortcuts)
        {
            if (shortcuts == null || shortcuts.Count == 0)
                return null;

            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in shortcuts)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;
                normalized[kv.Key.Trim()] = (kv.Value ?? string.Empty).Trim();
            }

            return normalized.Count > 0 ? normalized : null;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            EnableWarmStandby = true;
            RecentFolders = new List<string>();
            PreviewPaneWidthDip = 340.0;
            RestorePreviousTabs = false;
            AutoCheckForUpdates = true;
            LastUpdateCheckUtc = null;
            SkippedUpdateVersion = null;
            ConservativeTakeoverMode = false;
            DefaultNewTabLocation = DefaultNewTabLocationThisPc;
            ReuseExistingFolderTab = true;
            EnableSearchCommandBarMorph = true;
            SearchInitialLimit = 400;
            PreviewMarkdownDefaultRaw = false;
            UseTimestampPasteNaming = true;
            CustomShortcuts = null;
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            Bookmarks ??= new List<BookmarkConfigItem>();
            OpenTabs ??= new List<SavedTabConfigItem>();
            RecentFolders ??= new List<string>();
            if (double.IsNaN(PreviewPaneWidthDip) ||
                double.IsInfinity(PreviewPaneWidthDip) ||
                PreviewPaneWidthDip < 220.0 ||
                PreviewPaneWidthDip > 1600.0)
            {
                PreviewPaneWidthDip = 340.0;
            }
            DefaultNewTabLocation = NormalizeDefaultNewTabLocation(DefaultNewTabLocation);
            SearchInitialLimit = NormalizeSearchInitialLimit(SearchInitialLimit);
            CustomShortcuts = NormalizeCustomShortcuts(CustomShortcuts);
        }
    }

    [DataContract]
    public sealed class BookmarkConfigItem : IExtensibleDataObject
    {
        public ExtensionDataObject? ExtensionData { get; set; }

        [DataMember(Order = 1)]
        public string Title { get; set; } = string.Empty;

        [DataMember(Order = 2)]
        public string TargetPath { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class SavedTabConfigItem : IExtensibleDataObject
    {
        public ExtensionDataObject? ExtensionData { get; set; }

        [DataMember(Order = 1)]
        public string CurrentPath { get; set; } = string.Empty;

        [DataMember(Order = 2)]
        public List<string> HistoryPaths { get; set; } = new List<string>();

        [DataMember(Order = 3)]
        public int HistoryIndex { get; set; }
    }

    public sealed class BookmarkItemViewModel : INotifyPropertyChanged
    {
        private string _title = string.Empty;
        private string _targetPath = string.Empty;
        private ImageSource? _icon;

        internal ExtensionDataObject? ExtensionData { get; set; }

        public string Title
        {
            get => _title;
            set
            {
                if (_title != value)
                {
                    _title = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ToolTipText));
                }
            }
        }

        public string TargetPath
        {
            get => _targetPath;
            set
            {
                if (_targetPath != value)
                {
                    _targetPath = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ToolTipText));
                }
            }
        }

        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (!ReferenceEquals(_icon, value))
                {
                    _icon = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ToolTipText => string.IsNullOrWhiteSpace(_targetPath)
            ? _title
            : $"{_title}\n{_targetPath}";

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
