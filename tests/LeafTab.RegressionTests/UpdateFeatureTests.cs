using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Setup;
using LeafTab.ViewModels;
using LeafTab.Views;

namespace LeafTab.RegressionTests
{
    internal static partial class Program
    {
        private sealed class InMemoryUpdatePreferencesStore : IUpdatePreferencesStore
        {
            public bool AutoCheck { get; set; } = true;
            public DateTimeOffset? LastCheckUtc { get; set; }
            public string? SkippedVersion { get; set; }

            public bool GetAutoCheckForUpdates() => AutoCheck;
            public void SetAutoCheckForUpdates(bool enabled) => AutoCheck = enabled;
            public DateTimeOffset? GetLastUpdateCheckUtc() => LastCheckUtc;
            public void SetLastUpdateCheckUtc(DateTimeOffset utcNow) => LastCheckUtc = utcNow;
            public string? GetSkippedUpdateVersion() => SkippedVersion;
            public void SetSkippedUpdateVersion(string? version) => SkippedVersion = version;
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public List<Uri> RequestedUris { get; } = new List<Uri>();

            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequestedUris.Add(request.RequestUri);
                return Task.FromResult(_responder(request));
            }
        }

        private static string ComputeSha256HexUpper(byte[] data)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", string.Empty).ToUpperInvariant();
        }

        private static void RunUpdateFeatureTests()
        {
            Test("Update JSON parser picks LeafTab x64 installer, checksums, and rejects draft/prerelease/untrusted hosts", () =>
            {
                string validSha = new string('a', 64);
                string json = @"{
                    ""draft"": false,
                    ""prerelease"": false,
                    ""tag_name"": ""v0.10.0"",
                    ""name"": ""LeafTab v0.10.0"",
                    ""body"": ""- 新增功能 A\n- 修复问题 B"",
                    ""html_url"": ""https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.10.0"",
                    ""published_at"": ""2026-12-10T08:30:00Z"",
                    ""assets"": [
                        {
                            ""name"": ""LeafTab-v0.10.0-Setup-x64.exe"",
                            ""browser_download_url"": ""https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.0/LeafTab-v0.10.0-Setup-x64.exe"",
                            ""size"": 540000,
                            ""digest"": ""sha256:" + validSha + @"""
                        },
                        {
                            ""name"": ""SHA256SUMS.txt"",
                            ""browser_download_url"": ""https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.0/SHA256SUMS.txt"",
                            ""size"": 95
                        }
                    ]
                }";

                AppReleaseInfo? parsed = GitHubAppUpdateService.ParseReleaseJson(json);
                Check(parsed != null);
                Check(parsed!.Version == "0.10.0");
                Check(parsed.TagName == "v0.10.0");
                Check(parsed.InstallerName == "LeafTab-v0.10.0-Setup-x64.exe");
                Check(parsed.InstallerSizeBytes == 540000);
                Check(parsed.ExpectedSha256 == validSha.ToUpperInvariant());
                Check(parsed.ChecksumDownloadUrl!.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal));
                Check(parsed.CanAutoInstall);
                Check(parsed.PublishedAtUtc.HasValue);

                // Draft and prerelease must be rejected
                Check(GitHubAppUpdateService.ParseReleaseJson(json.Replace("\"draft\": false", "\"draft\": true")) == null);
                Check(GitHubAppUpdateService.ParseReleaseJson(json.Replace("\"prerelease\": false", "\"prerelease\": true")) == null);
                Check(GitHubAppUpdateService.ParseReleaseJson(json.Replace("\"v0.10.0\"", "\"v0.10.0-beta.1\"")) == null);

                // Untrusted host must be filtered out
                Check(!GitHubAppUpdateService.TryValidateTrustedDownloadUri("http://github.com/Fahaxiki123/LeafTab", out _));
                Check(!GitHubAppUpdateService.TryValidateTrustedDownloadUri("https://evil.example/LeafTab-v0.10.0-Setup-x64.exe", out _));
                Check(!GitHubAppUpdateService.TryValidateTrustedDownloadUri("https://user:pass@github.com/Fahaxiki123/LeafTab", out _));
                Check(GitHubAppUpdateService.TryValidateTrustedDownloadUri("https://release-assets.githubusercontent.com/file.exe", out _));
            });

            Test("Update service handles 403/429 rate-limit fallback via GitHub web redirect and blocks untrusted redirects", () =>
            {
                var prefs = new InMemoryUpdatePreferencesStore();
                using var fallbackHandler = new StubHttpMessageHandler(req =>
                {
                    if (req.RequestUri.Host == "api.github.com")
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);
                    }
                    if (req.RequestUri.AbsoluteUri == "https://github.com/Fahaxiki123/LeafTab/releases/latest")
                    {
                        var redir = new HttpResponseMessage(HttpStatusCode.Found);
                        redir.Headers.Location = new Uri("https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.10.1");
                        return redir;
                    }
                    if (req.RequestUri.AbsoluteUri == "https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.1/RELEASE-NOTES.txt")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("- 限流回退更新说明", Encoding.UTF8, "text/plain")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                using var svc = new GitHubAppUpdateService(prefs, fallbackHandler, currentVersion: "0.9.0", updatesRoot: MakeDirectory("upd-fallback"));
                UpdateCheckResult res = svc.CheckForUpdatesAsync(isAutomatic: false).GetAwaiter().GetResult();
                Check(res.Status == UpdateCheckStatus.UpdateAvailable, $"Expected UpdateAvailable, got {res.Status} ({res.ErrorMessage})");
                Check(res.Release != null && res.Release.Version == "0.10.1");
                Check(res.Release!.ReleaseNotes.Contains("限流回退更新说明"));
                Check(res.Release!.InstallerName == "LeafTab-v0.10.1-Setup-x64.exe");
                Check(res.Release.ChecksumDownloadUrl == "https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.1/SHA256SUMS.txt");
                Check(res.Release.CanAutoInstall);
                Check(prefs.LastCheckUtc.HasValue);

                // Untrusted redirect during API request must fail with unsafe host error
                using var evilHandler = new StubHttpMessageHandler(_ =>
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri("https://attacker.invalid/releases/latest");
                    return redir;
                });
                using var evilSvc = new GitHubAppUpdateService(new InMemoryUpdatePreferencesStore(), evilHandler, currentVersion: "0.9.0", updatesRoot: MakeDirectory("upd-evil"));
                UpdateCheckResult evilRes = evilSvc.CheckForUpdatesAsync().GetAwaiter().GetResult();
                Check(evilRes.Status == UpdateCheckStatus.Failed && evilRes.ErrorMessage == UpdateStrings.ErrorUnsafeHost);
            });

            Test("Update download verifies streaming SHA-256, PE header, cache reuse, mismatch rejection, and stale cleanup", () =>
            {
                byte[] validPeBytes = Encoding.ASCII.GetBytes("MZ_VALID_LEAFTAB_SETUP_PAYLOAD_V0100_" + new string('X', 2048));
                string validHash = ComputeSha256HexUpper(validPeBytes);
                string checksumFileText = $"{validHash.ToLowerInvariant()}  LeafTab-v0.10.0-Setup-x64.exe\n";
                int installerDownloads = 0;

                using var handler = new StubHttpMessageHandler(req =>
                {
                    string uri = req.RequestUri.AbsoluteUri;
                    if (uri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(checksumFileText, Encoding.UTF8, "text/plain")
                        };
                    }
                    if (uri.EndsWith("LeafTab-v0.10.0-Setup-x64.exe", StringComparison.Ordinal))
                    {
                        installerDownloads++;
                        var resp = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(validPeBytes)
                        };
                        resp.Content.Headers.ContentLength = validPeBytes.Length;
                        return resp;
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                string updatesDir = MakeDirectory("upd-download");
                using var svc = new GitHubAppUpdateService(new InMemoryUpdatePreferencesStore(), handler, currentVersion: "0.9.0", updatesRoot: updatesDir);
                var release = new AppReleaseInfo(
                    version: "0.10.0",
                    tagName: "v0.10.0",
                    title: "LeafTab v0.10.0",
                    releaseNotes: "Release notes",
                    htmlUrl: "https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.10.0",
                    publishedAtUtc: DateTimeOffset.UtcNow,
                    installerName: "LeafTab-v0.10.0-Setup-x64.exe",
                    installerDownloadUrl: "https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.0/LeafTab-v0.10.0-Setup-x64.exe",
                    installerSizeBytes: validPeBytes.Length,
                    expectedSha256: validHash,
                    checksumDownloadUrl: "https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.0/SHA256SUMS.txt");

                VerifiedUpdatePackage pkg1 = svc.DownloadAndVerifyAsync(release).GetAwaiter().GetResult();
                Check(File.Exists(pkg1.InstallerPath));
                Check(pkg1.Sha256 == validHash);
                Check(installerDownloads == 1);

                // Second call must reuse verified cached file without re-downloading
                VerifiedUpdatePackage pkg2 = svc.DownloadAndVerifyAsync(release).GetAwaiter().GetResult();
                Check(pkg2.InstallerPath == pkg1.InstallerPath);
                Check(installerDownloads == 1, $"Expected cached reuse, got {installerDownloads} downloads.");

                // Digest vs SHA256SUMS disagreement must throw
                var disagreeRelease = new AppReleaseInfo(
                    release.Version, release.TagName, release.Title, release.ReleaseNotes, release.HtmlUrl, release.PublishedAtUtc,
                    release.InstallerName, release.InstallerDownloadUrl, release.InstallerSizeBytes,
                    expectedSha256: new string('F', 64),
                    checksumDownloadUrl: release.ChecksumDownloadUrl);
                bool threwMismatch = false;
                try { svc.DownloadAndVerifyAsync(disagreeRelease).GetAwaiter().GetResult(); }
                catch (UpdateVerificationException ex) { threwMismatch = ex.Message == UpdateStrings.ErrorHashMismatch; }
                Check(threwMismatch, "Expected hash mismatch exception when digest disagrees with SHA256SUMS.txt.");

                // Non-PE payload must be rejected even if SHA-256 matches
                byte[] nonPeBytes = Encoding.ASCII.GetBytes("NOT_A_PE_BINARY_PAYLOAD");
                string nonPeHash = ComputeSha256HexUpper(nonPeBytes);
                using var nonPeHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(nonPeBytes) });
                using var nonPeSvc = new GitHubAppUpdateService(new InMemoryUpdatePreferencesStore(), nonPeHandler, currentVersion: "0.9.0", updatesRoot: MakeDirectory("upd-nonpe"));
                var nonPeRelease = new AppReleaseInfo(
                    "0.10.1", "v0.10.1", "LeafTab v0.10.1", "", "https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.10.1", null,
                    "LeafTab-v0.10.1-Setup-x64.exe",
                    "https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.1/LeafTab-v0.10.1-Setup-x64.exe",
                    nonPeBytes.Length, nonPeHash, null);
                bool threwInvalidPe = false;
                try { nonPeSvc.DownloadAndVerifyAsync(nonPeRelease).GetAwaiter().GetResult(); }
                catch (UpdateVerificationException ex) { threwInvalidPe = ex.Message == UpdateStrings.ErrorInvalidInstallerBinary; }
                Check(threwInvalidPe, "Expected non-PE binary to be rejected.");

                // Stale downloads cleanup deletes <= currentVersion and keeps > currentVersion
                string oldDir = Path.Combine(updatesDir, "0.9.0");
                Directory.CreateDirectory(oldDir);
                File.WriteAllBytes(Path.Combine(oldDir, "LeafTab-v0.9.0-Setup-x64.exe"), validPeBytes);
                svc.CleanupStaleDownloads();
                Check(!Directory.Exists(oldDir), "Stale download directory <= current version was not deleted.");
                Check(File.Exists(pkg1.InstallerPath), "Newer version download directory was unexpectedly deleted.");
            });

            Test("Auto-check 24h cadence, skipped versions, and AppConfig serialization remain compatible with LegacyConfigFile", () =>
            {
                var prefs = new InMemoryUpdatePreferencesStore();
                using var svc = new GitHubAppUpdateService(prefs, new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), currentVersion: "0.9.0", updatesRoot: MakeDirectory("upd-prefs"));

                DateTimeOffset t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
                Check(svc.ShouldCheckAutomatically(t0));
                prefs.LastCheckUtc = t0;
                Check(!svc.ShouldCheckAutomatically(t0.AddHours(23)));
                Check(svc.ShouldCheckAutomatically(t0.AddHours(24)));
                svc.SetAutoCheckEnabledAsync(false).GetAwaiter().GetResult();
                Check(!svc.ShouldCheckAutomatically(t0.AddDays(5)));

                svc.SetSkippedVersionAsync("v0.10.0").GetAwaiter().GetResult();
                Check(svc.IsVersionSkipped("0.10.0") && svc.IsVersionSkipped("v0.10.0") && !svc.IsVersionSkipped("0.10.1"));

                // Verify AppConfig saves new update properties and preserves LegacyConfigFile signature compatibility
                string cfgDir = MakeDirectory("upd-config-compat");
                string cfgPath = Path.Combine(cfgDir, "config.json");
                var cfg = new AppConfig
                {
                    BookmarksInitialized = true,
                    AutoCheckForUpdates = false,
                    LastUpdateCheckUtc = t0.UtcDateTime.ToString("O"),
                    SkippedUpdateVersion = "0.10.0"
                };
                Check(AppConfigService.Save(cfg, cfgPath));
                AppConfig loaded = AppConfigService.Load(cfgPath);
                Check(!loaded.AutoCheckForUpdates);
                Check(loaded.SkippedUpdateVersion == "0.10.0");
                Check(loaded.LastUpdateCheckUtc == cfg.LastUpdateCheckUtc);

                Type legacyType = typeof(LeafTab.App).Assembly.GetType("LeafTab.Shared.LegacyConfigFile")!;
                MethodInfo hasFormat = legacyType.GetMethod("HasLeafTabFormat", BindingFlags.NonPublic | BindingFlags.Static)!;
                Check((bool)hasFormat.Invoke(null, new object[] { cfgPath })!, "Updated AppConfig broke LegacyConfigFile signature recognition.");
            });

            Test("Silent upgrade launcher preserves shell integration choices, handles portable fallback, and Setup parses --wait-pid", () =>
            {
                string installDir = MakeDirectory("upd-installed-copy");
                string fakeSetupPath = Path.Combine(MakeDirectory("upd-pkg"), "LeafTab-v0.10.0-Setup-x64.exe");
                File.WriteAllBytes(fakeSetupPath, Encoding.ASCII.GetBytes("MZ_FAKE_SETUP"));
                var pkg = new VerifiedUpdatePackage("0.10.0", fakeSetupPath, new string('A', 64));

                ProcessStartInfo? capturedInstalled = null;
                using (var svcInstalled = new GitHubAppUpdateService(
                    new InMemoryUpdatePreferencesStore(),
                    new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                    currentVersion: "0.9.0",
                    updatesRoot: MakeDirectory("upd-r1"),
                    installedLocationProvider: () => installDir,
                    currentBaseDirectory: installDir,
                    defaultExplorerStateProvider: () => false,
                    contextMenuStateProvider: () => true,
                    processStarterOverride: psi => { capturedInstalled = psi; return true; }))
                {
                    UpdateLaunchResult launch = svcInstalled.LaunchInstaller(pkg, relaunchAfterInstall: true);
                    Check(launch.Launched && launch.IsSilentInPlaceUpgrade);
                    Check(capturedInstalled != null && !capturedInstalled.UseShellExecute);
                    string installedArgs = capturedInstalled!.Arguments;
                    Check(installedArgs.Contains("--silent"));
                    Check(installedArgs.Contains("--wait-pid "));
                    Check(installedArgs.Contains("--no-default"));
                    Check(!installedArgs.Contains("--no-context-menu"));
                    Check(installedArgs.Contains("--no-shortcuts"));
                    Check(installedArgs.Contains("--launch"));
                }

                // Portable marker next to exe forces interactive wizard instead of silent overwrite
                File.WriteAllText(Path.Combine(installDir, ".portable"), string.Empty);
                ProcessStartInfo? capturedPortable = null;
                using (var svcPortable = new GitHubAppUpdateService(
                    new InMemoryUpdatePreferencesStore(),
                    new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
                    currentVersion: "0.9.0",
                    updatesRoot: MakeDirectory("upd-r2"),
                    installedLocationProvider: () => installDir,
                    currentBaseDirectory: installDir,
                    processStarterOverride: psi => { capturedPortable = psi; return true; }))
                {
                    UpdateLaunchResult launch = svcPortable.LaunchInstaller(pkg, relaunchAfterInstall: true);
                    Check(launch.Launched && !launch.IsSilentInPlaceUpgrade);
                    Check(capturedPortable != null && capturedPortable.UseShellExecute);
                    Check(string.IsNullOrEmpty(capturedPortable!.Arguments));
                }

                // SetupEngine CLI parsing & WaitForParentProcessExit
                SetupOptions parsed1 = SetupEngine.ParseArguments(new[] { "--silent", "--dir", installDir, "--wait-pid", "4242", "--no-default", "--no-shortcuts", "--launch" });
                Check(parsed1.IsSilent && parsed1.WaitForPid == 4242 && !parsed1.SetDefaultExplorer && !parsed1.CreateShortcuts && parsed1.LaunchAfterInstall);

                SetupOptions parsed2 = SetupEngine.ParseArguments(new[] { "/S", "/WAITPID=9876" });
                Check(parsed2.IsSilent && parsed2.WaitForPid == 9876 && !parsed2.LaunchAfterInstall);

                using Process child = Process.Start(new ProcessStartInfo
                {
                    FileName = Assembly.GetExecutingAssembly().Location,
                    Arguments = "--child-fail",
                    CreateNoWindow = true,
                    UseShellExecute = false
                })!;
                Check(SetupEngine.WaitForParentProcessExit(child.Id, timeoutMs: 5000));
                Check(child.HasExited);
            });

            Test("UpdateDialogViewModel transitions cleanly and UpdateDialog XAML initializes without errors", () =>
            {
                byte[] validPeBytes = Encoding.ASCII.GetBytes("MZ_VIEWMODEL_TEST_SETUP");
                string validHash = ComputeSha256HexUpper(validPeBytes);
                string installDir = MakeDirectory("upd-vm-install");
                string releaseJson = @"{
                    ""draft"": false,
                    ""prerelease"": false,
                    ""tag_name"": ""v0.10.0"",
                    ""name"": ""LeafTab v0.10.0"",
                    ""body"": ""更新内容测试"",
                    ""html_url"": ""https://github.com/Fahaxiki123/LeafTab/releases/tag/v0.10.0"",
                    ""assets"": [
                        {
                            ""name"": ""LeafTab-v0.10.0-Setup-x64.exe"",
                            ""browser_download_url"": ""https://github.com/Fahaxiki123/LeafTab/releases/download/v0.10.0/LeafTab-v0.10.0-Setup-x64.exe"",
                            ""size"": " + validPeBytes.Length + @",
                            ""digest"": ""sha256:" + validHash + @"""
                        }
                    ]
                }";

                using var handler = new StubHttpMessageHandler(req =>
                {
                    if (req.RequestUri.Host == "api.github.com")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPeBytes) };
                });

                var prefs = new InMemoryUpdatePreferencesStore();
                bool flushedBeforeLaunch = false;
                bool shutdownRequested = false;
                using var svc = new GitHubAppUpdateService(
                    prefs,
                    handler,
                    currentVersion: "0.9.0",
                    updatesRoot: MakeDirectory("upd-vm-cache"),
                    installedLocationProvider: () => installDir,
                    currentBaseDirectory: installDir,
                    processStarterOverride: _ => true);

                using var vm = new UpdateDialogViewModel(
                    svc,
                    initialRelease: null,
                    beforeLaunchInstaller: () => flushedBeforeLaunch = true,
                    requestShutdownAsync: () => { shutdownRequested = true; return Task.CompletedTask; });

                vm.InitializeAsync().GetAwaiter().GetResult();
                Check(vm.HasUpdateAvailable && vm.CanDownloadAndInstall && vm.LatestVersionText.Contains("0.10.0"));

                string? skippedEventVersion = null;
                vm.VersionSkipped += v => skippedEventVersion = v;
                vm.SkipVersionCommand.ExecuteAsync().GetAwaiter().GetResult();
                Check(skippedEventVersion == "0.10.0" && svc.IsVersionSkipped("0.10.0"));

                vm.PrimaryActionCommand.ExecuteAsync().GetAwaiter().GetResult();
                Check(flushedBeforeLaunch && shutdownRequested && vm.IsSuccess && !vm.IsError);

                // Smoke-test WPF XAML instantiation
                var dialog = new UpdateDialog(vm);
                try
                {
                    Check(dialog.Title == UpdateStrings.DialogTitle);
                }
                finally
                {
                    dialog.Close();
                }
            });
        }
    }
}
