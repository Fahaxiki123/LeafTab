using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeafTab.Controls;
using LeafTab.Interop;
using LeafTab.Models;
using LeafTab.Services;
using LeafTab.Views;

namespace LeafTab.RegressionTests
{
    internal static partial class Program
    {
        private static readonly BindingFlags WindowPrivate = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void RunWindowAndPreviewFixTests()
        {
            Test("A slow network preview renders a timeout card only for the current selection", () => WithReviewWindow(window => RunWindowTask(async () =>
            {
                const string path = @"\\fixture\share\report.txt";
                WindowField("_showPreviewPane").SetValue(window, true);
                FieldInfo current = WindowField("_currentPreviewData");
                int version = (int)WindowField("_previewRequestVersion").GetValue(window)!;
                var selection = new CancellationTokenSource();
                CancellationToken selectionToken = selection.Token;
                CancellationToken readToken = default;
                var pending = new TaskCompletionSource<FilePreviewData>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    await window.LoadAndRenderSingleItemPreviewAsync(path, "report.txt", false, version, selection,
                        token => { readToken = token; return pending.Task; }, remoteTimeoutMs: 20);
                    var card = (FilePreviewData?)current.GetValue(window);
                    Check(card?.FilePath == path && card.StatusMessage.Contains("网络路径响应较慢"));
                    Check(!selectionToken.IsCancellationRequested && readToken.WaitHandle.WaitOne(0));
                }
                finally { pending.TrySetResult(new FilePreviewData()); }

                object? previous = current.GetValue(window);
                var nextSelection = new CancellationTokenSource();
                var nextRead = new TaskCompletionSource<FilePreviewData>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken nextReadToken = default;
                try
                {
                    WindowField("_previewLoadCts").SetValue(window, nextSelection);
                    Task stale = window.LoadAndRenderSingleItemPreviewAsync(path, "report.txt", false, version, nextSelection,
                        token => { nextReadToken = token; return nextRead.Task; });
                    WindowMethod("CancelPendingPreviewLoad").Invoke(window, null);
                    await stale;
                    Check(nextReadToken.IsCancellationRequested);
                    nextRead.SetException(new IOException("The canceled read finished late."));
                    Check(ReferenceEquals(previous, current.GetValue(window)));
                }
                finally { nextRead.TrySetResult(new FilePreviewData()); }
            })));
            Test("A retiring STA exits whether its last callback finished before or after retirement", () =>
            {
                foreach (bool finishFirst in new[] { true, false })
                {
                    var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var worker = new PidlManager.ShellStaLane.LaneWorker("retirement regression", _ => exited.TrySetResult(true));
                    Dispatcher dispatcher = worker.EnsureDispatcher();
                    try
                    {
                        if (finishFirst) finished.SetResult(true);
                        Check(worker.TryRetireAfter(finished.Task));
                        if (!finishFirst)
                        {
                            dispatcher.Invoke(new Action(() => Check(!dispatcher.HasShutdownStarted)));
                            finished.SetResult(true);
                        }
                        Check(exited.Task.Wait(3000), "Retired worker did not exit.");
                    }
                    finally
                    {
                        finished.TrySetResult(true);
                        if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    }
                }
            });
            Test("A Shell error after a child PIDL is reported instead of ending the folder listing", () =>
            {
                const int denied = unchecked((int)0x80070005);
                var interrupted = new FolderEnumeratorStub(denied);
                Check(PidlManager.NextChildPidl(interrupted) == new IntPtr(1));
                bool failed = false;
                try { PidlManager.NextChildPidl(interrupted); }
                catch (Exception ex) when (ex.HResult == denied) { failed = true; }
                Check(failed, "The Shell enumeration failure was swallowed.");
                var complete = new FolderEnumeratorStub(ShellConstants.S_FALSE);
                Check(PidlManager.NextChildPidl(complete) == new IntPtr(1));
                Check(PidlManager.NextChildPidl(complete) == IntPtr.Zero);
            });
            Test("A full-length plain Markdown paragraph parses within the preview budget", () =>
            {
                string paragraph = new string('a', FilePreviewService.MaxTextPreviewBytes);
                FilePreviewService.ParseMarkdownStructure("warmup");
                var timer = Stopwatch.StartNew();
                MarkdownParsedDocument document = FilePreviewService.ParseMarkdownStructure(paragraph);
                timer.Stop();
                Check(((MdParagraphBlock)document.Blocks.Single()).Inlines.Single().Text == paragraph);
                Check(timer.ElapsedMilliseconds < 1500, "Parsing plain Markdown took " + timer.ElapsedMilliseconds + " ms");
            });
            Test("Pathological Markdown punctuation inputs parse in linear time without OOM", () =>
            {
                string[] inputs =
                {
                    new string('<', FilePreviewService.MaxTextPreviewBytes - 1) + ">",
                    string.Concat(Enumerable.Repeat(" * ", 32000)),
                    new string('[', 40000) + "](https://example.com)",
                    string.Concat(Enumerable.Repeat("**a ", 20000)) + string.Concat(Enumerable.Repeat("~~a ", 20000))
                };
                foreach (string input in inputs)
                {
                    var sw = Stopwatch.StartNew();
                    MarkdownParsedDocument parsed = FilePreviewService.ParseMarkdownStructure(input);
                    sw.Stop();
                    Check(parsed.Blocks.Length >= 1);
                    Check(sw.ElapsedMilliseconds < 1500, "Pathological Markdown took " + sw.ElapsedMilliseconds + " ms");
                }
                FlowDocument semantic = FilePreviewService.BuildMarkdownDocument("a * b * c and *em* and <https://example.com>");
                var para = semantic.Blocks.OfType<Paragraph>().Single();
                Check(para.Inlines.OfType<Hyperlink>().Count() == 1);
                Check(para.Inlines.OfType<Span>().Any(s => s.FontStyle == FontStyles.Italic));
            });
            Test("Rapid preview cancellation does not log ObjectDisposedException and click rejects stale data", () => RunWindowTask(async () =>
            {
                var window = new MainWindow(true, true);
                try
                {
                    string folder = MakeDirectory("preview-cts-guard");
                    string fileA = Path.Combine(folder, "a.txt");
                    string fileB = Path.Combine(folder, "b.txt");
                    File.WriteAllText(fileA, "alpha");
                    File.WriteAllText(fileB, "beta");

                    WindowField("_showPreviewPane").SetValue(window, true);
                    MethodInfo refresh = WindowMethod("RefreshPreviewPaneForSelection");
                    MethodInfo cancel = WindowMethod("CancelPendingPreviewLoad");
                    for (int i = 0; i < 16; i++)
                    {
                        string path = (i & 1) == 0 ? fileA : fileB;
                        refresh.Invoke(window, new object[] { new SelectionStatusInfo(2, 1, 5, true), (path, Path.GetFileName(path), false) });
                        cancel.Invoke(window, null);
                    }
                    await Task.Delay(120);

                    string logDir = Path.Combine(Root, "logs");
                    if (Directory.Exists(logDir))
                    {
                        foreach (string logFile in Directory.GetFiles(logDir))
                            Check(!File.ReadAllText(logFile).Contains("preview-load-failed"), "Unexpected preview-load-failed logged during cancellation.");
                    }

                    // 切换为空选择并校验 PreviewOpenDefaultButton_Click 在更新选区后拒绝执行陈旧动作
                    ExplorerTabItem tab = window.OpenNewThisPcTab();
                    WindowField("_selectedTab").SetValue(window, tab);
                    var stale = new FilePreviewData
                    {
                        Kind = FilePreviewKind.MetadataCard,
                        FilePath = Path.Combine(folder, "missing-never-launch.exe"),
                        CanOpenWithDefaultApp = true
                    };
                    WindowField("_lastPreviewSelectionKey").SetValue(window, "ONE|stale|stale|False");
                    WindowField("_currentPreviewData").SetValue(window, stale);
                    WindowMethod("PreviewOpenDefaultButton_Click").Invoke(window, new object?[] { window, new RoutedEventArgs() });
                    Check(WindowField("_currentPreviewData").GetValue(window) == null);
                }
                finally { window.PrepareForForceExit(); window.Close(); }
            }));
            Test("Breadcrumb lane stays responsive after canceled slow work, enforces cap, and handles concurrent close", () => WithReviewWindow(window => RunWindowTask(async () =>
            {
                string folder = MakeDirectory("breadcrumb-lane-cap");
                for (int i = 0; i < 6; i++) Directory.CreateDirectory(Path.Combine(folder, "dir-" + i));
                IntPtr pidl = PidlManager.TryParseLocalOrShellFast(folder);
                try
                {
                    using var slowCts = new CancellationTokenSource();
                    var slowSw = Stopwatch.StartNew();
                    Task slowTask = PidlManager.RunBreadcrumbFolderLaneAsync(_ =>
                    {
                        Thread.Sleep(2000);
                        return 1;
                    }, slowCts.Token, timeoutMs: 8000);
                    slowCts.Cancel();
                    bool canceled = false;
                    try { await slowTask; }
                    catch (OperationCanceledException) { canceled = true; }
                    slowSw.Stop();
                    Check(canceled && slowSw.ElapsedMilliseconds < 800, "Canceled breadcrumb lane took too long: " + slowSw.ElapsedMilliseconds + " ms");

                    var fastSw = Stopwatch.StartNew();
                    BreadcrumbChildrenResult truncated = await PidlManager.GetChildFoldersResultAsync(PidlManager.ToBytes(pidl), CancellationToken.None, maxCount: 5);
                    fastSw.Stop();
                    Check(truncated.IsTruncated && truncated.Children.Count == 5);
                    Check(fastSw.ElapsedMilliseconds < 1500, "Breadcrumb lane stayed blocked behind retired worker.");

                    var menu = new ContextMenu();
                    using var lifetime = new CancellationTokenSource();
                    CancellationToken lifetimeToken = lifetime.Token;
                    WindowMethod("ShowBreadcrumbFolderPagesCore").Invoke(window, new object?[] { menu, truncated.Children, lifetimeToken, true, null, null });
                    Check(menu.Items.Count == 6 && ((MenuItem)menu.Items[5]).Header.ToString()!.Contains("已达安全上限"));
                    await Task.Delay(50);
                    lifetime.Dispose();
                    // 即使外部 CTS 已被释放，ShowBreadcrumbFolderPagesCore 进入 CreateLinkedTokenSource 也必须安全吞掉 ObjectDisposedException
                    WindowMethod("ShowBreadcrumbFolderPagesCore").Invoke(window, new object?[] { menu, truncated.Children, lifetimeToken, true, null, null });
                }
                finally { PidlManager.Free(ref pidl); }
            })));
            Test("Changing the preview selection immediately revokes the previous file action", () => RunWindowTask(async () =>
            {
                var window = new MainWindow(true, true);
                try
                {
                    string folder = MakeDirectory("preview-action");
                    string next = Path.Combine(folder, "new.txt");
                    File.WriteAllText(next, "new content");
                    var previous = new FilePreviewData { Kind = FilePreviewKind.MetadataCard, FilePath = Path.Combine(folder, "old.pdf"), CanOpenWithDefaultApp = true };
                    WindowField("_showPreviewPane").SetValue(window, true);
                    FieldInfo current = WindowField("_currentPreviewData");
                    current.SetValue(window, previous);
                    WindowMethod("RenderLoadedPreviewData").Invoke(window, new object?[] { previous, null });
                    var action = (Button)window.FindName("PreviewOpenDefaultButton");
                    Check(action.Visibility == Visibility.Visible);
                    WindowMethod("RefreshPreviewPaneForSelection").Invoke(window, new object[]
                    {
                        new SelectionStatusInfo(2, 1, 0, false), (next, "new.txt", false)
                    });
                    Check(!ReferenceEquals(current.GetValue(window), previous) && action.Visibility == Visibility.Collapsed);
                    for (int i = 0; i < 200 && current.GetValue(window) == null; i++) await Task.Delay(10);
                    Check(current.GetValue(window) is FilePreviewData loaded && loaded.FilePath == next && loaded.TextContent == "new content");
                }
                finally { window.PrepareForForceExit(); window.Close(); }
            }));
            Test("Breadcrumb menus include every sorted child and load icons only for the requested page", () => WithReviewWindow(window =>
            {
                string folder = MakeDirectory("breadcrumb-pages");
                for (int i = 82; i >= 0; i--) Directory.CreateDirectory(Path.Combine(folder, "folder-" + i.ToString("D2")));
                File.WriteAllText(Path.Combine(folder, "not-a-folder.txt"), "");
                IntPtr pidl = PidlManager.TryParseLocalOrShellFast(folder);
                try
                {
                    var children = PidlManager.GetChildFoldersAsync(PidlManager.ToBytes(pidl), CancellationToken.None).GetAwaiter().GetResult();
                    Check(children.Count == 83 && children[0].Title == "folder-00" && children[82].Title == "folder-82");
                    Check(children.All(child => child.Icon == null));
                    var icons = PidlManager.GetChildFolderIconsAsync(children.GetRange(80, 3), CancellationToken.None).GetAwaiter().GetResult();
                    Check(icons.Length == 3 && icons.All(icon => icon?.IsFrozen == true));
                    using var lifetime = new CancellationTokenSource();
                    try
                    {
                        var menu = new ContextMenu();
                        WindowMethod("ShowBreadcrumbFolderPages").Invoke(window, new object[] { menu, children, lifetime.Token });
                        Check(menu.Items.Count == 81);
                        ((MenuItem)menu.Items[80]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        Check(menu.Items.Count == 4 && ((MenuItem)menu.Items[3]).Header.Equals("folder-82"));
                        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        Check(menu.Items.Count == 81 && ((MenuItem)menu.Items[0]).Header.Equals("folder-00"));
                    }
                    finally { lifetime.Cancel(); }
                }
                finally { PidlManager.Free(ref pidl); }
            }));
            Test("Address completion and Shell parsing accept both forms of a fixture path", () =>
            {
                string parent = MakeDirectory("address path with spaces");
                string child = Directory.CreateDirectory(Path.Combine(parent, "Folder With Spaces")).FullName;
                foreach (string input in new[] { parent, TryGetShortTestPath(parent) ?? parent }.Distinct())
                {
                    var matches = QuickLaunchAndInstallService.BuildAddressSuggestions(Path.Combine(input, "Folder With"), false, Array.Empty<string>(), Array.Empty<string>(), 12);
                    Check(matches.Any(item => Path.GetFullPath(item.InsertText).TrimEnd('\\') == child));
                    IntPtr parsed = PidlManager.TryParseLocalOrShellFast(Path.Combine(input, "Folder With Spaces"));
                    IntPtr expected = PidlManager.TryParseLocalOrShellFast(child);
                    try { Check(parsed != IntPtr.Zero && PidlManager.AreEqual(expected, parsed)); }
                    finally { PidlManager.Free(ref parsed); PidlManager.Free(ref expected); }
                }
            });
            Test("Markdown code spans retain embedded backticks and unmatched delimiters", () =>
            {
                FlowDocument doc = FilePreviewService.BuildMarkdownDocument("``foo ` bar`` and ` x ` and ``unclosed");
                Check(new TextRange(doc.ContentStart, doc.ContentEnd).Text.TrimEnd() == "foo ` bar and x and ``unclosed");
                Check(doc.Blocks.OfType<Paragraph>().Single().Inlines.OfType<Span>().Count() == 2);
            });
            Test("Markdown links accept titles and angle destinations without opening title text", () =>
            {
                FlowDocument doc = FilePreviewService.BuildMarkdownDocument(
                    "[site](https://example.com \"title (extra)\") [two]( <https://example.com/a(b> 'caption') <https://example.com/three>");
                var links = doc.Blocks.OfType<Paragraph>().Single().Inlines.OfType<Hyperlink>().ToArray();
                Check(links.Length == 3);
                Check((string)links[0].ToolTip == "https://example.com/" &&
                    (string)links[1].ToolTip == "https://example.com/a(b" &&
                    (string)links[2].ToolTip == "https://example.com/three");
            });
            Test("Unsupported Markdown link destinations retain formatted labels as inert text", () =>
            {
                FlowDocument doc = FilePreviewService.BuildMarkdownDocument("[**bold** and `code`](#anchor)");
                var paragraph = doc.Blocks.OfType<Paragraph>().Single();
                Check(new TextRange(doc.ContentStart, doc.ContentEnd).Text.TrimEnd() == "bold and code");
                Check(!paragraph.Inlines.OfType<Hyperlink>().Any());
                Check(paragraph.Inlines.OfType<Span>().Any(s => s.FontWeight.ToOpenTypeWeight() > FontWeights.Normal.ToOpenTypeWeight()));
            });
            Test("Image preview applies all eight EXIF transforms without changing file pixels", () =>
            {
                string folder = MakeDirectory("exif-orientation");
                byte[] pixels = new byte[3 * 2 * 4];
                for (int i = 0; i < 6; i++) { pixels[i * 4] = (byte)(i + 1); pixels[i * 4 + 3] = 255; }
                var source = BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 12);
                byte[][] expected = {
                    new byte[] { 1,2,3,4,5,6 }, new byte[] { 3,2,1,6,5,4 },
                    new byte[] { 6,5,4,3,2,1 }, new byte[] { 4,5,6,1,2,3 },
                    new byte[] { 1,4,2,5,3,6 }, new byte[] { 4,1,5,2,6,3 },
                    new byte[] { 6,3,5,2,4,1 }, new byte[] { 3,6,2,5,1,4 }
                };
                for (ushort orientation = 1; orientation <= 8; orientation++)
                {
                    var metadata = new BitmapMetadata("tiff");
                    metadata.SetQuery("/ifd/{ushort=274}", orientation);
                    var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.None };
                    encoder.Frames.Add(BitmapFrame.Create(source, null, metadata, null));
                    string path = Path.Combine(folder, orientation + ".tif");
                    using (var output = File.Create(path)) encoder.Save(output);
                    var data = FilePreviewService.LoadPreviewAsync(path, null, false).GetAwaiter().GetResult();
                    Check(data.Image != null, "TIFF decode failed for orientation " + orientation);
                    int width = orientation < 5 ? 3 : 2, height = orientation < 5 ? 2 : 3;
                    Check(data.ImagePixelWidth == width && data.ImagePixelHeight == height);
                    var converted = new FormatConvertedBitmap(data.Image!, PixelFormats.Bgra32, null, 0);
                    byte[] result = new byte[24];
                    converted.CopyPixels(result, width * 4, 0);
                    Check(Enumerable.Range(0, 6).Select(i => result[i * 4]).SequenceEqual(expected[orientation - 1]),
                        "Wrong pixel orientation " + orientation);
                    File.Delete(path); // The preview must not retain the source handle.
                }
            });
            Test("Closing address edit cancels navigation and hides its pending UI", () => WithReviewWindow(win =>
            {
                var cancellation = new CancellationTokenSource();
                WindowField("_addressParseCts").SetValue(win, cancellation);
                ((FrameworkElement)win.FindName("AddressBusyIndicator")).Visibility = Visibility.Visible;
                win.ExitAddressEditMode();
                Check(cancellation.IsCancellationRequested);
                Check(((FrameworkElement)win.FindName("AddressBusyIndicator")).Visibility == Visibility.Collapsed);
            }));
            Test("A late native interaction cannot close a newly opened address editor", () => WithReviewWindow(win =>
            {
                ExplorerTabItem tab = win.OpenNewThisPcTab();
                var edit = (FrameworkElement)win.FindName("AddressEditGrid");
                edit.Visibility = Visibility.Visible;
                var cancellation = new CancellationTokenSource();
                WindowField("_addressParseCts").SetValue(win, cancellation);
                var pendingInteraction = (EventHandler)typeof(LeafTab.Controls.ExplorerBrowserHost)
                    .GetField("ViewInteractionOccurred", WindowPrivate)!.GetValue(tab.BrowserHost)!;
                pendingInteraction(tab.BrowserHost, EventArgs.Empty);
                Check(edit.Visibility == Visibility.Visible && !cancellation.IsCancellationRequested);
            }));
            Test("Address completion awaits new suggestions and never applies a stale folder", () => RunWindowTask(async () =>
            {
                EnsureFocusTestApplication();
                var win = new MainWindow(true, true);
                try
                {
                    string folder = MakeDirectory("address-completion-current");
                    string target = Path.Combine(folder, "new-target");
                    Directory.CreateDirectory(target);
                    ((FrameworkElement)win.FindName("AddressEditGrid")).Visibility = Visibility.Visible;
                    var text = (TextBox)win.FindName("AddressTextBox");
                    text.Text = Path.Combine(folder, "new-");
                    ((ListBox)win.FindName("AddressSuggestListBox")).ItemsSource = new[] {
                        new AddressSuggestionItem { InsertText = Path.Combine(folder, "old-wrong-folder") }
                    };
                    await (Task)WindowMethod("ApplyAddressSuggestionAsync").Invoke(win, new object[] { Key.Tab, false })!;
                    Check(text.Text == target + "\\", "Applied stale suggestion: " + text.Text);
                    text.Text = Path.Combine(folder, "missing-");
                    WindowMethod("RefreshAddressSuggestions").Invoke(win, new object[] { false });
                    Task pending = (Task)WindowMethod("ApplyAddressSuggestionAsync").Invoke(win, new object[] { Key.Tab, false })!;
                    win.ExitAddressEditMode();
                    await pending;
                    Check(text.Text.EndsWith("missing-"), "Completion changed text after editing was cancelled.");
                    ((FrameworkElement)win.FindName("AddressEditGrid")).Visibility = Visibility.Visible;
                    var bookmarks = (System.Collections.ObjectModel.ObservableCollection<BookmarkItemViewModel>)WindowField("_bookmarks").GetValue(win)!;
                    bookmarks.Add(new BookmarkItemViewModel { Title = "此电脑", TargetPath = "此电脑" });
                    text.Text = string.Empty;
                    WindowMethod("RefreshAddressSuggestions").Invoke(win, new object[] { true });
                    await (Task)WindowMethod("ApplyAddressSuggestionAsync").Invoke(win, new object[] { Key.Tab, false })!;
                    Check(text.Text == "此电脑", "A virtual folder alias acquired a filesystem separator.");
                }
                finally { win.PrepareForForceExit(); win.Close(); }
            }));
            Test("Folder navigation cancels queued search and clears its text", () => WithReviewWindow(win =>
            {
                IntPtr pidl = PidlManager.CreateThisPcPidl();
                using var tab = new ExplorerTabItem(pidl);
                PidlManager.Free(ref pidl);
                WindowField("_selectedTab").SetValue(win, tab);
                WindowField("_pendingSearchTab").SetValue(win, tab);
                tab.SearchQuery = "old-query";
                WindowMethod("SetSearchBoxTextSilently").Invoke(win, new object[] { "old-query" });
                var timer = (DispatcherTimer)WindowField("_searchDebounceTimer").GetValue(win)!;
                timer.Start();
                WindowMethod("CancelSearchForNavigation").Invoke(win, new object[] { tab });
                Check(!timer.IsEnabled && WindowField("_pendingSearchTab").GetValue(win) == null);
                Check(tab.SearchQuery == "" && ((TextBox)win.FindName("SearchTextBox")).Text == "");
                WindowField("_selectedTab").SetValue(win, null);
            }));
            Test("Preview pane recovers its preferred width after narrowing the window", () => WithReviewWindow(win =>
            {
                WindowField("_showPreviewPane").SetValue(win, true);
                WindowField("_previewPaneWidthDip").SetValue(win, 600.0);
                WindowMethod("ApplyPreviewPaneLayout").Invoke(win, null);
                var column = (ColumnDefinition)win.FindName("PreviewPaneColumn");
                foreach (double width in new[] { 720.0, 1160.0 })
                {
                    win.Width = width;
                    Type infoType = typeof(UIElement).Assembly.GetType("System.Windows.SizeChangedInfo")!;
                    object info = infoType.GetConstructors(WindowPrivate | BindingFlags.Public).Single()
                        .Invoke(new object[] { win, new Size(1160, 740), true, false });
                    var args = (SizeChangedEventArgs)typeof(SizeChangedEventArgs).GetConstructors(WindowPrivate).Single()
                        .Invoke(new[] { (object)win, info });
                    args.RoutedEvent = FrameworkElement.SizeChangedEvent;
                    win.RaiseEvent(args);
                    Check(column.Width.Value == (width == 720 ? 390 : 600));
                }
                Check(win.PreviewPaneWidthDip == 600);
            }));
            Test("HTML preview builds a safe summary card with entities, malformed guards, and on-demand source toggle", () =>
            {
                string folder = MakeDirectory("preview-html-summary");
                string htmlPath = Path.Combine(folder, "landing.html");
                string longMinifiedLine = "<div data-payload=\"" + new string('x', 2000) + "\">ok</div>";
                string htmlDoc =
                    "<!DOCTYPE html>\n" +
                    "<html><head>\n" +
                    "<!-- <title>Commented Title</title> <meta name=\"description\" content=\"Commented Desc\"> -->\n" +
                    "<script>var fake = '<title>Script Title</title><meta name=\"description\" content=\"Script Desc\">';</script>\n" +
                    "<style>/* <title>Style Title</title> */</style>\n" +
                    "<title>  LeafTab &mdash; <b>Fast</b> &amp; Safe &lt;Explorer&gt; &#x4E2D;&#x6587;  </title>\n" +
                    "<meta content='A > B &quot;tabbed&quot; &amp; <i>clean</i> preview!' name=description />\n" +
                    "</head><body>\n" +
                    longMinifiedLine + "\n" +
                    "</body></html>";
                File.WriteAllText(htmlPath, htmlDoc, new UTF8Encoding(false));

                FilePreviewData data = FilePreviewService.LoadPreviewAsync(htmlPath, "landing.html", false, "HTML 文档", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(data.Kind == FilePreviewKind.HtmlSummary, $"Expected HtmlSummary, got {data.Kind}");
                Check(data.CanOpenWithDefaultApp && data.OpenDefaultActionLabel == "在浏览器中打开");
                Check(data.HtmlPageTitle == "LeafTab — Fast & Safe <Explorer> 中文", $"Unexpected title: '{data.HtmlPageTitle}'");
                Check(data.HtmlMetaDescription == "A > B \"tabbed\" & clean preview!", $"Unexpected desc: '{data.HtmlMetaDescription}'");
                Check(data.MetadataRows.Any(r => r.Label == "网页标题" && r.Value == data.HtmlPageTitle));
                Check(data.MetadataRows.Any(r => r.Label == "简介" && r.Value == data.HtmlMetaDescription));
                Check(data.MetadataRows.Any(r => r.Label == "大小"));
                Check(data.MetadataRows.Any(r => r.Label == "修改时间"));
                Check(data.MetadataRows.Any(r => r.Label == "路径" && r.Value == htmlPath));
                Check(data.HasLongLineTruncation, "Expected minified HTML body line to be capped for safe source preview.");
                foreach (string line in data.FullDisplayText.Split('\n'))
                {
                    Check(line.Length <= FilePreviewService.MaxPreviewDisplayLineLength + FilePreviewService.TruncatedSingleLineSuffix.Length,
                        $"HTML source line exceeded safe display cap: {line.Length}");
                }
                Check(data.FullDisplayText.Contains(FilePreviewService.TruncatedSingleLineSuffix));

                // .htm with no description, malformed unclosed <title>, and >32 KB late <title> beyond scan window
                string htmPath = Path.Combine(folder, "late.htm");
                string beyond32Kb = new string(' ', FilePreviewService.MaxHtmlSummaryScanBytes + 64) + "<title>TooLate</title>";
                File.WriteAllText(htmPath, beyond32Kb, new UTF8Encoding(false));
                FilePreviewData lateData = FilePreviewService.LoadPreviewAsync(htmPath, "late.htm", false, "HTML 文档", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(lateData.Kind == FilePreviewKind.HtmlSummary);
                Check(string.IsNullOrEmpty(lateData.HtmlPageTitle), "Scanner must not scan past 32 KB ceiling.");
                Check(lateData.MetadataRows.Any(r => r.Label == "网页标题" && r.Value == "（未声明标题）"));
                Check(!lateData.MetadataRows.Any(r => r.Label == "简介"), "Missing description row should be omitted.");

                // Pathological malformed input must execute in linear time without backtracking or exceptions
                var sw = Stopwatch.StartNew();
                HtmlSummaryMetadata pathological = FilePreviewService.ExtractHtmlSummaryMetadata(new string('<', FilePreviewService.MaxHtmlSummaryScanBytes) + "<title>Unclosed");
                sw.Stop();
                Check(sw.ElapsedMilliseconds < 500, $"Pathological HTML scan took {sw.ElapsedMilliseconds} ms");
                Check(pathological.Title == string.Empty);

                HtmlSummaryMetadata unclosed = FilePreviewService.ExtractHtmlSummaryMetadata("<head><title>Recovered &amp; Safe<meta name='description' content='Short'></head>");
                Check(unclosed.Title == "Recovered & Safe", $"Unexpected unclosed title: '{unclosed.Title}'");
                Check(unclosed.Description == "Short", $"Unexpected desc after unclosed title: '{unclosed.Description}'");

                // UI rendering and on-demand source toggle verification
                WithReviewWindow(win =>
                {
                    WindowField("_showPreviewPane").SetValue(win, true);
                    WindowField("_currentPreviewData").SetValue(win, data);
                    WindowMethod("RenderLoadedPreviewData").Invoke(win, new object?[] { data, null });

                    var openBtn = (Button)win.FindName("PreviewOpenDefaultButton");
                    var toggleBtn = (Button)win.FindName("PreviewRawToggleButton");
                    var metaScroll = (UIElement)win.FindName("PreviewMetadataScroll");
                    var textBox = (TextBox)win.FindName("PreviewTextBox");

                    Check(metaScroll.Visibility == Visibility.Visible && textBox.Visibility == Visibility.Collapsed);
                    Check(openBtn.Visibility == Visibility.Visible && Equals(openBtn.Content, "在浏览器中打开"));
                    Check(toggleBtn.Visibility == Visibility.Visible && Equals(toggleBtn.Content, "源码"));

                    WindowMethod("PreviewRawToggleButton_Click").Invoke(win, new object?[] { toggleBtn, new RoutedEventArgs() });
                    Check(textBox.Visibility == Visibility.Visible && metaScroll.Visibility == Visibility.Collapsed);
                    Check(!textBox.IsUndoEnabled, "PreviewTextBox must disable undo buffer.");
                    Check(Equals(toggleBtn.Content, "摘要"));
                    Check(textBox.Text == data.FullDisplayText);

                    WindowMethod("PreviewRawToggleButton_Click").Invoke(win, new object?[] { toggleBtn, new RoutedEventArgs() });
                    Check(metaScroll.Visibility == Visibility.Visible && textBox.Visibility == Visibility.Collapsed);
                    Check(Equals(toggleBtn.Content, "源码"));
                });
            });
            Test("Text preview caps minified single lines and separates fast initial slice from full 96 KB expansion", () =>
            {
                string folder = MakeDirectory("preview-text-fast-slice");

                // 1. Single-line minified JSON (> 512 chars) with UTF-16 surrogate pair straddling the 512-char boundary
                string minifiedPath = Path.Combine(folder, "bundle.min.json");
                string surrogateBoundaryLine = new string('a', FilePreviewService.MaxPreviewDisplayLineLength - 1) + "\U0001F680" + new string('z', 4000);
                File.WriteAllText(minifiedPath, surrogateBoundaryLine, new UTF8Encoding(false));

                FilePreviewData minData = FilePreviewService.LoadPreviewAsync(minifiedPath, "bundle.min.json", false, "JSON 文件", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(minData.Kind == FilePreviewKind.Text);
                Check(minData.HasLongLineTruncation && minData.TruncatedLineCount == 1);
                Check(!minData.CanExpandTextPreview, "Single capped line has no extra lines to expand.");
                Check(minData.InitialDisplayText == minData.FullDisplayText);
                Check(minData.InitialDisplayText.EndsWith(FilePreviewService.TruncatedSingleLineSuffix, StringComparison.Ordinal));
                string prefix = minData.InitialDisplayText.Substring(0, minData.InitialDisplayText.Length - FilePreviewService.TruncatedSingleLineSuffix.Length);
                Check(prefix.Length == FilePreviewService.MaxPreviewDisplayLineLength - 1 && !char.IsHighSurrogate(prefix[prefix.Length - 1]),
                    "Surrogate pair straddling 512-char cap must not be split into an orphan high surrogate.");

                // 2. Large multi-line text (~120 KB, 500 lines x ~250 chars): fast initial slice <= 16 KB / 200 lines, full bounded at 96 KB
                string largeLogPath = Path.Combine(folder, "server.log");
                var logSb = new StringBuilder();
                for (int i = 0; i < 500; i++)
                {
                    logSb.Append("LINE-").Append(i.ToString("D4")).Append(':').Append('x', 240).Append('\n');
                }
                File.WriteAllText(largeLogPath, logSb.ToString(), new UTF8Encoding(false));

                FilePreviewData largeData = FilePreviewService.LoadPreviewAsync(largeLogPath, "server.log", false, "日志文件", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(largeData.Kind == FilePreviewKind.Text);
                Check(largeData.IsTruncated, "File > 96 KB should report IsTruncated.");
                Check(largeData.CanExpandTextPreview, "Expected fast slice to allow expanding to full 96 KB display.");
                Check(largeData.InitialDisplayText.Length <= FilePreviewService.InitialFastTextPreviewChars,
                    $"Initial fast slice exceeded 16 KB char ceiling: {largeData.InitialDisplayText.Length}");
                Check(largeData.InitialDisplayLines <= FilePreviewService.InitialFastTextPreviewLines);
                Check(largeData.FullDisplayText.Length > largeData.InitialDisplayText.Length);
                Check(largeData.FullDisplayText.StartsWith(largeData.InitialDisplayText, StringComparison.Ordinal));

                // 3. Multi-line text hitting the 200-line ceiling before 16 KB chars
                string manyShortLinesPath = Path.Combine(folder, "lines.txt");
                var shortSb = new StringBuilder();
                for (int i = 0; i < 320; i++) shortSb.Append("row-").Append(i).Append('\n');
                File.WriteAllText(manyShortLinesPath, shortSb.ToString(), new UTF8Encoding(false));
                FilePreviewData shortLinesData = FilePreviewService.LoadPreviewAsync(manyShortLinesPath, "lines.txt", false, "文本文档", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(shortLinesData.CanExpandTextPreview);
                Check(shortLinesData.InitialDisplayLines == FilePreviewService.InitialFastTextPreviewLines);
                Check(shortLinesData.TotalDisplayLines == 320);
                Check(!shortLinesData.IsTruncated);

                // 4. UI toggle switches PreviewTextBox between fast initial slice and full 96 KB safe preview
                WithReviewWindow(win =>
                {
                    WindowField("_showPreviewPane").SetValue(win, true);
                    WindowField("_currentPreviewData").SetValue(win, largeData);
                    WindowMethod("RenderLoadedPreviewData").Invoke(win, new object?[] { largeData, null });

                    var textBox = (TextBox)win.FindName("PreviewTextBox");
                    var toggleBtn = (Button)win.FindName("PreviewRawToggleButton");
                    Check(!textBox.IsUndoEnabled);
                    Check(textBox.Text == largeData.InitialDisplayText);
                    Check(toggleBtn.Visibility == Visibility.Visible && Equals(toggleBtn.Content, "完整预览"));

                    WindowMethod("PreviewRawToggleButton_Click").Invoke(win, new object?[] { toggleBtn, new RoutedEventArgs() });
                    Check(textBox.Text == largeData.FullDisplayText);
                    Check(Equals(toggleBtn.Content, "精简预览"));

                    WindowMethod("PreviewRawToggleButton_Click").Invoke(win, new object?[] { toggleBtn, new RoutedEventArgs() });
                    Check(textBox.Text == largeData.InitialDisplayText);
                    Check(Equals(toggleBtn.Content, "完整预览"));
                });
            });
            Test("Preview LRU cache enforces 12-entry LRU eviction, kind isolation, and invalidation on mtime or size change", () => RunWindowTask(async () =>
            {
                // 1. Direct LRU capacity, promotion, and Kind-key isolation checks
                var lru = new PreviewLruCache(12);
                var keys = new FilePreviewCacheKey[13];
                for (int i = 0; i < 12; i++)
                {
                    keys[i] = new FilePreviewCacheKey($@"C:\fixture\f{i}.txt", 1000 + i, 100 + i, FilePreviewKind.Text);
                    lru.Put(keys[i], new FilePreviewData { Kind = FilePreviewKind.Text, Title = $"f{i}" });
                }
                Check(lru.Count == 12);
                // Touch oldest entry (0) so entry 1 becomes least recently used
                Check(lru.TryGet(keys[0], out FilePreviewData? touched) && touched?.Title == "f0");
                keys[12] = new FilePreviewCacheKey(@"C:\fixture\f12.txt", 2000, 200, FilePreviewKind.Text);
                lru.Put(keys[12], new FilePreviewData { Kind = FilePreviewKind.Text, Title = "f12" });
                Check(lru.Count == 12);
                Check(lru.TryGet(keys[0], out _), "Recently touched entry 0 should survive LRU eviction.");
                Check(!lru.TryGet(keys[1], out _), "Least recently used entry 1 should be evicted.");
                Check(lru.TryGet(keys[12], out _));

                var sameStampOtherKind = new FilePreviewCacheKey(@"C:\fixture\f12.txt", 2000, 200, FilePreviewKind.HtmlSummary);
                Check(!lru.TryGet(sameStampOtherKind, out _), "Cache key must distinguish FilePreviewKind.");

                // 2. End-to-end MainWindow cache hit & invalidation on LastWriteTimeUtc and Length changes
                string folder = MakeDirectory("preview-lru-invalidation");
                string file = Path.Combine(folder, "memo.txt");
                File.WriteAllText(file, "version-1", new UTF8Encoding(false));
                DateTime baseUtc = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(file, baseUtc);

                EnsureFocusTestApplication();
                var win = new MainWindow(true, true);
                try
                {
                    int loads = 0;
                    Task<FilePreviewData> SpyLoader(CancellationToken token)
                    {
                        loads++;
                        return FilePreviewService.LoadPreviewAsync(file, "memo.txt", false, "文本文档", token);
                    }

                    FilePreviewData first = await win.LoadPreviewWithCacheAsync(file, "memo.txt", false, SpyLoader, CancellationToken.None);
                    Check(loads == 1 && first.TextContent == "version-1");

                    FilePreviewData second = await win.LoadPreviewWithCacheAsync(file, "memo.txt", false, SpyLoader, CancellationToken.None);
                    Check(loads == 1 && ReferenceEquals(first, second), "Unchanged file should hit preview LRU cache without invoking loader.");

                    // Mutate LastWriteTimeUtc ONLY (same exact byte length) -> must invalidate & reload
                    File.WriteAllText(file, "version-2", new UTF8Encoding(false));
                    File.SetLastWriteTimeUtc(file, baseUtc.AddSeconds(10));
                    FilePreviewData afterMtime = await win.LoadPreviewWithCacheAsync(file, "memo.txt", false, SpyLoader, CancellationToken.None);
                    Check(loads == 2 && afterMtime.TextContent == "version-2", "Changing LastWriteTimeUtc must invalidate preview cache.");

                    // Mutate Length ONLY (pin LastWriteTimeUtc back to the same timestamp) -> must invalidate & reload
                    File.WriteAllText(file, "version-3-longer-payload", new UTF8Encoding(false));
                    File.SetLastWriteTimeUtc(file, baseUtc.AddSeconds(10));
                    FilePreviewData afterLength = await win.LoadPreviewWithCacheAsync(file, "memo.txt", false, SpyLoader, CancellationToken.None);
                    Check(loads == 3 && afterLength.TextContent == "version-3-longer-payload", "Changing file Length must invalidate preview cache.");

                    // Anti-flicker grace period: switching selection keeps prior preview visual visible (no instant empty flash)
                    string secondFile = Path.Combine(folder, "second.txt");
                    File.WriteAllText(secondFile, "second-body", new UTF8Encoding(false));
                    WindowField("_showPreviewPane").SetValue(win, true);
                    WindowField("_currentPreviewData").SetValue(win, afterLength);
                    WindowMethod("RenderLoadedPreviewData").Invoke(win, new object?[] { afterLength, null });
                    var textBox = (TextBox)win.FindName("PreviewTextBox");
                    var emptyPanel = (UIElement)win.FindName("PreviewEmptyPanel");
                    Check(textBox.Visibility == Visibility.Visible && emptyPanel.Visibility == Visibility.Collapsed);

                    WindowMethod("RefreshPreviewPaneForSelection").Invoke(win, new object[]
                    {
                        new SelectionStatusInfo(2, 1, 11, true), (secondFile, "second.txt", false)
                    });
                    // Immediately during grace period: stale data revoked, but previous body stays visible without flashing empty
                    Check(WindowField("_currentPreviewData").GetValue(win) == null);
                    Check(textBox.Visibility == Visibility.Visible && emptyPanel.Visibility == Visibility.Collapsed,
                        "Anti-flicker grace period should keep prior preview visible instead of flashing empty immediately.");

                    FieldInfo currentField = WindowField("_currentPreviewData");
                    for (int wait = 0; wait < 200 && currentField.GetValue(win) == null; wait++) await Task.Delay(10);
                    Check(currentField.GetValue(win) is FilePreviewData switched && switched.FilePath == secondFile && textBox.Text == "second-body");
                }
                finally { win.PrepareForForceExit(); win.Close(); }
            }));
        }

        private sealed class FolderEnumeratorStub : IEnumIDList
        {
            private readonly int _lastResult;
            private bool _first = true;

            public FolderEnumeratorStub(int lastResult) => _lastResult = lastResult;
            public int Next(uint count, out IntPtr item, out uint fetched)
            {
                item = _first ? new IntPtr(1) : IntPtr.Zero;
                fetched = _first ? 1u : 0u;
                _first = false;
                return fetched == 1 ? ShellConstants.S_OK : _lastResult;
            }
            public int Skip(uint count) => throw new NotSupportedException();
            public int Reset() => throw new NotSupportedException();
            public int Clone(out IEnumIDList? copy) => throw new NotSupportedException();
        }

        private static FieldInfo WindowField(string name) => typeof(MainWindow).GetField(name, WindowPrivate)!;
        private static MethodInfo WindowMethod(string name) => typeof(MainWindow).GetMethod(name, WindowPrivate)!;
        private static void WithReviewWindow(Action<MainWindow> action)
        {
            EnsureFocusTestApplication();
            var win = new MainWindow(true, true);
            try { action(win); }
            finally { win.PrepareForForceExit(); win.Close(); }
        }
        private static void RunWindowTask(Func<Task> action)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var frame = new DispatcherFrame();
            Exception? error = null;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timeout.Tick += (_, _) => { error = new TimeoutException("Window regression timed out."); frame.Continue = false; };
            timeout.Start();
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); }
                catch (Exception ex) { error = ex; }
                finally { frame.Continue = false; }
            }));
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); SynchronizationContext.SetSynchronizationContext(previous); }
            if (error != null) throw error;
        }
    }
}
