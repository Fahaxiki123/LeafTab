using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using LeafTab.Services;
using LeafTab.Shared;

namespace LeafTab.ViewModels
{
    internal sealed class UpdateDialogViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly IAppUpdateService _updateService;
        private readonly Action? _beforeLaunchInstaller;
        private readonly Func<Task>? _requestShutdownAsync;
        private readonly bool _relaunchAfterInstall;
        private CancellationTokenSource? _activeOperationCts;
        private AppReleaseInfo? _release;
        private VerifiedUpdatePackage? _verifiedPackage;
        private string _statusText = UpdateStrings.StatusChecking;
        private bool _isError;
        private bool _isSuccess;
        private bool _isChecking;
        private bool _isDownloading;
        private bool _isProgressIndeterminate;
        private double _downloadProgressPercent;
        private bool _hasUpdateAvailable;
        private bool _autoCheckForUpdates;
        private bool _disposed;

        public UpdateDialogViewModel(
            IAppUpdateService updateService,
            AppReleaseInfo? initialRelease = null,
            Action? beforeLaunchInstaller = null,
            Func<Task>? requestShutdownAsync = null,
            bool relaunchAfterInstall = true)
        {
            _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
            _beforeLaunchInstaller = beforeLaunchInstaller;
            _requestShutdownAsync = requestShutdownAsync;
            _relaunchAfterInstall = relaunchAfterInstall;
            _autoCheckForUpdates = updateService.AutoCheckEnabled;

            CurrentVersionText = string.Format(
                CultureInfo.CurrentCulture,
                UpdateStrings.CurrentVersionFormat,
                updateService.CurrentVersion);

            CheckCommand = new AsyncActionCommand(CheckAsync, () => CanRecheck);
            PrimaryActionCommand = new AsyncActionCommand(ExecutePrimaryActionAsync, () => IsDownloading || CanDownloadAndInstall);
            SkipVersionCommand = new AsyncActionCommand(SkipCurrentVersionAsync, () => CanSkipVersion);
            OpenReleasePageCommand = new SyncActionCommand(OpenReleasePage);

            if (initialRelease != null)
            {
                ApplyCheckResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, updateService.CurrentVersion, initialRelease));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public event Action<string>? VersionSkipped;

        public event Action<AppReleaseInfo?>? UpdateStateChanged;

        public AsyncActionCommand CheckCommand { get; }

        public AsyncActionCommand PrimaryActionCommand { get; }

        public AsyncActionCommand SkipVersionCommand { get; }

        public SyncActionCommand OpenReleasePageCommand { get; }

        public string CurrentVersionText { get; }

        public AppReleaseInfo? Release
        {
            get => _release;
            private set
            {
                if (SetProperty(ref _release, value))
                {
                    OnPropertyChanged(nameof(HasReleaseInfo));
                    OnPropertyChanged(nameof(LatestVersionText));
                    OnPropertyChanged(nameof(HasLatestVersion));
                    OnPropertyChanged(nameof(PublishedAtText));
                    OnPropertyChanged(nameof(HasPublishedAt));
                    OnPropertyChanged(nameof(InstallerSizeText));
                    OnPropertyChanged(nameof(HasInstallerSize));
                    OnPropertyChanged(nameof(ReleaseNotesText));
                    OnPropertyChanged(nameof(ReleasePageUrl));
                    NotifyActionStates();
                }
            }
        }

        public bool HasReleaseInfo => _release != null;

        public string LatestVersionText => _release != null
            ? string.Format(CultureInfo.CurrentCulture, UpdateStrings.LatestVersionFormat, _release.Version)
            : string.Empty;

        public bool HasLatestVersion => _release != null;

