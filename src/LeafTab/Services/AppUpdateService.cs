using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LeafTab.Shared;
using Microsoft.Win32;

namespace LeafTab.Services
{
    internal enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        Failed
    }

    internal sealed class AppReleaseInfo
    {
        public AppReleaseInfo(
            string version,
            string tagName,
            string title,
            string releaseNotes,
            string htmlUrl,
            DateTimeOffset? publishedAtUtc,
            string? installerName,
            string? installerDownloadUrl,
            long installerSizeBytes,
            string? expectedSha256,
            string? checksumDownloadUrl,
            string? checksumSignatureDownloadUrl = null)
        {
            Version = version;
            TagName = tagName;
            Title = title;
            ReleaseNotes = releaseNotes;
            HtmlUrl = htmlUrl;
            PublishedAtUtc = publishedAtUtc;
            InstallerName = installerName;
            InstallerDownloadUrl = installerDownloadUrl;
            InstallerSizeBytes = installerSizeBytes;
            ExpectedSha256 = expectedSha256;
            ChecksumDownloadUrl = checksumDownloadUrl;
            ChecksumSignatureDownloadUrl = checksumSignatureDownloadUrl;
        }

        public string Version { get; }
        public string TagName { get; }
        public string Title { get; }
        public string ReleaseNotes { get; }
        public string HtmlUrl { get; }
        public DateTimeOffset? PublishedAtUtc { get; }
        public string? InstallerName { get; }
        public string? InstallerDownloadUrl { get; }
        public long InstallerSizeBytes { get; }
        public string? ExpectedSha256 { get; }
        public string? ChecksumDownloadUrl { get; }
        public string? ChecksumSignatureDownloadUrl { get; }

        public bool HasInstaller => !string.IsNullOrWhiteSpace(InstallerDownloadUrl) && !string.IsNullOrWhiteSpace(InstallerName);
        public bool HasChecksumSource => !string.IsNullOrWhiteSpace(ExpectedSha256) || !string.IsNullOrWhiteSpace(ChecksumDownloadUrl);
        public bool CanAutoInstall => HasInstaller && HasChecksumSource;
    }

    internal sealed class UpdateCheckResult
    {
        public UpdateCheckResult(
            UpdateCheckStatus status,
            string currentVersion,
            AppReleaseInfo? release = null,
            string? errorMessage = null)
        {
            Status = status;
            CurrentVersion = currentVersion;
            Release = release;
            ErrorMessage = errorMessage;
        }

        public UpdateCheckStatus Status { get; }
        public string CurrentVersion { get; }
        public AppReleaseInfo? Release { get; }
        public string? ErrorMessage { get; }
    }

    internal readonly struct UpdateDownloadProgress
    {
        public UpdateDownloadProgress(long bytesReceived, long? totalBytes, bool isVerifying = false)
        {
            BytesReceived = bytesReceived;
            TotalBytes = totalBytes;
            IsVerifying = isVerifying;
        }

        public long BytesReceived { get; }
        public long? TotalBytes { get; }
        public bool IsVerifying { get; }

        public int? Percentage => TotalBytes.HasValue && TotalBytes.Value > 0
            ? (int)Math.Max(0L, Math.Min(100L, BytesReceived * 100L / TotalBytes.Value))
            : (int?)null;
    }

    internal sealed class VerifiedUpdatePackage
    {
        public VerifiedUpdatePackage(string version, string installerPath, string sha256)
        {
            Version = version;
            InstallerPath = installerPath;
            Sha256 = sha256;
        }

        public string Version { get; }
        public string InstallerPath { get; }
        public string Sha256 { get; }
    }

    internal sealed class UpdateLaunchResult
    {
        public UpdateLaunchResult(bool launched, bool isSilentInPlaceUpgrade, string? errorMessage = null)
        {
            Launched = launched;
            IsSilentInPlaceUpgrade = isSilentInPlaceUpgrade;
            ErrorMessage = errorMessage;
        }

        public bool Launched { get; }
        public bool IsSilentInPlaceUpgrade { get; }
        public string? ErrorMessage { get; }
    }

    internal sealed class UpdateVerificationException : Exception
    {
        public UpdateVerificationException(string message) : base(message)
        {
        }
    }

    internal interface IUpdatePreferencesStore
    {
        bool GetAutoCheckForUpdates();
        void SetAutoCheckForUpdates(bool enabled);
        DateTimeOffset? GetLastUpdateCheckUtc();
        void SetLastUpdateCheckUtc(DateTimeOffset utcNow);
        string? GetSkippedUpdateVersion();
        void SetSkippedUpdateVersion(string? version);
    }

    internal sealed class AppConfigUpdatePreferencesStore : IUpdatePreferencesStore
    {
        private readonly Func<AppConfigStore> _storeProvider;
        private readonly Func<Dispatcher?> _dispatcherProvider;

        public AppConfigUpdatePreferencesStore(
            Func<AppConfigStore>? storeProvider = null,
            Func<Dispatcher?>? dispatcherProvider = null)
        {
            _storeProvider = storeProvider ?? (() => AppConfigStore.Current);
            _dispatcherProvider = dispatcherProvider ?? (() => Application.Current?.Dispatcher);
        }

        public bool GetAutoCheckForUpdates() =>
            RunOnUiThread(() => _storeProvider().Settings.AutoCheckForUpdates, fallback: true);

        public void SetAutoCheckForUpdates(bool enabled) =>
            RunOnUiThread(() => _storeProvider().UpdateAutoCheckForUpdates(enabled));

        public DateTimeOffset? GetLastUpdateCheckUtc()
        {
            string? raw = RunOnUiThread(() => _storeProvider().Settings.LastUpdateCheckUtc, fallback: null);
            if (!string.IsNullOrWhiteSpace(raw) &&
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
            {
                return parsed;
            }
            return null;
        }

        public void SetLastUpdateCheckUtc(DateTimeOffset utcNow) =>
            RunOnUiThread(() => _storeProvider().UpdateLastUpdateCheckUtc(utcNow));

        public string? GetSkippedUpdateVersion() =>
            RunOnUiThread(() => _storeProvider().Settings.SkippedUpdateVersion, fallback: null);

        public void SetSkippedUpdateVersion(string? version) =>
            RunOnUiThread(() => _storeProvider().UpdateSkippedUpdateVersion(version));

        private T RunOnUiThread<T>(Func<T> action, T fallback)
        {
            try
            {
                Dispatcher? dispatcher = _dispatcherProvider();
                if (dispatcher == null || dispatcher.CheckAccess())
                    return action();
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return fallback;
                return dispatcher.Invoke(action);
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is InvalidOperationException)
            {
                return fallback;
            }
        }

        private void RunOnUiThread(Action action)
        {
            try
            {
                Dispatcher? dispatcher = _dispatcherProvider();
                if (dispatcher == null || dispatcher.CheckAccess())
                {
                    action();
                    return;
                }
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;
                dispatcher.Invoke(action);
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is InvalidOperationException)
            {
            }
        }
    }

    internal interface IAppUpdateService
    {
        event Action<bool>? AutoCheckEnabledChanged;
        string CurrentVersion { get; }
        string ReleasePageUrl { get; }
        bool AutoCheckEnabled { get; }
        bool ShouldCheckAutomatically(DateTimeOffset nowUtc);
        Task SetAutoCheckEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
        Task SetSkippedVersionAsync(string? version, CancellationToken cancellationToken = default);
        bool IsVersionSkipped(string version);
        Task<UpdateCheckResult> CheckForUpdatesAsync(bool isAutomatic = false, CancellationToken cancellationToken = default);
        Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(
            AppReleaseInfo release,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default);
        UpdateLaunchResult LaunchInstaller(VerifiedUpdatePackage package, bool relaunchAfterInstall);
        void CleanupStaleDownloads();
    }

    /// <summary>
    /// 检查 GitHub Releases 上的 LeafTab 正式版本，使用受信任 HTTPS 域名白名单与流式 SHA-256 校验下载安装包，
    /// 并在已注册安装目录副本上调用 LeafTab.Setup 执行保留用户选项的静默原地升级。
    /// </summary>
    internal sealed class GitHubAppUpdateService : IAppUpdateService, IDisposable
    {
        internal const string RepositoryOwnerAndName = "Fahaxiki123/LeafTab";
        internal const string LatestReleaseApiUrl = "https://api.github.com/repos/" + RepositoryOwnerAndName + "/releases/latest";
        internal const string ReleasesHomeUrl = "https://github.com/" + RepositoryOwnerAndName + "/releases";
        internal static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);

        private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeafTab";
        private const int MaximumRedirects = 5;
        private const long MaximumMetadataBytes = 2L * 1024 * 1024;
        private const long MaximumChecksumBytes = 8L * 1024;
        private const long MaximumSignatureBytes = 4L * 1024;
        private const long MaximumInstallerBytes = 256L * 1024 * 1024;

        private static readonly HashSet<string> AllowedDownloadHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "api.github.com",
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com"
        };

        static GitHubAppUpdateService()
        {
            EnsureModernTlsProtocols();
        }

        private readonly IUpdatePreferencesStore _preferencesStore;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly string _updatesRoot;
        private readonly Func<string?> _installedLocationProvider;
        private readonly Func<bool> _defaultExplorerStateProvider;
        private readonly Func<bool> _contextMenuStateProvider;
        private readonly Func<ProcessStartInfo, bool>? _processStarterOverride;
        private readonly string _currentBaseDirectory;
        private readonly Version _parsedCurrentVersion;
        private readonly byte[]? _releaseSigningPublicKeyBlob;

        public GitHubAppUpdateService(
            IUpdatePreferencesStore? preferencesStore = null,
            HttpMessageHandler? messageHandler = null,
            string? currentVersion = null,
            string? updatesRoot = null,
            Func<string?>? installedLocationProvider = null,
            string? currentBaseDirectory = null,
            Func<bool>? defaultExplorerStateProvider = null,
            Func<bool>? contextMenuStateProvider = null,
            Func<ProcessStartInfo, bool>? processStarterOverride = null,
            byte[]? releaseSigningPublicKeyBlob = null)
        {
            _preferencesStore = preferencesStore ?? new AppConfigUpdatePreferencesStore();
            CurrentVersion = NormalizeDisplayVersion(currentVersion ?? ReadAssemblyVersion());
            _parsedCurrentVersion = TryParseSemanticVersion(CurrentVersion, out Version parsed) ? parsed : new Version(0, 0, 0);
            _updatesRoot = Path.GetFullPath(updatesRoot ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LeafTab",
                "Updates"));
            _installedLocationProvider = installedLocationProvider ?? ReadInstalledLocationFromRegistry;
            _defaultExplorerStateProvider = defaultExplorerStateProvider ?? ShellIntegrationService.IsDefaultExplorerEnabled;
            _contextMenuStateProvider = contextMenuStateProvider ?? ShellIntegrationService.IsContextMenuEnabled;
            _processStarterOverride = processStarterOverride;
            _currentBaseDirectory = NormalizeDirectoryPath(currentBaseDirectory ?? AppDomain.CurrentDomain.BaseDirectory);
            _releaseSigningPublicKeyBlob = releaseSigningPublicKeyBlob != null && releaseSigningPublicKeyBlob.Length > 0
                ? (byte[])releaseSigningPublicKeyBlob.Clone()
                : null;

            if (messageHandler != null)
            {
                _httpClient = new HttpClient(messageHandler, disposeHandler: false);
                _ownsHttpClient = true;
            }
            else
            {
                var handler = new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    UseProxy = true
                };
                _httpClient = new HttpClient(handler, disposeHandler: true);
                _ownsHttpClient = true;
            }

            _httpClient.Timeout = TimeSpan.FromMinutes(15);
            _httpClient.DefaultRequestHeaders.UserAgent.Clear();
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LeafTab", CurrentVersion));
        }

        public event Action<bool>? AutoCheckEnabledChanged;

        public string CurrentVersion { get; }

        public string ReleasePageUrl => ReleasesHomeUrl;

        public bool AutoCheckEnabled => _preferencesStore.GetAutoCheckForUpdates();

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }

        public bool ShouldCheckAutomatically(DateTimeOffset nowUtc)
        {
            if (!AutoCheckEnabled)
                return false;

            DateTimeOffset? lastCheck = _preferencesStore.GetLastUpdateCheckUtc();
            return !lastCheck.HasValue || nowUtc - lastCheck.Value >= AutoCheckInterval;
        }

        public Task SetAutoCheckEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _preferencesStore.SetAutoCheckForUpdates(enabled);
            AutoCheckEnabledChanged?.Invoke(enabled);
            return Task.CompletedTask;
        }

        public Task SetSkippedVersionAsync(string? version, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? normalized = string.IsNullOrWhiteSpace(version) ? null : NormalizeDisplayVersion(version!);
            _preferencesStore.SetSkippedUpdateVersion(normalized);
            return Task.CompletedTask;
        }

        public bool IsVersionSkipped(string version)
        {
            string? skipped = _preferencesStore.GetSkippedUpdateVersion();
            return !string.IsNullOrWhiteSpace(skipped) &&
                   string.Equals(NormalizeDisplayVersion(skipped!), NormalizeDisplayVersion(version), StringComparison.OrdinalIgnoreCase);
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool isAutomatic = false, CancellationToken cancellationToken = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(isAutomatic ? 12 : 20));
            try
            {
                using HttpResponseMessage response = await SendGetFollowingTrustedRedirectsAsync(
                    new Uri(LatestReleaseApiUrl),
                    accept: "application/vnd.github+json",
                    includeGitHubApiVersion: true,
                    timeout.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    TryRecordCheckTimestamp();
                    return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, errorMessage: UpdateStrings.ErrorNoRelease);
                }

                if (response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429)
                {
                    UpdateCheckResult? fallback = await TryCheckViaWebReleaseRedirectAsync(timeout.Token).ConfigureAwait(false);
                    if (fallback != null)
                        return fallback;

                    return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: UpdateStrings.ErrorRateLimited);
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: UpdateStrings.ErrorNetwork);
                }

                string json = await ReadBoundedTextAsync(response.Content, MaximumMetadataBytes, timeout.Token).ConfigureAwait(false);
                AppReleaseInfo? release = ParseReleaseJson(json);
                if (release == null)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: UpdateStrings.ErrorInvalidMetadata);
                }

                TryRecordCheckTimestamp();
                if (TryParseSemanticVersion(release.Version, out Version remoteVersion) && remoteVersion > _parsedCurrentVersion)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, release);
                }

                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, release);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: UpdateStrings.ErrorNetwork);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UpdateVerificationException ex)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is SerializationException || ex is FormatException)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, errorMessage: UpdateStrings.ErrorNetwork);
            }
        }

        public async Task<VerifiedUpdatePackage> DownloadAndVerifyAsync(
            AppReleaseInfo release,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (release == null)
                throw new ArgumentNullException(nameof(release));
            if (!release.HasInstaller || !TryParseSemanticVersion(release.Version, out _))
                throw new UpdateVerificationException(UpdateStrings.StatusNoInstallerAsset);

            string? expectedHash = await ResolveExpectedSha256Async(release, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(expectedHash))
                throw new UpdateVerificationException(UpdateStrings.StatusNoChecksum);

            string safeFileName = SanitizeInstallerFileName(release.InstallerName!);
            string versionFolder = Path.Combine(_updatesRoot, release.Version);
            EnsureSafeDirectory(versionFolder);
            string finalPath = Path.Combine(versionFolder, safeFileName);
            string tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".download";

            // 仅在磁盘上已有文件的 PE 头与 SHA-256 重新校验均通过时复用缓存包
            if (File.Exists(finalPath) && !IsReparsePoint(finalPath))
            {
                progress?.Report(new UpdateDownloadProgress(release.InstallerSizeBytes, release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : (long?)null, isVerifying: true));
                if (HasValidPeHeader(finalPath))
                {
                    string existingHash = await ComputeFileSha256Async(finalPath, cancellationToken).ConfigureAwait(false);
                    if (HashesEqual(existingHash, expectedHash!))
                    {
                        return new VerifiedUpdatePackage(release.Version, finalPath, expectedHash!);
                    }
                }
                TryDeleteFile(finalPath);
            }

            if (!TryValidateTrustedDownloadUri(release.InstallerDownloadUrl, out Uri downloadUri))
                throw new UpdateVerificationException(UpdateStrings.ErrorUnsafeHost);

            try
            {
                using HttpResponseMessage response = await SendGetFollowingTrustedRedirectsAsync(
                    downloadUri,
                    accept: "application/octet-stream",
                    includeGitHubApiVersion: false,
                    cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);

                long? contentLength = response.Content.Headers.ContentLength
                    ?? (release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : (long?)null);
                if (contentLength.HasValue && contentLength.Value > MaximumInstallerBytes)
                    throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);

                string computedHash;
                long totalRead = 0;
                using (Stream source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    byte[] buffer = new byte[81920];
                    long reportIntervalTicks = Stopwatch.Frequency * 80 / 1000;
                    long lastReportTick = Stopwatch.GetTimestamp();
                    progress?.Report(new UpdateDownloadProgress(0, contentLength));

                    int read;
                    while ((read = await source.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > MaximumInstallerBytes)
                            throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);

                        hasher.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);

                        long nowTick = Stopwatch.GetTimestamp();
                        if (nowTick - lastReportTick >= reportIntervalTicks ||
                            (contentLength.HasValue && contentLength.Value > 0 && totalRead >= contentLength.Value))
                        {
                            lastReportTick = nowTick;
                            progress?.Report(new UpdateDownloadProgress(totalRead, contentLength));
                        }
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                    progress?.Report(new UpdateDownloadProgress(totalRead, contentLength, isVerifying: true));
                    computedHash = BytesToHexUpper(hasher.GetHashAndReset());
                }

                if (totalRead <= 0 ||
                    (release.InstallerSizeBytes > 0 && totalRead != release.InstallerSizeBytes) ||
                    !HashesEqual(computedHash, expectedHash!))
                {
                    TryDeleteFile(tempPath);
                    throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);
                }

                if (!HasValidPeHeader(tempPath))
                {
                    TryDeleteFile(tempPath);
                    throw new UpdateVerificationException(UpdateStrings.ErrorInvalidInstallerBinary);
                }

                ReplaceOrMoveFile(tempPath, finalPath);
                return new VerifiedUpdatePackage(release.Version, finalPath, expectedHash!);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (UpdateVerificationException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is UnauthorizedAccessException)
            {
                TryDeleteFile(tempPath);
                throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
            }
        }

        public UpdateLaunchResult LaunchInstaller(VerifiedUpdatePackage package, bool relaunchAfterInstall)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (!File.Exists(package.InstallerPath) || IsReparsePoint(package.InstallerPath))
                return new UpdateLaunchResult(false, false, UpdateStrings.ErrorDownloadFailed);

            bool isInstalled = IsCurrentProcessInstalledCopy();
            try
            {
                ProcessStartInfo startInfo;
                if (isInstalled)
                {
                    string targetDir = _installedLocationProvider() ?? _currentBaseDirectory;
                    bool keepDefaultExplorer = _defaultExplorerStateProvider();
                    bool keepContextMenu = _contextMenuStateProvider();
                    int currentPid = Process.GetCurrentProcess().Id;

                    startInfo = new ProcessStartInfo(package.InstallerPath)
                    {
                        Arguments = BuildSilentUpgradeArguments(
                            targetDir,
                            currentPid,
                            setDefaultExplorer: keepDefaultExplorer,
                            addContextMenu: keepContextMenu,
                            relaunchAfterInstall: relaunchAfterInstall),
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(package.InstallerPath) ?? _updatesRoot
                    };
                }
                else
                {
                    startInfo = new ProcessStartInfo(package.InstallerPath)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(package.InstallerPath) ?? _updatesRoot
                    };
                }

                bool started;
                if (_processStarterOverride != null)
                {
                    started = _processStarterOverride(startInfo);
                }
                else
                {
                    using Process? proc = Process.Start(startInfo);
                    started = proc != null;
                }

                if (!started)
                {
                    return new UpdateLaunchResult(
                        false,
                        isInstalled,
                        string.Format(CultureInfo.CurrentCulture, UpdateStrings.ErrorLaunchFailedFormat, "无法启动安装进程。"));
                }

                return new UpdateLaunchResult(true, isSilentInPlaceUpgrade: isInstalled);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                return new UpdateLaunchResult(
                    false,
                    isInstalled,
                    string.Format(CultureInfo.CurrentCulture, UpdateStrings.ErrorLaunchFailedFormat, ex.Message));
            }
        }

        public void CleanupStaleDownloads()
        {
            try
            {
                if (!Directory.Exists(_updatesRoot) || IsReparsePoint(_updatesRoot))
                    return;

                foreach (string directory in Directory.GetDirectories(_updatesRoot))
                {
                    if (IsReparsePoint(directory))
                        continue;

                    string folderName = Path.GetFileName(directory);
                    if (TryParseSemanticVersion(folderName, out Version folderVersion) && folderVersion <= _parsedCurrentVersion)
                    {
                        Directory.Delete(directory, recursive: true);
                        continue;
                    }

                    foreach (string partial in Directory.GetFiles(directory, "*.download"))
                    {
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(partial) > TimeSpan.FromHours(24))
                        {
                            TryDeleteFile(partial);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                DiagnosticLog.Write("update-cleanup-failed", ex);
            }
        }

        internal bool IsCurrentProcessInstalledCopy()
        {
            if (File.Exists(Path.Combine(_currentBaseDirectory, ".portable")))
                return false;

            string? installed = _installedLocationProvider();
            if (string.IsNullOrWhiteSpace(installed))
                return false;

            return string.Equals(
                NormalizeDirectoryPath(installed!),
                _currentBaseDirectory,
                StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildSilentUpgradeArguments(
            string installDir,
            int waitPid,
            bool setDefaultExplorer,
            bool addContextMenu,
            bool relaunchAfterInstall)
        {
            string normalizedDir = NormalizeDirectoryPath(installDir);
            string escapedDir = normalizedDir.EndsWith("\\", StringComparison.Ordinal)
                ? normalizedDir + "\\"
                : normalizedDir;

            var sb = new StringBuilder();
            sb.Append("--silent --dir \"").Append(escapedDir).Append('"');
            if (waitPid > 0)
            {
                sb.Append(" --wait-pid ").Append(waitPid.ToString(CultureInfo.InvariantCulture));
            }
            if (!setDefaultExplorer)
            {
                sb.Append(" --no-default");
            }
            if (!addContextMenu)
            {
                sb.Append(" --no-context-menu");
            }
            // 原地升级保留现有快捷方式状态，不强行重新创建用户可能已删除的桌面快捷方式
            sb.Append(" --no-shortcuts");
            sb.Append(relaunchAfterInstall ? " --launch" : " --no-launch");
            return sb.ToString();
        }

        internal static AppReleaseInfo? ParseReleaseJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            GitHubReleaseDto? dto;
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(GitHubReleaseDto));
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
                dto = serializer.ReadObject(ms) as GitHubReleaseDto;
            }
            catch (Exception ex) when (ex is SerializationException || ex is System.Xml.XmlException)
            {
                return null;
            }

            if (dto == null || dto.Draft || dto.Prerelease)
                return null;

            string? tagName = dto.TagName?.Trim();
            if (string.IsNullOrWhiteSpace(tagName) || IsPrereleaseTag(tagName!) || !TryParseSemanticVersion(tagName, out Version parsedVersion))
                return null;

            string normalizedVersion = FormatSemanticVersion(parsedVersion);
            string title = string.IsNullOrWhiteSpace(dto.Name)
                ? "LeafTab v" + normalizedVersion
                : dto.Name!.Trim();
            string notes = (dto.Body ?? string.Empty).Trim();
            string? htmlUrl = dto.HtmlUrl?.Trim();
            if (string.IsNullOrWhiteSpace(htmlUrl) || !TryValidateTrustedWebUrl(htmlUrl))
            {
                htmlUrl = ReleasesHomeUrl + "/tag/" + Uri.EscapeDataString(tagName!);
            }

            DateTimeOffset? publishedAt = null;
            if (!string.IsNullOrWhiteSpace(dto.PublishedAt) &&
                DateTimeOffset.TryParse(dto.PublishedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dt))
            {
                publishedAt = dt;
            }

            string? installerName = null;
            string? installerUrl = null;
            long installerSize = 0;
            string? digestSha256 = null;
            string? checksumUrl = null;
            string? checksumSignatureUrl = null;

            if (dto.Assets != null && dto.Assets.Length > 0)
            {
                string expectedVName = $"LeafTab-v{normalizedVersion}-Setup-x64.exe";
                string expectedPlainName = $"LeafTab-{normalizedVersion}-Setup-x64.exe";

                var validAssets = dto.Assets
                    .Where(a => a != null &&
                                !string.IsNullOrWhiteSpace(a.Name) &&
                                TryValidateTrustedDownloadUri(a.BrowserDownloadUrl, out _))
                    .Select(a => new ReleaseAssetCandidate(
                        a.Name!.Trim(),
                        a.BrowserDownloadUrl!.Trim(),
                        a.Size,
                        ParseSha256Digest(a.Digest)))
                    .ToArray();

                ReleaseAssetCandidate? chosen =
                    validAssets.FirstOrDefault(a => string.Equals(a.Name, expectedVName, StringComparison.OrdinalIgnoreCase)) ??
                    validAssets.FirstOrDefault(a => string.Equals(a.Name, expectedPlainName, StringComparison.OrdinalIgnoreCase)) ??
                    validAssets.FirstOrDefault(a => string.Equals(a.Name, "LeafTab-Setup-x64.exe", StringComparison.OrdinalIgnoreCase)) ??
                    validAssets.FirstOrDefault(a => string.Equals(a.Name, "LeafTab-Setup.exe", StringComparison.OrdinalIgnoreCase));

                if (chosen == null)
                {
                    var setupCandidates = validAssets
                        .Where(a => a.Name.EndsWith("-Setup-x64.exe", StringComparison.OrdinalIgnoreCase) ||
                                    a.Name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (setupCandidates.Length == 1)
                    {
                        chosen = setupCandidates[0];
                    }
                }

                if (chosen != null)
                {
                    installerName = chosen.Name;
                    installerUrl = chosen.DownloadUrl;
                    installerSize = chosen.Size;
                    digestSha256 = chosen.DigestSha256;

                    ReleaseAssetCandidate? companion =
                        validAssets.FirstOrDefault(a => string.Equals(a.Name, chosen.Name + ".sha256", StringComparison.OrdinalIgnoreCase)) ??
                        validAssets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
                    checksumUrl = companion?.DownloadUrl;

                    if (companion != null)
                    {
                        ReleaseAssetCandidate? signatureAsset =
                            validAssets.FirstOrDefault(a => string.Equals(a.Name, companion.Name + ".sig", StringComparison.OrdinalIgnoreCase)) ??
                            validAssets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt.sig", StringComparison.OrdinalIgnoreCase));
                        checksumSignatureUrl = signatureAsset?.DownloadUrl;
                    }
                }
            }

            return new AppReleaseInfo(
                normalizedVersion,
                tagName!,
                title,
                notes,
                htmlUrl!,
                publishedAt,
                installerName,
                installerUrl,
                installerSize,
                digestSha256,
                checksumUrl,
                checksumSignatureUrl);
        }

        internal static bool TryParseSemanticVersion(string? raw, out Version version)
        {
            version = new Version(0, 0, 0);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string text = raw!.Trim();
            if (text.Length > 0 && (text[0] == 'v' || text[0] == 'V'))
            {
                text = text.Substring(1);
            }

            int suffixIdx = text.IndexOfAny(new[] { '+', '-' });
            if (suffixIdx >= 0)
            {
                text = text.Substring(0, suffixIdx);
            }

            string[] parts = text.Split('.');
            if (parts.Length < 2 || parts.Length > 4)
                return false;

            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
            {
                return false;
            }

            int build = 0;
            if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out build))
                return false;

            version = new Version(major, minor, build);
            return true;
        }

        internal static bool IsPrereleaseTag(string tagName)
        {
            int dash = tagName.IndexOf('-');
            if (dash < 0)
                return false;
            int plus = tagName.IndexOf('+');
            return plus < 0 || dash < plus;
        }

        internal static string? ParseSha256ChecksumText(string text, string installerFileName)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string? bareFallback = null;
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToArray();

            foreach (string line in lines)
            {
                string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0 || !IsSha256Hex(tokens[0]))
                    continue;

                if (tokens.Length == 1 && lines.Length == 1)
                {
                    bareFallback = tokens[0].ToUpperInvariant();
                    continue;
                }

                if (tokens.Length >= 2)
                {
                    string candidateName = tokens[tokens.Length - 1].TrimStart('*');
                    if (string.Equals(Path.GetFileName(candidateName), installerFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        return tokens[0].ToUpperInvariant();
                    }
                }
            }

            return bareFallback;
        }

        internal static bool TryValidateTrustedDownloadUri(string? url, out Uri uri)
        {
            uri = null!;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri parsed))
                return false;

            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                parsed.Port != 443 ||
                !string.IsNullOrEmpty(parsed.UserInfo) ||
                !AllowedDownloadHosts.Contains(parsed.Host))
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        internal static bool TryValidateTrustedWebUrl(string? url) =>
            TryValidateTrustedDownloadUri(url, out Uri uri) &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);

        private async Task<UpdateCheckResult?> TryCheckViaWebReleaseRedirectAsync(CancellationToken cancellationToken)
        {
            try
            {
                var latestWebUri = new Uri(ReleasesHomeUrl + "/latest");
                using var request = new HttpRequestMessage(HttpMethod.Get, latestWebUri);
                request.Headers.Accept.ParseAdd("text/html");
                using HttpResponseMessage redirectResponse = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                int status = (int)redirectResponse.StatusCode;
                if ((status != 301 && status != 302 && status != 303 && status != 307 && status != 308) ||
                    redirectResponse.Headers.Location == null)
                {
                    return null;
                }

                Uri location = redirectResponse.Headers.Location;
                Uri targetUri = location.IsAbsoluteUri ? location : new Uri(latestWebUri, location);
                if (!TryValidateTrustedWebUrl(targetUri.AbsoluteUri))
                    return null;

                string expectedPrefix = "/" + RepositoryOwnerAndName + "/releases/tag/";
                string path = targetUri.AbsolutePath;
                if (!path.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                    return null;

                string tagName = Uri.UnescapeDataString(path.Substring(expectedPrefix.Length).Trim('/'));
                if (string.IsNullOrWhiteSpace(tagName) || IsPrereleaseTag(tagName) || !TryParseSemanticVersion(tagName, out Version remoteVersion))
                    return null;

                string normalizedVersion = FormatSemanticVersion(remoteVersion);
                string defaultInstallerName = $"LeafTab-v{normalizedVersion}-Setup-x64.exe";
                string downloadBase = $"{ReleasesHomeUrl}/download/{Uri.EscapeDataString(tagName)}/";

                string releaseNotes = string.Empty;
                try
                {
                    using HttpResponseMessage notesResponse = await SendGetFollowingTrustedRedirectsAsync(
                        new Uri(downloadBase + "RELEASE-NOTES.txt"),
                        accept: "text/plain, application/octet-stream",
                        includeGitHubApiVersion: false,
                        cancellationToken).ConfigureAwait(false);
                    if (notesResponse.IsSuccessStatusCode)
                    {
                        releaseNotes = (await ReadBoundedTextAsync(notesResponse.Content, 64 * 1024, cancellationToken)
                            .ConfigureAwait(false)).Trim();
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is UpdateVerificationException)
                {
                }

                var release = new AppReleaseInfo(
                    normalizedVersion,
                    tagName,
                    "LeafTab v" + normalizedVersion,
                    releaseNotes,
                    targetUri.AbsoluteUri,
                    null,
                    defaultInstallerName,
                    downloadBase + Uri.EscapeDataString(defaultInstallerName),
                    0,
                    null,
                    downloadBase + "SHA256SUMS.txt",
                    downloadBase + "SHA256SUMS.txt.sig");

                TryRecordCheckTimestamp();
                return remoteVersion > _parsedCurrentVersion
                    ? new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, release)
                    : new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, release);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is FormatException || ex is UpdateVerificationException || ex is OperationCanceledException)
            {
                return null;
            }
        }

        public static bool VerifyDetachedEcdsaSignature(byte[] payload, byte[] signature, byte[] publicKeyBlob)
        {
            if (payload == null || signature == null || signature.Length == 0 || publicKeyBlob == null || publicKeyBlob.Length == 0)
                return false;

            try
            {
                using CngKey key = ImportEcdsaPublicKey(publicKeyBlob);
                if (!Equals(key.AlgorithmGroup, CngAlgorithmGroup.ECDsa))
                    return false;

                using var ecdsa = new ECDsaCng(key);
                ecdsa.HashAlgorithm = CngAlgorithm.Sha256;
                return ecdsa.VerifyData(payload, signature);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is ArgumentException || ex is PlatformNotSupportedException)
            {
                return false;
            }
        }

        private static CngKey ImportEcdsaPublicKey(byte[] publicKeyBlob)
        {
            try
            {
                return CngKey.Import(publicKeyBlob, CngKeyBlobFormat.EccPublicBlob);
            }
            catch (CryptographicException)
            {
                return CngKey.Import(publicKeyBlob, CngKeyBlobFormat.GenericPublicBlob);
            }
        }

        private static bool VerifyDetachedEcdsaSignatureWithBase64Fallback(byte[] payload, byte[] rawSignatureBytes, byte[] publicKeyBlob)
        {
            if (VerifyDetachedEcdsaSignature(payload, rawSignatureBytes, publicKeyBlob))
                return true;

            try
            {
                string trimmed = Encoding.ASCII.GetString(rawSignatureBytes).Trim();
                if (trimmed.Length == 0)
                    return false;

                byte[] decoded = Convert.FromBase64String(trimmed);
                return decoded.Length > 0 && VerifyDetachedEcdsaSignature(payload, decoded, publicKeyBlob);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private async Task<string?> ResolveExpectedSha256Async(AppReleaseInfo release, CancellationToken cancellationToken)
        {
            string? digestHash = IsSha256Hex(release.ExpectedSha256) ? release.ExpectedSha256!.ToUpperInvariant() : null;
            string? companionHash = null;
            byte[]? companionBytes = null;

            if (!string.IsNullOrWhiteSpace(release.ChecksumDownloadUrl) &&
                TryValidateTrustedDownloadUri(release.ChecksumDownloadUrl, out Uri checksumUri))
            {
                using HttpResponseMessage response = await SendGetFollowingTrustedRedirectsAsync(
                    checksumUri,
                    accept: "text/plain, application/octet-stream",
                    includeGitHubApiVersion: false,
                    cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    companionBytes = await ReadBoundedBytesAsync(response.Content, MaximumChecksumBytes, cancellationToken).ConfigureAwait(false);
                    string text = Encoding.UTF8.GetString(companionBytes);
                    companionHash = ParseSha256ChecksumText(text, release.InstallerName!);
                }
            }

            if (_releaseSigningPublicKeyBlob != null)
            {
                if (companionBytes == null ||
                    string.IsNullOrWhiteSpace(companionHash) ||
                    string.IsNullOrWhiteSpace(release.ChecksumSignatureDownloadUrl) ||
                    !TryValidateTrustedDownloadUri(release.ChecksumSignatureDownloadUrl, out Uri sigUri))
                {
                    throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);
                }

                using HttpResponseMessage sigResponse = await SendGetFollowingTrustedRedirectsAsync(
                    sigUri,
                    accept: "application/octet-stream, text/plain",
                    includeGitHubApiVersion: false,
                    cancellationToken).ConfigureAwait(false);
                if (!sigResponse.IsSuccessStatusCode)
                    throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);

                byte[] sigBytes = await ReadBoundedBytesAsync(sigResponse.Content, MaximumSignatureBytes, cancellationToken).ConfigureAwait(false);
                if (!VerifyDetachedEcdsaSignatureWithBase64Fallback(companionBytes, sigBytes, _releaseSigningPublicKeyBlob))
                    throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);
            }

            if (digestHash != null && companionHash != null && !HashesEqual(digestHash, companionHash))
                throw new UpdateVerificationException(UpdateStrings.ErrorHashMismatch);

            return _releaseSigningPublicKeyBlob != null ? companionHash : (digestHash ?? companionHash);
        }

        private async Task<HttpResponseMessage> SendGetFollowingTrustedRedirectsAsync(
            Uri initialUri,
            string accept,
            bool includeGitHubApiVersion,
            CancellationToken cancellationToken)
        {
            Uri current = initialUri;
            for (int redirect = 0; redirect <= MaximumRedirects; redirect++)
            {
                if (!TryValidateTrustedDownloadUri(current.AbsoluteUri, out current))
                    throw new UpdateVerificationException(UpdateStrings.ErrorUnsafeHost);

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Accept.ParseAdd(accept);
                if (includeGitHubApiVersion && string.Equals(current.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                }

                HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                int code = (int)response.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    Uri? location = response.Headers.Location;
                    response.Dispose();
                    if (location == null)
                        throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                return response;
            }

            throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
        }

        private void TryRecordCheckTimestamp()
        {
            try
            {
                _preferencesStore.SetLastUpdateCheckUtc(DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                DiagnosticLog.Write("update-timestamp-save-failed", ex);
            }
        }

        private static async Task<string> ReadBoundedTextAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
        {
            byte[] bytes = await ReadBoundedBytesAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
                throw new UpdateVerificationException(UpdateStrings.ErrorInvalidMetadata);

            using Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new UpdateVerificationException(UpdateStrings.ErrorInvalidMetadata);
                memory.Write(buffer, 0, read);
            }

            return memory.ToArray();
        }

        private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }
            return BytesToHexUpper(hasher.GetHashAndReset());
        }

        private static bool HasValidPeHeader(string path)
        {
            try
            {
                byte[] header = new byte[2];
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return fs.Read(header, 0, 2) == 2 && header[0] == (byte)'M' && header[1] == (byte)'Z';
            }
            catch
            {
                return false;
            }
        }

        internal static bool HashesEqual(string leftHex, string rightHex)
        {
            if (!IsSha256Hex(leftHex) || !IsSha256Hex(rightHex))
                return false;

            byte[] left = HexToBytes(leftHex);
            byte[] right = HexToBytes(rightHex);
            if (left.Length != right.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < left.Length; i++)
            {
                diff |= left[i] ^ right[i];
            }
            return diff == 0;
        }

        private static string? ParseSha256Digest(string? digest)
        {
            if (string.IsNullOrWhiteSpace(digest))
                return null;

            const string prefix = "sha256:";
            if (!digest!.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            string hex = digest.Substring(prefix.Length).Trim();
            return IsSha256Hex(hex) ? hex.ToUpperInvariant() : null;
        }

        private static bool IsSha256Hex(string? value)
        {
            if (value == null || value.Length != 64)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                    return false;
            }
            return true;
        }

        private static string BytesToHexUpper(byte[] bytes) =>
            BitConverter.ToString(bytes).Replace("-", string.Empty).ToUpperInvariant();

        private static byte[] HexToBytes(string hex)
        {
            byte[] result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return result;
        }

        private static string SanitizeInstallerFileName(string name)
        {
            string fileName = Path.GetFileName(name.Trim());
            if (string.IsNullOrWhiteSpace(fileName) ||
                !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                throw new UpdateVerificationException(UpdateStrings.StatusNoInstallerAsset);
            }
            return fileName;
        }

        private static void EnsureSafeDirectory(string directory)
        {
            Directory.CreateDirectory(directory);
            for (string? current = Path.GetFullPath(directory); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (Directory.Exists(current) && IsReparsePoint(current!))
                    throw new UpdateVerificationException(UpdateStrings.ErrorDownloadFailed);
            }
        }

        private static bool IsReparsePoint(string path) =>
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static void ReplaceOrMoveFile(string tempPath, string finalPath)
        {
            if (File.Exists(finalPath))
            {
                try
                {
                    File.Replace(tempPath, finalPath, null, ignoreMetadataErrors: true);
                    return;
                }
                catch (IOException)
                {
                    File.Delete(finalPath);
                }
            }
            File.Move(tempPath, finalPath);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string? ReadInstalledLocationFromRegistry()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRegistrySubKey);
                return key?.GetValue("InstallLocation") as string;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        private static string ReadAssemblyVersion()
        {
            Assembly assembly = typeof(App).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3)
                ?? "0.0.0";
        }

        private static string NormalizeDisplayVersion(string raw) =>
            TryParseSemanticVersion(raw, out Version parsed)
                ? FormatSemanticVersion(parsed)
                : raw.Trim().TrimStart('v', 'V');

        private static string FormatSemanticVersion(Version version) =>
            $"{version.Major.ToString(CultureInfo.InvariantCulture)}.{version.Minor.ToString(CultureInfo.InvariantCulture)}.{Math.Max(0, version.Build).ToString(CultureInfo.InvariantCulture)}";

        private static string NormalizeDirectoryPath(string path)
        {
            string full = Path.GetFullPath(path.Trim());
            string? root = Path.GetPathRoot(full);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static void EnsureModernTlsProtocols()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                try
                {
                    // SecurityProtocolType.Tls13 = 12288 (0x3000) on Windows 11 / supported .NET 4.8 runtimes
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)0x3000;
                }
                catch
                {
                }
            }
            catch
            {
            }
        }

        private sealed class ReleaseAssetCandidate
        {
            public ReleaseAssetCandidate(string name, string downloadUrl, long size, string? digestSha256)
            {
                Name = name;
                DownloadUrl = downloadUrl;
                Size = size;
                DigestSha256 = digestSha256;
            }

            public string Name { get; }
            public string DownloadUrl { get; }
            public long Size { get; }
            public string? DigestSha256 { get; }
        }

        [DataContract]
        private sealed class GitHubReleaseDto
        {
            [DataMember(Name = "draft")]
            public bool Draft { get; set; }

            [DataMember(Name = "prerelease")]
            public bool Prerelease { get; set; }

            [DataMember(Name = "tag_name")]
            public string? TagName { get; set; }

            [DataMember(Name = "name")]
            public string? Name { get; set; }

            [DataMember(Name = "body")]
            public string? Body { get; set; }

            [DataMember(Name = "html_url")]
            public string? HtmlUrl { get; set; }

            [DataMember(Name = "published_at")]
            public string? PublishedAt { get; set; }

            [DataMember(Name = "assets")]
            public GitHubReleaseAssetDto[]? Assets { get; set; }
        }

        [DataContract]
        private sealed class GitHubReleaseAssetDto
        {
            [DataMember(Name = "name")]
            public string? Name { get; set; }

            [DataMember(Name = "browser_download_url")]
            public string? BrowserDownloadUrl { get; set; }

            [DataMember(Name = "size")]
            public long Size { get; set; }

            [DataMember(Name = "digest")]
            public string? Digest { get; set; }
        }
    }
}
