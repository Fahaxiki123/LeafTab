using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Setup;
using LeafTab.ViewModels;
using Microsoft.Win32;

namespace LeafTab.RegressionTests
{
    internal static partial class Program
    {
        private static void RunSetupAndConfigFixTests()
        {
            Test("Migration and uninstall preserve other applications' valid JSON", () =>
            {
                string install = MakeDirectory("shared-tools"), data = MakeDirectory("tools-userdata");
                string primary = Path.Combine(install, "config.json");
                const string otherConfig = "{\"Version\":1,\"Bookmarks\":[],\"Theme\":\"light\"}";
                File.WriteAllText(primary, otherConfig);
                string destination = AppConfigService.ResolveConfigFilePath(install, data);
                Check(!File.Exists(destination), "Unrelated JSON was migrated as LeafTab settings.");
                Check(AppConfigService.Save(ConfigWithBookmark("legacy"), primary + ".bak"));
                destination = AppConfigService.ResolveConfigFilePath(install, data);
                Check(AppConfigService.Load(destination).Bookmarks.Single().Title == "legacy");
                SetupEngine.RemoveKnownUserData(install, data);
                Check(File.ReadAllText(primary) == otherConfig && !File.Exists(primary + ".bak"),
                    "Uninstalling with user data removal must clean migrated LeafTab backups while keeping other apps' config.");
                Check(!File.Exists(destination));

                // 便携目录下即便主 config.json 因断电损坏，只要同目录存在有效 LeafTab .bak 签名就应一并清理
                File.WriteAllText(Path.Combine(install, ".portable"), "");
                string brokenPortable = MakeDirectory("broken-portable");
                File.WriteAllText(Path.Combine(brokenPortable, ".portable"), "");
                string brokenPrimary = Path.Combine(brokenPortable, "config.json");
                File.WriteAllText(brokenPrimary, "{ broken json");
                Check(AppConfigService.Save(ConfigWithBookmark("portable-bak"), brokenPrimary + ".bak"));
                SetupEngine.RemoveKnownUserData(brokenPortable, data, includeSharedData: false);
                Check(!File.Exists(brokenPrimary) && !File.Exists(brokenPrimary + ".bak"));

                Check(AppConfigService.Save(ConfigWithBookmark("legacy"), primary + ".bak"));
                SetupEngine.RemoveKnownUserData(install, data, includeSharedData: false);
                Check(File.ReadAllText(primary) == otherConfig && !File.Exists(primary + ".bak"));
                SetupEngine.RemoveKnownUserData(install, install, includeSharedData: false);
                Check(File.ReadAllText(primary) == otherConfig);
            });
            Test("OwnsSharedUserData excludes portable registered directories and LegacyConfigFile bounds large files", () =>
            {
                string portableReg = MakeDirectory("portable-registered");
                string regularReg = MakeDirectory("regular-registered");
                string defaultDir = MakeDirectory("default-install");
                Check(SetupEngine.OwnsSharedUserData(regularReg, regularReg, defaultDir));
                File.WriteAllText(Path.Combine(portableReg, ".portable"), "");
                Check(!SetupEngine.OwnsSharedUserData(portableReg, portableReg, defaultDir));
                Check(SetupEngine.OwnsSharedUserData(defaultDir, null, defaultDir));

                Type legacyType = typeof(LeafTab.App).Assembly.GetType("LeafTab.Shared.LegacyConfigFile")!;
                MethodInfo hasFormat = legacyType.GetMethod("HasLeafTabFormat", BindingFlags.NonPublic | BindingFlags.Static)!;
                string huge = Path.Combine(MakeDirectory("oversized-json"), "config.json");
                using (var fs = new FileStream(huge, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.SetLength(17L * 1024 * 1024);
                }
                Check(!(bool)hasFormat.Invoke(null, new object[] { huge })!);
                File.Delete(huge);
            });
            Test("Portable cleanup keeps oversized, unreadable and valid third-party JSON with a signed backup", () =>
            {
                string folder = MakeDirectory("portable-foreign-json"), shared = MakeDirectory("unrelated-profile");
                File.WriteAllText(Path.Combine(folder, ".portable"), "");
                string primary = Path.Combine(folder, "config.json"), backup = primary + ".bak", temp = primary + ".tmp";
                using (var writer = new StreamWriter(primary, false, new UTF8Encoding(false)))
                {
                    writer.Write("{}");
                    string padding = new string(' ', 16384);
                    for (int i = 0; i < 1024; i++) writer.Write(padding);
                }
                Check(AppConfigService.Save(ConfigWithBookmark("owned"), backup));
                File.WriteAllText(temp, "{\"owner\":\"other\"}");
                using (File.Open(temp, FileMode.Open, FileAccess.Read, FileShare.Delete))
                    SetupEngine.RemoveKnownUserData(folder, shared, includeSharedData: false);
                Check(File.Exists(temp) && new FileInfo(primary).Length == 16L * 1024 * 1024 + 2 && !File.Exists(backup));

                const string metadata = "{\"__type\":12,\"other\":[true,null,-1.2e3,{\"quote\":\"\\\"\"}]}";
                foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode })
                {
                    File.WriteAllText(primary, metadata, encoding);
                    byte[] original = File.ReadAllBytes(primary);
                    Check(AppConfigService.Save(ConfigWithBookmark("owned"), backup));
                    SetupEngine.RemoveKnownUserData(folder, shared, includeSharedData: false);
                    Check(File.ReadAllBytes(primary).SequenceEqual(original) && !File.Exists(backup));
                }
            });
            Test("Portable cleanup checks original JSON types and legacy bookmark and tab paths", () =>
            {
                string folder = MakeDirectory("portable-signature-types");
                string shared = MakeDirectory("unused-signature-profile");
                string primary = Path.Combine(folder, "config.json"), backup = primary + ".bak";
                File.WriteAllText(Path.Combine(folder, ".portable"), "");
                const string flags = "\"BookmarksInitialized\":true,\"ShowBookmarkBar\":false,\"ShowPreviewPane\":true,";
                const string arrays = "\"Bookmarks\":[],\"OpenTabs\":[]";
                string[] foreign =
                {
                    "{" + flags + "\"Bookmarks\":{},\"OpenTabs\":{}}",
                    "{" + flags + "\"Bookmarks\":[true],\"OpenTabs\":[2]}",
                    "{\"BookmarksInitialized\":\"true\",\"ShowBookmarkBar\":false,\"ShowPreviewPane\":true," + arrays + "}",
                    "{" + flags + "\"Bookmarks\":[{\"url\":\"elsewhere\"}],\"OpenTabs\":[]}",
                    "{" + flags + "\"Bookmarks\":[],\"OpenTabs\":[{\"CurrentPath\":42}]}"
                };
                const string legacy = "{" + flags + "\"Bookmarks\":[{\"Title\":\"docs\",\"TargetPath\":\"docs\"}]," +
                    "\"OpenTabs\":[{\"CurrentPath\":\"docs\",\"HistoryPaths\":[],\"HistoryIndex\":0}]}";
                foreach (string other in foreign)
                {
                    File.WriteAllText(primary, other);
                    File.WriteAllText(backup, legacy);
                    SetupEngine.RemoveKnownUserData(folder, shared, includeSharedData: false);
                    Check(File.ReadAllText(primary) == other && !File.Exists(backup));
                }
                File.WriteAllText(primary, "{" + flags + arrays + "}");
                SetupEngine.RemoveKnownUserData(folder, shared, includeSharedData: false);
                Check(!File.Exists(primary), "Empty bookmark and tab lists are valid LeafTab settings.");
            });
            Test("An unregistered custom install removes its signed legacy settings and preserves shared data", () =>
            {
                string folder = MakeDirectory("unregistered-custom"), shared = MakeDirectory("other-install-data");
                string source = Path.Combine(folder, "config.json"), unrelated = source + ".bak";
                Check(AppConfigService.Save(ConfigWithBookmark("legacy"), source));
                File.WriteAllText(unrelated, "{\"anotherApplication\":true}");
                string migrated = AppConfigService.ResolveConfigFilePath(folder, shared);
                byte[] expected = File.ReadAllBytes(migrated);
                bool ownsShared = SetupEngine.OwnsSharedUserData(folder, null, MakeDirectory("default-programs"));
                Check(!ownsShared);
                SetupEngine.RemoveKnownUserData(folder, shared, ownsShared);
                Check(!File.Exists(source) && File.Exists(unrelated) && File.ReadAllBytes(migrated).SequenceEqual(expected));
            });
            Test("First save after recovery keeps the readable backup", () =>
            {
                string primary = Path.Combine(MakeDirectory("recovered-save"), "config.json");
                string backup = primary + ".bak";
                Check(AppConfigService.Save(ConfigWithBookmark("before"), backup));
                byte[] previousBackup = File.ReadAllBytes(backup);
                File.WriteAllText(primary, "broken JSON");
                var restored = AppConfigService.Load(primary);
                Check(restored.Bookmarks.Single().Title == "before");
                restored.Bookmarks[0].Title = "after";
                Check(AppConfigService.Save(restored, primary));
                Check(File.ReadAllBytes(backup).SequenceEqual(previousBackup));
                Check(AppConfigService.Load(primary).Bookmarks.Single().Title == "after");
                restored.Bookmarks[0].Title = "latest";
                Check(AppConfigService.Save(restored, primary));
                Check(AppConfigService.Load(backup).Bookmarks.Single().Title == "after");
            });
            Test("Installation folder picker keeps the selected drive rooted", () =>
            {
                string root = Path.GetPathRoot(Root)!;
                string expected = File.Exists(Path.Combine(root, "LeafTab.exe")) ? root : Path.Combine(root, "LeafTab");
                Check(SetupEngine.NormalizeChosenFolder(root) == expected, "Selected drive root became drive-relative.");
                string existing = Path.Combine(MakeDirectory("parent-install"), "LeafTab");
                Check(SetupEngine.NormalizeChosenFolder(existing) == Path.GetFullPath(existing), "An existing LeafTab folder was nested twice.");
                Check(SetupEngine.NormalizeChosenFolder(existing + @"\") == Path.GetFullPath(existing), "Trailing separator was not trimmed.");
            });
            Test("Setup blocks close during work and displays errors next to editable options", () =>
            {
                var window = new SetupWindow(new SetupOptions { InstallDir = "" });
                var busy = typeof(SetupWindow).GetField("_isBusy", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var closing = typeof(SetupWindow).GetMethod("OnClosing", BindingFlags.Instance | BindingFlags.NonPublic)!;
                try
                {
                    busy.SetValue(window, true);
                    var args = new CancelEventArgs();
                    closing.Invoke(window, new object[] { args });
                    Check(args.Cancel);
                    busy.SetValue(window, false);
                    window.PrimaryActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(window.InstallConfigPanel.Visibility == Visibility.Visible);
                    Check(window.InstallErrorText.Visibility == Visibility.Visible && window.InstallErrorText.Text.Contains("安装路径不能为空"));
                    Check(!(bool)busy.GetValue(window)! && window.CancelButton.IsEnabled &&
                          window.TopCloseButton.IsEnabled && window.PrimaryActionButton.IsEnabled);
                    args = new CancelEventArgs();
                    closing.Invoke(window, new object[] { args });
                    Check(!args.Cancel);
                }
                finally { busy.SetValue(window, false); window.Close(); }
            });
            Test("The setup wizard closes after a successful launch and stays open when launch is unchecked", () =>
            {
                foreach (bool launch in new[] { true, false })
                {
                    bool closed = false, installed = false;
                    var options = new SetupOptions { InstallDir = Root, LaunchAfterInstall = launch };
                    var window = new SetupWindow(options, (chosen, _) =>
                    {
                        installed = true;
                        Check(chosen.LaunchAfterInstall == launch);
                        return Task.FromResult((true, "", Path.Combine(Root, "LeafTab.exe")));
                    });
                    window.Closed += (_, _) => closed = true;
                    try
                    {
                        window.PrimaryActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(installed && closed == launch);
                        if (!launch)
                        {
                            window.PrimaryActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Check(closed);
                        }
                    }
                    finally { if (!closed) window.Close(); }
                }
            });
            Test("AppConfig preserves unknown future JSON fields via IExtensibleDataObject and round-trips ConservativeTakeoverMode", () =>
            {
                Check(typeof(AppConfig).GetInterfaces().Any(i => i.FullName == "System.Runtime.Serialization.IExtensibleDataObject"),
                    "AppConfig must implement IExtensibleDataObject.");
                Check(typeof(BookmarkConfigItem).GetInterfaces().Any(i => i.FullName == "System.Runtime.Serialization.IExtensibleDataObject"),
                    "BookmarkConfigItem must implement IExtensibleDataObject.");
                Check(typeof(SavedTabConfigItem).GetInterfaces().Any(i => i.FullName == "System.Runtime.Serialization.IExtensibleDataObject"),
                    "SavedTabConfigItem must implement IExtensibleDataObject.");

                string dir = MakeDirectory("config-forward-compat");
                string cfgPath = Path.Combine(dir, "config.json");
                const string futureJson =
                    "{\n" +
                    "  \"Version\": 1,\n" +
                    "  \"BookmarksInitialized\": true,\n" +
                    "  \"ShowBookmarkBar\": false,\n" +
                    "  \"ShowPreviewPane\": false,\n" +
                    "  \"RestorePreviousTabs\": true,\n" +
                    "  \"ConservativeTakeoverMode\": true,\n" +
                    "  \"Bookmarks\": [\n" +
                    "    {\"Title\": \"Docs\", \"TargetPath\": \"C:\\\\Docs\", \"FutureBookmarkTag\": \"pinned\"}\n" +
                    "  ],\n" +
                    "  \"OpenTabs\": [\n" +
                    "    {\"CurrentPath\": \"C:\\\\Docs\", \"HistoryPaths\": [\"C:\\\\Docs\"], \"HistoryIndex\": 0, \"FutureTabColor\": \"#007AFF\"}\n" +
                    "  ],\n" +
                    "  \"FutureSetting\": \"keep-me\",\n" +
                    "  \"FutureNested\": {\"a\": 42, \"tags\": [\"v2\", \"glass\"]}\n" +
                    "}";
                File.WriteAllText(cfgPath, futureJson, new UTF8Encoding(false));

                AppConfig loaded = AppConfigService.Load(cfgPath);
                Check(loaded.ConservativeTakeoverMode, "Expected ConservativeTakeoverMode=true after load.");
                Check(typeof(AppConfig).GetProperty("ExtensionData")?.GetValue(loaded) != null,
                    "Expected AppConfig.ExtensionData populated for unknown future fields.");
                Check(loaded.Bookmarks.Count == 1 &&
                      typeof(BookmarkConfigItem).GetProperty("ExtensionData")?.GetValue(loaded.Bookmarks[0]) != null,
                    "Expected BookmarkConfigItem.ExtensionData populated for unknown nested bookmark field.");
                Check(loaded.OpenTabs.Count == 1 &&
                      typeof(SavedTabConfigItem).GetProperty("ExtensionData")?.GetValue(loaded.OpenTabs[0]) != null,
                    "Expected SavedTabConfigItem.ExtensionData populated for unknown nested tab field.");

                // Modify known fields, save, and verify all unknown top-level and nested fields survive verbatim.
                loaded.ShowBookmarkBar = true;
                loaded.WindowWidth = 1280;
                Check(AppConfigService.Save(loaded, cfgPath));

                string savedJson = File.ReadAllText(cfgPath, Encoding.UTF8);
                Check(Regex.IsMatch(savedJson, "\"FutureSetting\"\\s*:\\s*\"keep-me\""),
                    "Top-level FutureSetting did not survive AppConfigService.Save.");
                Check(Regex.IsMatch(savedJson, "\"FutureNested\"\\s*:\\s*\\{[\\s\\S]*?\"a\"\\s*:\\s*42[\\s\\S]*?\"tags\"\\s*:\\s*\\[[\\s\\S]*?\"v2\"[\\s\\S]*?\"glass\"[\\s\\S]*?\\][\\s\\S]*?\\}"),
                    "Top-level FutureNested object did not survive AppConfigService.Save.");
                Check(Regex.IsMatch(savedJson, "\"FutureBookmarkTag\"\\s*:\\s*\"pinned\""),
                    "Nested BookmarkConfigItem unknown field did not survive AppConfigService.Save.");
                Check(Regex.IsMatch(savedJson, "\"FutureTabColor\"\\s*:\\s*\"#007AFF\""),
                    "Nested SavedTabConfigItem unknown field did not survive AppConfigService.Save.");
                Check(Regex.IsMatch(savedJson, "\"ConservativeTakeoverMode\"\\s*:\\s*true"),
                    "ConservativeTakeoverMode=true was not serialized.");

                AppConfig reloaded = AppConfigService.Load(cfgPath);
                Check(reloaded.ShowBookmarkBar && Math.Abs(reloaded.WindowWidth - 1280.0) < 0.1 && reloaded.ConservativeTakeoverMode);

                // Also verify AppConfigStore preserves both top-level and bookmark ExtensionData across Flush,
                // and emits default ConservativeTakeoverMode=false cleanly (EmitDefaultValue = false).
                string storePath = Path.Combine(dir, "store-config.json");
                var store = new AppConfigStore(reloaded, cfg => AppConfigService.Save(cfg, storePath));
                Check(store.ConservativeTakeoverMode);
                store.UpdateConservativeTakeoverMode(false);
                Check(!store.ConservativeTakeoverMode);

                string storeJson = File.ReadAllText(storePath, Encoding.UTF8);
                Check(Regex.IsMatch(storeJson, "\"FutureSetting\"\\s*:\\s*\"keep-me\""),
                    "AppConfigStore.Flush dropped top-level FutureSetting.");
                Check(Regex.IsMatch(storeJson, "\"FutureNested\"\\s*:\\s*\\{[\\s\\S]*?\"a\"\\s*:\\s*42"),
                    "AppConfigStore.Flush dropped top-level FutureNested.");
                Check(Regex.IsMatch(storeJson, "\"FutureBookmarkTag\"\\s*:\\s*\"pinned\""),
                    "AppConfigStore.Flush dropped nested BookmarkConfigItem ExtensionData.");
                Check(!storeJson.Contains("\"ConservativeTakeoverMode\""),
                    "ConservativeTakeoverMode=false should be omitted due to EmitDefaultValue = false.");

                Type legacyType = typeof(LeafTab.App).Assembly.GetType("LeafTab.Shared.LegacyConfigFile")!;
                MethodInfo hasFormat = legacyType.GetMethod("HasLeafTabFormat", BindingFlags.NonPublic | BindingFlags.Static)!;
                MethodInfo isCorrupt = legacyType.GetMethod("IsConfirmedCorruptJsonFile", BindingFlags.NonPublic | BindingFlags.Static)!;
                Check(!(bool)isCorrupt.Invoke(null, new object[] { storePath })!, "Round-tripped JSON failed syntax validation.");
                Check((bool)hasFormat.Invoke(null, new object[] { storePath })!, "Round-tripped JSON broke LegacyConfigFile recognition.");
            });
            Test("ShellIntegrationService ConservativeTakeoverMode skips and cleans ExplorerLauncher bridge while preserving DelegateExecute", () => RegistrySandbox((classes, backup) =>
            {
                string bridgeClsidPath = classes + @"\CLSID\{1f849cce-2546-4b9f-b03e-4004781bdc40}";
                string bridgeInprocPath = bridgeClsidPath + @"\InprocServer32";

                // 1. Fresh enable in conservative mode: DelegateExecute active, CLSID_ExplorerLauncher absent.
                var conservativeRes = ShellIntegrationService.SetDefaultExplorerEnabledCore(
                    true, Exe, classes, backup, notifyShell: false, conservativeMode: true);
                Check(conservativeRes.Ok, "Failed to enable default explorer in conservative mode.");
                Check(Read(bridgeInprocPath) == null, "Conservative mode must not register CLSID_ExplorerLauncher\\InprocServer32.");
                Check(ShellIntegrationService.IsDelegateExecuteLayerReadyCore(classes, Exe),
                    "Conservative mode must keep full DelegateExecute registration ready.");
                Check(ShellIntegrationService.IsDefaultExplorerEnabledCore(classes, Exe, conservativeMode: true),
                    "Expected IsDefaultExplorerEnabledCore(conservativeMode: true) == true.");
                Check(!ShellIntegrationService.IsDefaultExplorerEnabledCore(classes, Exe, conservativeMode: false),
                    "Expected IsDefaultExplorerEnabledCore(conservativeMode: false) == false without ExplorerLauncher bridge.");
                Check(!ShellIntegrationService.RepairRegisteredPathsIfMovedCore(Exe, classes, backup, notifyShell: false, conservativeMode: true),
                    "Healthy conservative registration should not trigger redundant repair.");
                Check(Read(bridgeInprocPath) == null, "Conservative repair must not re-inject CLSID_ExplorerLauncher.");

                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(false, Exe, classes, backup, notifyShell: false).Ok);

                // 2. Full -> Conservative transition restores prior third-party ExplorerLauncher override.
                using (var prior = Registry.CurrentUser.CreateSubKey(bridgeInprocPath))
                {
                    prior.SetValue("", @"C:\ThirdParty\PriorBridge.dll");
                    prior.SetValue("ThreadingModel", "Both");
                }
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(
                    true, Exe, classes, backup, notifyShell: false, conservativeMode: false).Ok);
                Check(ShellIntegrationService.IsDefaultExplorerEnabledCore(classes, Exe, conservativeMode: false));
                Check(Read(bridgeInprocPath)?.IndexOf("LeafTabExplorerBridge", StringComparison.OrdinalIgnoreCase) >= 0);

                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(
                    true, Exe, classes, backup, notifyShell: false, conservativeMode: true).Ok);
                Check(Read(bridgeInprocPath) == @"C:\ThirdParty\PriorBridge.dll",
                    "Switching to conservative mode must restore backed-up prior ExplorerLauncher override.");
                using (var restored = Registry.CurrentUser.OpenSubKey(bridgeInprocPath))
                {
                    Check(string.Equals(restored?.GetValue("ThreadingModel") as string, "Both", StringComparison.Ordinal));
                }
                Check(ShellIntegrationService.IsDefaultExplorerEnabledCore(classes, Exe, conservativeMode: true));

                // 3. Full -> Conservative with NO prior override removes CLSID_ExplorerLauncher cleanly.
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(false, Exe, classes, backup, notifyShell: false).Ok);
                Registry.CurrentUser.DeleteSubKeyTree(bridgeClsidPath, false);
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(
                    true, Exe, classes, backup, notifyShell: false, conservativeMode: false).Ok);
                Check(Read(bridgeInprocPath) != null);
                Check(ShellIntegrationService.RepairRegisteredPathsIfMovedCore(Exe, classes, backup, notifyShell: false, conservativeMode: true),
                    "Conservative repair should remove lingering LeafTab-owned ExplorerLauncher bridge.");
                using (var residualBridge = Registry.CurrentUser.OpenSubKey(bridgeClsidPath))
                {
                    Check(Read(bridgeInprocPath) == null && residualBridge == null,
                        "Conservative repair left ExplorerLauncher CLSID residue behind.");
                }
                Check(ShellIntegrationService.IsDefaultExplorerEnabledCore(classes, Exe, conservativeMode: true));
            }));
            Test("ShellIntegrationService.GetHealthSnapshot accurately reports all takeover layers without modifying registry", () => RegistrySandbox((classes, backup) =>
            {
                // 1. Clean empty sandbox: pure read-only check creates no keys.
                ShellTakeoverHealthSnapshot emptySnap = ShellIntegrationService.GetHealthSnapshotCore(classes, Exe, conservativeMode: false);
                Check(!emptySnap.DelegateExecuteReady && !emptySnap.ExplorerLauncherBridgeReady &&
                      !emptySnap.ConservativeModeActive && !emptySnap.DefaultExplorerEnabled && !emptySnap.ContextMenuEnabled);
                Check(string.Equals(emptySnap.CurrentExePath, Exe, StringComparison.OrdinalIgnoreCase));
                using (var createdClasses = Registry.CurrentUser.OpenSubKey(classes))
                {
                    Check(createdClasses == null,
                        "GetHealthSnapshotCore must be strictly read-only and never create registry keys.");
                }

                // 2. Context menu only.
                Check(ShellIntegrationService.SetContextMenuEnabledCore(true, Exe, classes, notifyShell: false).Ok);
                ShellTakeoverHealthSnapshot ctxSnap = ShellIntegrationService.GetHealthSnapshotCore(classes, Exe, conservativeMode: false);
                Check(ctxSnap.ContextMenuEnabled && !ctxSnap.DelegateExecuteReady &&
                      !ctxSnap.ExplorerLauncherBridgeReady && !ctxSnap.DefaultExplorerEnabled && !ctxSnap.ConservativeModeActive);

                // 3. Full takeover enabled.
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(true, Exe, classes, backup, notifyShell: false, conservativeMode: false).Ok);
                ShellTakeoverHealthSnapshot fullSnap = ShellIntegrationService.GetHealthSnapshotCore(classes, Exe, conservativeMode: false);
                Check(fullSnap.DelegateExecuteReady && fullSnap.ExplorerLauncherBridgeReady &&
                      !fullSnap.ConservativeModeActive && fullSnap.DefaultExplorerEnabled && fullSnap.ContextMenuEnabled);

                // 4. Conservative takeover enabled.
                Check(ShellIntegrationService.SetDefaultExplorerEnabledCore(true, Exe, classes, backup, notifyShell: false, conservativeMode: true).Ok);
                ShellTakeoverHealthSnapshot consSnap = ShellIntegrationService.GetHealthSnapshotCore(classes, Exe, conservativeMode: true);
                Check(consSnap.DelegateExecuteReady && !consSnap.ExplorerLauncherBridgeReady &&
                      consSnap.ConservativeModeActive && consSnap.DefaultExplorerEnabled && consSnap.ContextMenuEnabled);

                // Degraded full-mode view (bridge missing while conservativeMode == false) reports DefaultExplorerEnabled=false.
                ShellTakeoverHealthSnapshot degradedFullSnap = ShellIntegrationService.GetHealthSnapshotCore(classes, Exe, conservativeMode: false);
                Check(degradedFullSnap.DelegateExecuteReady && !degradedFullSnap.ExplorerLauncherBridgeReady &&
                      !degradedFullSnap.ConservativeModeActive && !degradedFullSnap.DefaultExplorerEnabled);

                // 5. IsFixedInstallLocation check (volatile Temp vs recommended fixed Programs\LeafTab).
                string volatileExe = Path.Combine(Path.GetTempPath(), "LeafTab.exe");
                string fixedExe = QuickLaunchAndInstallService.GetRecommendedInstallExePath();
                Check(!ShellIntegrationService.GetHealthSnapshotCore(classes, volatileExe, conservativeMode: false).IsFixedInstallLocation,
                    "Temp path must not be reported as a fixed install location.");
                Check(ShellIntegrationService.GetHealthSnapshotCore(classes, fixedExe, conservativeMode: false).IsFixedInstallLocation,
                    "Recommended Programs\\LeafTab path must be reported as a fixed install location.");
            }));
            Test("Named pipe enforces PIPE_REJECT_REMOTE_CLIENTS and optional FILE_FLAG_FIRST_PIPE_INSTANCE without breaking concurrent instances", () =>
            {
                Check(NativeMethods.PIPE_REJECT_REMOTE_CLIENTS == 0x00000008u,
                    "PIPE_REJECT_REMOTE_CLIENTS constant must equal 0x00000008.");
                Check(NativeMethods.FILE_FLAG_FIRST_PIPE_INSTANCE == 0x00080000u,
                    "FILE_FLAG_FIRST_PIPE_INSTANCE constant must equal 0x00080000.");
                Check((NativeMethods.InboundNamedPipeMode & NativeMethods.PIPE_REJECT_REMOTE_CLIENTS) == NativeMethods.PIPE_REJECT_REMOTE_CLIENTS,
                    "InboundNamedPipeMode must always include PIPE_REJECT_REMOTE_CLIENTS.");

                string userSid = WindowsIdentity.GetCurrent().User!.Value;
                string pipeName = "LeafTab.SecurityPipe." + Guid.NewGuid().ToString("N");

                using var firstHandle = NativeMethods.TryCreateCurrentUserMediumIntegrityInboundPipe(pipeName, userSid, isFirstInstance: true);
                Check(firstHandle != null && !firstHandle.IsInvalid, "First hardened named pipe instance creation failed.");

                // Second instance with isFirstInstance=true must be rejected by kernel (ERROR_ACCESS_DENIED -> null).
                using var duplicateFirst = NativeMethods.TryCreateCurrentUserMediumIntegrityInboundPipe(pipeName, userSid, isFirstInstance: true);
                Check(duplicateFirst == null, "Second pipe instance with isFirstInstance=true must be rejected.");

                // Second concurrent instance with default isFirstInstance=false must succeed (SingleInstanceService accept loop).
                using var concurrentSecond = NativeMethods.TryCreateCurrentUserMediumIntegrityInboundPipe(pipeName, userSid);
                Check(concurrentSecond != null && !concurrentSecond.IsInvalid,
                    "Concurrent pipe instance with default isFirstInstance=false must succeed.");

                // Local IPC client must still connect cleanly with PIPE_REJECT_REMOTE_CLIENTS enabled.
                using var server = new NamedPipeServerStream(PipeDirection.In, isAsync: true, isConnected: false, safePipeHandle: firstHandle);
                Task waitConn = server.WaitForConnectionAsync();
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                client.Connect(1500);
                waitConn.GetAwaiter().GetResult();
                Check(client.IsConnected && server.IsConnected, "Local pipe client failed to connect to hardened pipe server.");
            });
            Test("ShortcutConfigService matches defaults, custom overrides, disabled bindings, conflicts, and canonical formatting", () =>
            {
                // Default bindings match exact Win32 VKs.
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'S', null) == ShortcutConfigService.ActionPasteAsFile);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control, 0xC0, null) == ShortcutConfigService.ActionOpenTerminal);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'N', null) == ShortcutConfigService.ActionNewFolder);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'C', null) == ShortcutConfigService.ActionCopyPath);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control, 'F', null) == ShortcutConfigService.ActionFocusSearch);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'B', null) == ShortcutConfigService.ActionToggleBookmarks);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'T', null) == ShortcutConfigService.ActionReopenTab);

                // Custom override (case/space-insensitive) + explicit disable ("").
                var custom = new Dictionary<string, string>
                {
                    [ShortcutConfigService.ActionPasteAsFile] = "ctrl + alt + v",
                    [ShortcutConfigService.ActionCopyPath] = ""
                };
                Check(ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionPasteAsFile, custom) == "Ctrl+Alt+V");
                Check(ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionCopyPath, custom) == string.Empty);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Alt, 'V', custom) == ShortcutConfigService.ActionPasteAsFile);
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'S', custom) == null,
                    "Overridden default binding must no longer fire old action.");
                Check(ShortcutConfigService.MatchAction(ModifierKeys.Control | ModifierKeys.Shift, 'C', custom) == null,
                    "Disabled shortcut ('') must not match.");

                // Conflict detection against both defaults and custom overrides, ignoring self and disabled entries.
                Check(ShortcutConfigService.FindConflictingActionId(ShortcutConfigService.ActionPasteAsFile, "Ctrl+F", custom) == ShortcutConfigService.ActionFocusSearch);
                Check(ShortcutConfigService.FindConflictingActionId(ShortcutConfigService.ActionNewFolder, "ctrl+alt+v", custom) == ShortcutConfigService.ActionPasteAsFile);
                Check(ShortcutConfigService.FindConflictingActionId(ShortcutConfigService.ActionPasteAsFile, "Ctrl+Shift+C", custom) == null,
                    "Disabled action must not block rebinding its former default gesture.");
                Check(ShortcutConfigService.FindConflictingActionId(ShortcutConfigService.ActionFocusSearch, "Ctrl+F", custom) == null,
                    "Action must never conflict with itself.");
                Check(ShortcutConfigService.FindConflictingActionId(ShortcutConfigService.ActionPasteAsFile, "", custom) == null);

                // Formatting & rejection rules.
                Check(ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control | ModifierKeys.Shift, Key.S, out string g1) && g1 == "Ctrl+Shift+S");
                Check(ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control, Key.Oem3, out string g2) && g2 == "Ctrl+`");
                Check(ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.None, Key.F9, out string g3) && g3 == "F9");
                Check(!ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.None, Key.S, out _), "Bare letter key without modifier must be rejected.");
                Check(!ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control, Key.LeftCtrl, out _), "Bare modifier key must be rejected.");
                Check(!ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control, Key.Escape, out _), "Reserved Esc key must be rejected.");
                Check(!ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control, Key.Tab, out _), "Reserved Tab key must be rejected.");
                Check(!ShortcutConfigService.TryFormatKeyGesture(ModifierKeys.Control, Key.Return, out _), "Reserved Enter key must be rejected.");

                Check(ShortcutConfigService.FormatDisplayGesture("Ctrl+Shift+S") == "Ctrl + Shift + S");
                Check(ShortcutConfigService.FormatDisplayGesture("Ctrl+`") == "Ctrl + `");
                Check(ShortcutConfigService.FormatDisplayGesture(string.Empty) == string.Empty);
            });
            Test("ClipboardPasteFileService writes atomic text and PNG files, fixes all-zero alpha DIBs, and suffixes collisions", () =>
            {
                string dir = MakeDirectory("clipboard-paste-file");
                var ts = new DateTime(2026, 12, 11, 10, 30, 45);

                // 1. Atomic UTF-8 without BOM text paste + collision suffixing.
                const string sampleText = "Hello LeafTab 一叶\r\n第二行";
                var t1 = ClipboardPasteFileService.TrySaveTextPayload(dir, sampleText, useTimestampNaming: true, timestamp: ts, notifyShell: false);
                Check(t1.Ok && t1.CreatedFileName == "文本_20261211_103045.txt");
                byte[] textBytes = File.ReadAllBytes(Path.Combine(dir, t1.CreatedFileName!));
                Check(!(textBytes.Length >= 3 && textBytes[0] == 0xEF && textBytes[1] == 0xBB && textBytes[2] == 0xBF),
                    "Saved text file must be UTF-8 without BOM.");
                Check(Encoding.UTF8.GetString(textBytes) == sampleText);

                var t2 = ClipboardPasteFileService.TrySaveTextPayload(dir, sampleText, useTimestampNaming: true, timestamp: ts, notifyShell: false);
                var t3 = ClipboardPasteFileService.TrySaveTextPayload(dir, sampleText, useTimestampNaming: true, timestamp: ts, notifyShell: false);
                Check(t2.Ok && t2.CreatedFileName == "文本_20261211_103045 (2).txt");
                Check(t3.Ok && t3.CreatedFileName == "文本_20261211_103045 (3).txt");

                // Clean naming mode (non-timestamp).
                var tc1 = ClipboardPasteFileService.TrySaveTextPayload(dir, "plain", useTimestampNaming: false, notifyShell: false);
                var tc2 = ClipboardPasteFileService.TrySaveTextPayload(dir, "plain2", useTimestampNaming: false, notifyShell: false);
                Check(tc1.Ok && tc1.CreatedFileName == "剪贴板文本.txt");
                Check(tc2.Ok && tc2.CreatedFileName == "剪贴板文本 (2).txt");

                // 16 MB text ceiling guard.
                var oversized = ClipboardPasteFileService.TrySaveTextPayload(dir, new string('A', ClipboardPasteFileService.MaxTextBytes + 1), useTimestampNaming: false, notifyShell: false);
                Check(!oversized.Ok && oversized.CreatedFileName == null, "Oversized >16 MB text must be rejected.");

                // 2. 32-bit Bgra32 all-zero-alpha DIB bug repair.
                byte[] allZeroAlphaPixels =
                {
                    0x10, 0x20, 0x30, 0x00,  0x40, 0x50, 0x60, 0x00,
                    0x70, 0x80, 0x90, 0x00,  0xA0, 0xB0, 0xC0, 0x00
                };
                BitmapSource zeroAlphaBmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, allZeroAlphaPixels, 8);
                var p1 = ClipboardPasteFileService.TrySaveBitmapPayload(dir, zeroAlphaBmp, useTimestampNaming: true, timestamp: ts, notifyShell: false);
                Check(p1.Ok && p1.CreatedFileName == "截图_20261211_103045.png");

                using (var fs = File.OpenRead(Path.Combine(dir, p1.CreatedFileName!)))
                {
                    var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource decoded = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                    byte[] outPixels = new byte[16];
                    decoded.CopyPixels(outPixels, 8, 0);
                    Check(outPixels[0] == 0x10 && outPixels[1] == 0x20 && outPixels[2] == 0x30 && outPixels[3] == 0xFF,
                        "All-zero-alpha 32-bit bitmap must be repaired to Alpha=255 while preserving RGB.");
                    Check(outPixels[7] == 0xFF && outPixels[11] == 0xFF && outPixels[15] == 0xFF);
                }

                // 3. Genuine partial transparency must NOT be overwritten + collision suffixing on PNG.
                byte[] partialAlphaPixels =
                {
                    0x10, 0x20, 0x30, 0x80,  0x40, 0x50, 0x60, 0x00,
                    0x70, 0x80, 0x90, 0xFF,  0xA0, 0xB0, 0xC0, 0x40
                };
                BitmapSource partialBmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, partialAlphaPixels, 8);
                var p2 = ClipboardPasteFileService.TrySaveBitmapPayload(dir, partialBmp, useTimestampNaming: false, notifyShell: false);
                var p3 = ClipboardPasteFileService.TrySaveBitmapPayload(dir, partialBmp, useTimestampNaming: false, notifyShell: false);
                Check(p2.Ok && p2.CreatedFileName == "剪贴板图片.png");
                Check(p3.Ok && p3.CreatedFileName == "剪贴板图片 (2).png");

                using (var fs = File.OpenRead(Path.Combine(dir, p2.CreatedFileName!)))
                {
                    var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource decoded = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                    byte[] outPixels = new byte[16];
                    decoded.CopyPixels(outPixels, 8, 0);
                    Check(outPixels[3] == 0x80 && outPixels[7] == 0x00 && outPixels[11] == 0xFF && outPixels[15] == 0x40,
                        "Genuine partial transparency must be preserved.");
                }

                // 4. Invalid raw PNG header rejected cleanly.
                var badPng = ClipboardPasteFileService.TrySaveRawPngPayload(dir, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, useTimestampNaming: false, notifyShell: false);
                Check(!badPng.Ok && badPng.CreatedFileName == null);
            });
            Test("AppConfig Step 2 settings and CustomShortcuts round-trip cleanly with IExtensibleDataObject and SettingsViewModel", () =>
            {
                string dir = MakeDirectory("config-step2-settings");
                string cfgPath = Path.Combine(dir, "config.json");
                const string json =
                    "{\n" +
                    "  \"Version\": 1,\n" +
                    "  \"BookmarksInitialized\": true,\n" +
                    "  \"ShowBookmarkBar\": false,\n" +
                    "  \"ShowPreviewPane\": false,\n" +
                    "  \"Bookmarks\": [],\n" +
                    "  \"OpenTabs\": [],\n" +
                    "  \"DefaultNewTabLocation\": \"Downloads\",\n" +
                    "  \"ReuseExistingFolderTab\": false,\n" +
                    "  \"EnableSearchCommandBarMorph\": false,\n" +
                    "  \"SearchInitialLimit\": 1000,\n" +
                    "  \"PreviewMarkdownDefaultRaw\": true,\n" +
                    "  \"UseTimestampPasteNaming\": false,\n" +
                    "  \"CustomShortcuts\": {\"pasteAsFile\": \"Ctrl+Alt+V\", \"copyPath\": \"\"},\n" +
                    "  \"FutureV11Setting\": \"preserve-me\",\n" +
                    "  \"FutureV11Nested\": {\"x\": 99}\n" +
                    "}";
                File.WriteAllText(cfgPath, json, new UTF8Encoding(false));

                AppConfig loaded = AppConfigService.Load(cfgPath);
                Check(loaded.DefaultNewTabLocation == AppConfig.DefaultNewTabLocationDownloads);
                Check(!loaded.ReuseExistingFolderTab);
                Check(!loaded.EnableSearchCommandBarMorph);
                Check(loaded.SearchInitialLimit == 1000);
                Check(loaded.PreviewMarkdownDefaultRaw);
                Check(!loaded.UseTimestampPasteNaming);
                Check(loaded.CustomShortcuts != null &&
                      loaded.CustomShortcuts["pasteAsFile"] == "Ctrl+Alt+V" &&
                      loaded.CustomShortcuts["copyPath"] == string.Empty);

                // Update via AppConfigStore & verify CreateSnapshot() + Flush() retain ExtensionData.
                string outPath = Path.Combine(dir, "updated.json");
                var store = new AppConfigStore(loaded, cfg => AppConfigService.Save(cfg, outPath));
                store.UpdateDefaultNewTabLocation("CurrentFolder");
                store.UpdateSearchInitialLimit(2500);
                store.UpdateSingleCustomShortcut(ShortcutConfigService.ActionFocusSearch, "Ctrl+K");

                AppConfig snapshot = store.CreateSnapshot();
                Check(typeof(AppConfig).GetProperty("ExtensionData")?.GetValue(snapshot) != null,
                    "AppConfigStore.CreateSnapshot must preserve ExtensionData.");
                Check(snapshot.DefaultNewTabLocation == AppConfig.DefaultNewTabLocationCurrentFolder && snapshot.SearchInitialLimit == 2500);

                string savedJson = File.ReadAllText(outPath, Encoding.UTF8);
                Check(Regex.IsMatch(savedJson, "\"FutureV11Setting\"\\s*:\\s*\"preserve-me\""),
                    "FutureV11Setting dropped after Step 2 AppConfigStore updates.");
                Check(Regex.IsMatch(savedJson, "\"FutureV11Nested\"\\s*:\\s*\\{[\\s\\S]*?\"x\"\\s*:\\s*99"),
                    "FutureV11Nested dropped after Step 2 AppConfigStore updates.");
                Check(Regex.IsMatch(savedJson, "\"focusSearch\"\\s*:\\s*\"Ctrl\\+K\""),
                    "CustomShortcuts simple dictionary entry did not persist.");

                AppConfig reloaded = AppConfigService.Load(outPath);
                Check(reloaded.DefaultNewTabLocation == AppConfig.DefaultNewTabLocationCurrentFolder);
                Check(reloaded.SearchInitialLimit == 2500);
                Check(reloaded.CustomShortcuts != null && reloaded.CustomShortcuts["focusSearch"] == "Ctrl+K");

                // Out-of-range normalization guards.
                Check(AppConfig.NormalizeDefaultNewTabLocation("UnknownPlace") == AppConfig.DefaultNewTabLocationThisPc);
                Check(AppConfig.NormalizeSearchInitialLimit(777) == 400);

                // SettingsViewModel live conflict detection & reset behavior.
                using (var vm = new SettingsViewModel(store))
                {
                    Check(vm.FileShortcutRows.Count == 4 && vm.TabShortcutRows.Count == 3);
                    vm.ToggleShortcutRecording(ShortcutConfigService.ActionPasteAsFile);
                    Check(vm.RecordingActionId == ShortcutConfigService.ActionPasteAsFile);
                    Check(!vm.TryCommitRecordedShortcut("Ctrl+K") && vm.HasShortcutConflict,
                        "SettingsViewModel must reject shortcut conflicting with focusSearch.");
                    Check(vm.TryCommitRecordedShortcut("Ctrl+Alt+P") && !vm.HasShortcutConflict);
                    Check(ShortcutConfigService.GetEffectiveGestureText(ShortcutConfigService.ActionPasteAsFile, store.CustomShortcuts) == "Ctrl+Alt+P");
                    vm.ResetAllShortcuts();
                    Check(store.CustomShortcuts == null);
                }

                Type legacyType = typeof(LeafTab.App).Assembly.GetType("LeafTab.Shared.LegacyConfigFile")!;
                MethodInfo hasFormat = legacyType.GetMethod("HasLeafTabFormat", BindingFlags.NonPublic | BindingFlags.Static)!;
                Check((bool)hasFormat.Invoke(null, new object[] { outPath })!, "Step 2 AppConfig JSON broke LegacyConfigFile recognition.");
            });
        }
    }
}