        public string PublishedAtText => _release?.PublishedAtUtc is DateTimeOffset published
            ? string.Format(
                CultureInfo.CurrentCulture,
                UpdateStrings.PublishedAtFormat,
                published.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
            : string.Empty;

        public bool HasPublishedAt => _release?.PublishedAtUtc != null;

        public string InstallerSizeText => _release != null && _release.InstallerSizeBytes > 0
            ? string.Format(CultureInfo.CurrentCulture, UpdateStrings.InstallerSizeFormat, FormatBytes(_release.InstallerSizeBytes))
            : string.Empty;

        public bool HasInstallerSize => _release != null && _release.InstallerSizeBytes > 0;

        public string ReleaseNotesText => string.IsNullOrWhiteSpace(_release?.ReleaseNotes)
            ? UpdateStrings.ReleaseNotesEmpty
            : _release!.ReleaseNotes;

        public string ReleasePageUrl => _release?.HtmlUrl ?? _updateService.ReleasePageUrl;

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public bool IsError
        {
            get => _isError;
            private set => SetProperty(ref _isError, value);
        }

        public bool IsSuccess
        {
            get => _isSuccess;
            private set => SetProperty(ref _isSuccess, value);
        }

        public bool IsChecking
        {
            get => _isChecking;
            private set
            {
                if (SetProperty(ref _isChecking, value))
                {
                    OnPropertyChanged(nameof(ShowProgressBar));
                    NotifyActionStates();
                }
            }
        }

        public bool IsDownloading
        {
            get => _isDownloading;
            private set
            {
                if (SetProperty(ref _isDownloading, value))
                {
                    OnPropertyChanged(nameof(ShowProgressBar));
                    NotifyActionStates();
                }
            }
        }

        public bool ShowProgressBar => IsChecking || IsDownloading;

        public bool IsProgressIndeterminate
        {
            get => _isProgressIndeterminate;
            private set => SetProperty(ref _isProgressIndeterminate, value);
        }

        public double DownloadProgressPercent
        {
            get => _downloadProgressPercent;
            private set => SetProperty(ref _downloadProgressPercent, value);
        }

        public bool HasUpdateAvailable
        {
            get => _hasUpdateAvailable;
            private set
            {
                if (SetProperty(ref _hasUpdateAvailable, value))
                {
                    NotifyActionStates();
                }
            }
        }

        public bool CanDownloadAndInstall =>
            HasUpdateAvailable && _release != null && _release.CanAutoInstall && !IsChecking && !IsDownloading;

        public bool CanSkipVersion => HasUpdateAvailable && _release != null && !IsChecking && !IsDownloading;

        public bool CanRecheck => !IsChecking && !IsDownloading;

        public string PrimaryActionText =>
            IsDownloading
                ? UpdateStrings.CancelDownload
                : _verifiedPackage != null && string.Equals(_verifiedPackage.Version, _release?.Version, StringComparison.OrdinalIgnoreCase)
                    ? UpdateStrings.InstallDownloaded
                    : UpdateStrings.DownloadAndUpdate;

        public bool AutoCheckForUpdates
        {
            get => _autoCheckForUpdates;
            set
            {
                if (SetProperty(ref _autoCheckForUpdates, value))
                {
                    _ = PersistAutoCheckAsync(value);
                }
            }
        }

        public Task InitializeAsync() => _release == null ? CheckAsync() : Task.CompletedTask;

        public void CancelActiveOperation()
        {
            try
            {
                _activeOperationCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            CancelActiveOperation();
            _activeOperationCts?.Dispose();
            _activeOperationCts = null;
        }

        private async Task CheckAsync()
        {
            if (_disposed || IsChecking || IsDownloading)
                return;

            ReplaceOperationCts();
            CancellationToken token = _activeOperationCts!.Token;
            IsChecking = true;
            IsProgressIndeterminate = true;
            IsError = false;
            IsSuccess = false;
            StatusText = UpdateStrings.StatusChecking;

            try
            {
                UpdateCheckResult result = await _updateService.CheckForUpdatesAsync(isAutomatic: false, token);
                if (!_disposed)
                {
                    ApplyCheckResult(result);
                }
            }
            catch (OperationCanceledException)
            {
                if (!_disposed)
                {
                    IsError = false;
                    StatusText = UpdateStrings.StatusCanceled;
                }
            }
            finally
            {
                if (!_disposed)
                {
                    IsChecking = false;
                    IsProgressIndeterminate = false;
                }
            }
        }

        private void ApplyCheckResult(UpdateCheckResult result)
        {
            Release = result.Release;
            if (_verifiedPackage != null &&
                !string.Equals(_verifiedPackage.Version, result.Release?.Version, StringComparison.OrdinalIgnoreCase))
            {
                _verifiedPackage = null;
            }

            if (result.Status == UpdateCheckStatus.Failed)
            {
                HasUpdateAvailable = false;
                IsError = true;
                IsSuccess = false;
                StatusText = result.ErrorMessage ?? UpdateStrings.ErrorNetwork;
                return;
            }

            if (result.Status == UpdateCheckStatus.UpToDate)
            {
                HasUpdateAvailable = false;
                IsError = false;
                IsSuccess = true;
                StatusText = result.ErrorMessage ?? UpdateStrings.StatusUpToDate;
                UpdateStateChanged?.Invoke(null);
                return;
            }

            HasUpdateAvailable = true;
            IsError = false;
            IsSuccess = false;
            AppReleaseInfo release = result.Release!;
            if (!release.HasInstaller)
            {
                StatusText = UpdateStrings.StatusNoInstallerAsset;
            }
            else if (!release.HasChecksumSource)
            {
                StatusText = UpdateStrings.StatusNoChecksum;
            }
            else
            {
                StatusText = string.Format(CultureInfo.CurrentCulture, UpdateStrings.StatusUpdateAvailableFormat, release.Version);
            }

            UpdateStateChanged?.Invoke(release);
            NotifyActionStates();
        }

        private async Task ExecutePrimaryActionAsync()
        {
            if (IsDownloading)
            {
                CancelActiveOperation();
                return;
            }

            if (_disposed || _release == null || !_release.CanAutoInstall)
                return;

            AppReleaseInfo release = _release;
            VerifiedUpdatePackage? package = _verifiedPackage != null &&
                string.Equals(_verifiedPackage.Version, release.Version, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(_verifiedPackage.InstallerPath)
                ? _verifiedPackage
                : null;

            if (package == null)
            {
                ReplaceOperationCts();
                CancellationToken token = _activeOperationCts!.Token;
                IsDownloading = true;
                IsError = false;
                IsSuccess = false;
                DownloadProgressPercent = 0;
                IsProgressIndeterminate = release.InstallerSizeBytes <= 0;
                StatusText = string.Format(CultureInfo.CurrentCulture, UpdateStrings.StatusDownloadingUnknownFormat, FormatBytes(0));

                var progress = new Progress<UpdateDownloadProgress>(ReportDownloadProgress);
                try
                {
                    package = await _updateService.DownloadAndVerifyAsync(release, progress, token);
                    _verifiedPackage = package;
                }
                catch (OperationCanceledException)
                {
                    if (!_disposed)
                    {
                        IsError = false;
                        StatusText = UpdateStrings.StatusCanceled;
                    }
                    return;
                }
                catch (UpdateVerificationException ex)
                {
                    if (!_disposed)
                    {
                        IsError = true;
                        StatusText = ex.Message;
                    }
                    return;
                }
                finally
                {
                    if (!_disposed)
                    {
                        IsDownloading = false;
                        IsProgressIndeterminate = false;
                        NotifyActionStates();
                    }
                }
            }

            if (_disposed)
                return;

            try
            {
                _beforeLaunchInstaller?.Invoke();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("update-prelaunch-flush-failed", ex);
            }

            StatusText = UpdateStrings.StatusLaunchingInstaller;
            UpdateLaunchResult launch = _updateService.LaunchInstaller(package, _relaunchAfterInstall);
            if (!launch.Launched)
            {
                IsError = true;
                IsSuccess = false;
                StatusText = launch.ErrorMessage ?? UpdateStrings.ErrorDownloadFailed;
                return;
            }

            if (launch.IsSilentInPlaceUpgrade)
            {
                IsError = false;
                IsSuccess = true;
                StatusText = UpdateStrings.StatusLaunchingInstaller;
                if (_requestShutdownAsync != null)
                {
                    await _requestShutdownAsync();
                }
            }
            else
            {
                IsError = false;
                IsSuccess = true;
                StatusText = UpdateStrings.StatusInteractiveInstaller;
            }
        }

        private void ReportDownloadProgress(UpdateDownloadProgress report)
        {
            if (_disposed || !IsDownloading)
                return;

            if (report.IsVerifying)
            {
                IsProgressIndeterminate = true;
                StatusText = UpdateStrings.StatusVerifying;
                return;
            }

            if (report.Percentage.HasValue && report.TotalBytes.HasValue)
            {
                IsProgressIndeterminate = false;
                DownloadProgressPercent = report.Percentage.Value;
                StatusText = string.Format(
                    CultureInfo.CurrentCulture,
                    UpdateStrings.StatusDownloadingFormat,
                    FormatBytes(report.BytesReceived),
                    FormatBytes(report.TotalBytes.Value),
                    report.Percentage.Value);
            }
            else
            {
                IsProgressIndeterminate = true;
                StatusText = string.Format(
                    CultureInfo.CurrentCulture,
                    UpdateStrings.StatusDownloadingUnknownFormat,
                    FormatBytes(report.BytesReceived));
            }
        }

        private async Task SkipCurrentVersionAsync()
        {
            if (_release == null)
                return;

            AppReleaseInfo release = _release;
            try
            {
                await _updateService.SetSkippedVersionAsync(release.Version);
                IsError = false;
                IsSuccess = true;
                StatusText = string.Format(CultureInfo.CurrentCulture, UpdateStrings.StatusSkippedFormat, release.Version);
                VersionSkipped?.Invoke(release.Version);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                IsError = true;
                StatusText = ex.Message;
            }
        }

        private void OpenReleasePage()
        {
            string url = ReleasePageUrl;
            if (!GitHubAppUpdateService.TryValidateTrustedWebUrl(url))
                return;

            try
            {
                using Process? proc = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
            {
                IsError = true;
                StatusText = ex.Message;
            }
        }

        private async Task PersistAutoCheckAsync(bool enabled)
        {
            try
            {
                await _updateService.SetAutoCheckEnabledAsync(enabled);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                DiagnosticLog.Write("update-autocheck-save-failed", ex);
            }
        }

        private void ReplaceOperationCts()
        {
            CancelActiveOperation();
            _activeOperationCts?.Dispose();
            _activeOperationCts = new CancellationTokenSource();
        }

        private void NotifyActionStates()
        {
            OnPropertyChanged(nameof(CanDownloadAndInstall));
            OnPropertyChanged(nameof(CanSkipVersion));
            OnPropertyChanged(nameof(CanRecheck));
            OnPropertyChanged(nameof(PrimaryActionText));
            CheckCommand.NotifyCanExecuteChanged();
            PrimaryActionCommand.NotifyCanExecuteChanged();
            SkipVersionCommand.NotifyCanExecuteChanged();
        }

        private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
            if (bytes < 1024 * 1024)
                return $"{(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB";
            return $"{(bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture)} MB";
        }
    }

    internal sealed class AsyncActionCommand : ICommand
    {
        private readonly Func<Task> _executeAsync;
        private readonly Func<bool>? _canExecute;

        public AsyncActionCommand(Func<Task> executeAsync, Func<bool>? canExecute = null)
        {
            _executeAsync = executeAsync;
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

        public void Execute(object? parameter) => _ = ExecuteAsync();

        public Task ExecuteAsync() => CanExecute(null) ? _executeAsync() : Task.CompletedTask;

        public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    internal sealed class SyncActionCommand : ICommand
    {
        private readonly Action _execute;
        private readonly Func<bool>? _canExecute;

        public SyncActionCommand(Action execute, Func<bool>? canExecute = null)
        {
            _execute = execute;
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

        public void Execute(object? parameter)
        {
            if (CanExecute(null))
                _execute();
        }

        public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
