using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using SavePop.App;
using SavePop.Core;

internal static partial class DesktopChecks
{
    // Pumping WPF's dispatcher also invokes App.OnStartup. Load the real theme without
    // opening user history, claiming the desktop mutex or starting a second pipe server.
    private static Application CreateTestApplication()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var stream = typeof(DesktopChecks).Assembly.GetManifestResourceStream("SavePop.App.xaml")
            ?? throw new InvalidOperationException("Missing desktop theme.");
        var root = XElement.Load(stream);
        var resources = root.Element(root.Name.Namespace + "Application.Resources")
            ?? throw new InvalidOperationException("Missing application resources.");
        var dictionary = new XElement(root.Name.Namespace + "ResourceDictionary",
            root.Attributes().Where(attribute => attribute.IsNamespaceDeclaration), resources.Elements());
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        return app;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        var root = args.Length == 0 ? Path.GetTempPath() : Path.GetFullPath(args[0]);
        var run = Directory.CreateDirectory(Path.Combine(root, $"desktop-{Guid.NewGuid():N}")).FullName;
        Console.WriteLine(run);
        var app = CreateTestApplication();
        CheckEdgeUpdates(run);
        // The harness pumps the dispatcher manually instead of entering Application.Run.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        string media = Path.Combine(run, "media");
        string path = Path.Combine(run, "settings.json");
        File.WriteAllText(path, "{");
        var store = new SavePopSettingsStore(run, media);
        Check(store.LoadWarning != null && !store.Current.CheckUpdatesAutomatically, "damaged settings warning");
        Check(!store.Current.FileCapture.Enabled, "unreadable settings disable file handoff");
        store.Save(new(Path.Combine(run, "custom"), CheckUpdatesAutomatically: false));
        Check(File.ReadAllText(Directory.GetFiles(run, "settings.json.*.bak").Single()) == "{", "settings preserved");
        var time = DateTimeOffset.UtcNow.AddHours(-2);
        var first = new DownloadState(Guid.NewGuid(), "https://www.bilibili.com/video/BV1234567890",
            "城市漫游 · 雨后的上海", DownloadStatus.Completed, 100, null, Path.Combine(media, "clip.mp4"), time, time.AddHours(1));
        var second = first with
        {
            Id = Guid.NewGuid(),
            Title = "Tokyo after dark   /   4K 60 FPS",
            Url = "https://www.youtube.com/watch",
            CreatedAt = time.AddMinutes(5),
            CompletedAt = time.AddMinutes(25)
        };
        var failed = new DownloadState(Guid.NewGuid(), "https://example.org/film.mp4",
            "极光之旅 · Iceland", DownloadStatus.Failed, null, "服务器没有响应，请稍后重试。", null,
            time.AddMinutes(42), RetryUrl: "https://example.org/film.mp4");
        File.WriteAllBytes(Path.Combine(run, "downloads.json"), JsonSerializer.SerializeToUtf8Bytes(
            new[] { second, failed, first }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string ffmpeg = args.Length > 1 ? Path.GetFullPath(args[1]) : "ffmpeg";
        var queue = new DownloadQueue(run, store.Current.DownloadsDirectory, Path.GetDirectoryName(ffmpeg) ?? run);
        var window = new MainWindow(queue, store)
        {
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false
        };
        T Get<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var list = Get<ListBox>("DownloadList");
        var add = Get<Button>("AddDownloadButton");
        var audio = Get<Button>("AudioButton");
        const string extract = "从已完成视频提取音频";
        var url = Get<TextBox>("UrlBox");
        var search = Get<TextBox>("SearchBox");
        var upgrade = Get<Button>("UpdateButton");
        var feedback = Get<TextBlock>("DownloadFeedback");
        var settings = Get<RadioButton>("SettingsSectionButton");
        var completedTab = Get<RadioButton>("CompletedSection");
        Button ActionFor(Guid id, string label)
        {
            var row = list.Items.Cast<DownloadRow>().Single(r => r.Id == id);
            list.ScrollIntoView(row);
            window.UpdateLayout();
            var item = list.ItemContainerGenerator.ContainerFromItem(row);
            return Children(item).OfType<Button>().Single(button => AutomationProperties.GetName(button) == label);
        }
        try
        {
            window.Show();
            Wait(() => window.IsLoaded, "window initialized");
            var activeTab = Get<RadioButton>("ActiveSection");
            var history = Get<Button>("HistoryButton");
            Check(Children(window).OfType<RadioButton>().Where(tab => tab.GroupName == "Downloads")
                .Select(tab => AutomationProperties.GetName(tab)).SequenceEqual(new[] { "进行中", "已完成", "插件", "设置" }),
                "sidebar contains only active, completed, plugins and settings");
            Check(activeTab.IsChecked == true && Get<TextBlock>("SectionTitle").Text == "进行中" &&
                list.Items.Count == 0 && Get<TextBlock>("EmptyHint").IsVisible && history.IsVisible &&
                window.ActiveCount.Text == "0" && window.CompletedCount.Text == "2" &&
                history.Content.Equals("查看失败记录（1）"), "startup defaults to active with a route to failed history");
            search.Text = "missing";
            Check(!history.IsVisible, "empty search does not offer unrelated failures");
            search.Clear();
            Click(history);
            Check(window.SectionTitle.Text == "失败与取消" && list.Items.Count == 1 && list.SelectedItem is DownloadRow selected &&
                selected.Id == failed.Id && history.Content.Equals("返回进行中"), "failure link reveals and selects only stopped downloads");
            Check(ActionFor(failed.Id, "重试下载").IsVisible && !ActionFor(failed.Id, extract).IsVisible,
                "recoverable failure offers retry but no local audio");
            const string signInAction = "使用 YouTube 登录文件重试";
            Check(!ActionFor(failed.Id, signInAction).IsVisible, "ordinary failure hides YouTube sign-in");
            Click(history);
            Check(activeTab.IsChecked == true && list.Items.Count == 0, "history link returns to active");
            completedTab.IsChecked = true;
            var patch = CheckReleaseSelection(window, upgrade);
            Check(((DownloadRow)list.Items[0]).Id == first.Id, "newest completion first");
            Check(ActionFor(first.Id, "在文件夹中显示").IsVisible, "completed file action");
            Check(ActionFor(first.Id, extract).IsVisible, "local audio offered on completed videos");
            var silentRow = new DownloadRow(first with { Preferences = new DownloadPreferences(media) { VideoOnly = true } }, queue.Plugins);
            Check(!silentRow.CanExtractAudio && silentRow.Summary.Contains("仅视频") && silentRow.Matches("仅视频"),
                "silent job labelled, searchable and cannot offer audio extraction");
            var renewing = first with
            {
                Status = DownloadStatus.Preparing,
                File = new SavePop.Protocol.BrowserFile("setup.exe", 1000, "example.com"),
                Percent = 74,
                Detail = "请回原页再点同一下载按钮"
            };
            var fileRow = new DownloadRow(renewing);
            Check(fileRow.HasProgress && fileRow.StatusLabel == "续传中 74%" && fileRow.CanCancel &&
                fileRow.Summary.Contains("请回原页"), "file renewal keeps the progress bar and the manual hint visible");
            fileRow.Update(renewing with { Percent = null, Detail = null });
            Check(!fileRow.HasProgress && fileRow.StatusLabel == "正在连接", "first file connection has no false progress");
            foreach (var (width, height) in new[] { (700, 460), (1024, 670), (1440, 900) })
            {
                window.Width = width;
                window.Height = height;
                window.UpdateLayout();
                Check(Fits(activeTab, window) && Fits(completedTab, window) &&
                    activeTab.TranslatePoint(new Point(0, activeTab.ActualHeight), window).Y <=
                    completedTab.TranslatePoint(new Point(), window).Y, $"sidebar navigation fits at {width}");
                var removeButton = ActionFor(first.Id, "删除下载记录");
                var showFileButton = ActionFor(first.Id, "在文件夹中显示");
                Check(Fits(removeButton, window) && removeButton.ActualWidth >= 30 &&
                    showFileButton.TranslatePoint(new Point(showFileButton.ActualWidth, 0), window).X <
                    removeButton.TranslatePoint(new Point(), window).X, $"delete and show file buttons fit at {width}");
                Check(new FrameworkElement[] { url, search, add, audio, ActionFor(first.Id, extract), Get<Button>("FolderButton") }
                    .All(control => Fits(control, window)) && url.ActualWidth >= 185 &&
                    url.TranslatePoint(new Point(url.ActualWidth, 0), window).X <= audio.TranslatePoint(new Point(), window).X &&
                    audio.TranslatePoint(new Point(audio.ActualWidth, 0), window).X <= add.TranslatePoint(new Point(), window).X,
                    $"download layout {width}");
                Render(window, Path.Combine(run, $"library-{width}.png"));
                url.Text = "https://www.instagram.com/p/Sample02/?img_index=2";
                window.UpdateLayout();
                var choose = Get<Button>("PostButton");
                Check(Fits(choose, window) && url.ActualWidth >= 120 &&
                    url.TranslatePoint(new Point(url.ActualWidth, 0), window).X <= choose.TranslatePoint(new Point(), window).X &&
                    choose.TranslatePoint(new Point(choose.ActualWidth, 0), window).X <= audio.TranslatePoint(new Point(), window).X,
                    $"social post entry layout {width}");
                url.Text = "https://www.bilibili.com/video/BV1234567890";
                window.UpdateLayout();
                var only = Get<Button>("VideoOnlyButton");
                Check(Fits(only, window) && url.ActualWidth >= 120 &&
                    url.TranslatePoint(new Point(url.ActualWidth, 0), window).X <= only.TranslatePoint(new Point(), window).X &&
                    only.TranslatePoint(new Point(only.ActualWidth, 0), window).X <= audio.TranslatePoint(new Point(), window).X,
                    $"independent Bilibili video-only action fits at {width}");
                Check(!choose.IsVisible && add.IsEnabled, "ordinary MP4 link keeps original download button");
                url.Clear();
                Check(!only.IsVisible, "video-only hides when Bilibili link is removed");
                window.SetAvailableUpdate(patch);
                window.UpdateLayout();
                var title = Get<TextBlock>("SectionTitle");
                Check(Fits(upgrade, window) && Fits(search, window) && title.ActualWidth >= title.DesiredSize.Width &&
                    search.TranslatePoint(new Point(search.ActualWidth, 0), window).X <=
                    upgrade.TranslatePoint(new Point(), window).X, $"update button fits next to search {width}");
                Render(window, Path.Combine(run, $"update-{width}.png"));
                settings.IsChecked = true;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var folder = Get<TextBox>("DownloadsPathBox");
                Check(folder.ExtentWidth <= folder.ViewportWidth + 1 ||
                    folder.HorizontalOffset + folder.ViewportWidth >= folder.ExtentWidth - 1, $"directory name visible {width}");
                Check(!list.IsVisible && !search.IsVisible && Fits(upgrade, window) && Fits(Get<ComboBox>("VideoQualityBox"), window) &&
                    Fits(Get<ComboBox>("DownloadConcurrencyBox"), window), $"settings layout {width}");
                Render(window, Path.Combine(run, $"settings-{width}.png"));
                var chips = Get<WrapPanel>("CaptureFormats").Children.OfType<CheckBox>().ToArray();
                Check(chips.Length == 14 && chips.Count(box => box.IsChecked == true) == 5 &&
                    chips.All(box => Fits(box, window) && AutomationProperties.GetName(box).Length > 0) &&
                    Fits(Get<TextBox>("CaptureCustom"), window) && Fits(Get<TextBox>("CaptureSites"), window) &&
                    Fits(Get<Button>("ApplyCaptureButton"), window), $"file capture controls and five defaults fit {width}");
                if (width == 700)
                {
                    var pane = Get<ScrollViewer>("SettingsPane");
                    pane.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(pane),
                        Environment.TickCount, Key.PageDown)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                    window.UpdateLayout();
                    Check(pane.VerticalOffset > 0, "Page Down scrolls settings");
                    pane.ScrollToTop();
                    window.UpdateLayout();
                }
                Get<RadioButton>("PluginsSectionButton").IsChecked = true;
                window.UpdateLayout();
                var page = Get<PluginPage>("PluginsPane");
                var organizer = Children(page).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "按网站归档");
                var audioSwitch = Children(page).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "音频提取");
                // WPF rounds layout to device pixels. At 125% a 38 DIP switch renders at 48 px (38.4 DIP).
                double scale = VisualTreeHelper.GetDpi(organizer).DpiScaleX;
                Check(organizer.Width == 38 && Math.Abs(organizer.ActualWidth * scale - Math.Round(38 * scale)) < 0.001,
                    $"plugin switch width {organizer.ActualWidth} DIP at {scale:P0}");
                Check(title.Text == "插件" && !list.IsVisible && !search.IsVisible && !folder.IsVisible &&
                    Fits(audioSwitch, window) && audioSwitch.IsChecked == true &&
                    Fits(upgrade, window) && Fits(organizer, window) &&
                    Fits(page.ImportButton, window) && Fits(page.ExampleButton, window) &&
                    page.ExampleButton.TranslatePoint(new Point(page.ExampleButton.ActualWidth, 0), window).X <=
                    page.ImportButton.TranslatePoint(new Point(), window).X &&
                    Get<Button>("FolderButton").TranslatePoint(new Point(), window).Y >
                    settings.TranslatePoint(new Point(0, settings.ActualHeight), window).Y,
                    $"plugin layout and switch at {width}x{height}");
                window.SetAvailableUpdate(null);
                activeTab.IsChecked = true;
                window.UpdateLayout();
                Check(Fits(history, window), $"history shortcut fits at {width}");
                completedTab.IsChecked = true;
            }
            // Exercise the same recycled template without opening a file picker or reading a session.
            var previousSize = new Size(window.Width, window.Height);
            window.Width = 700;
            window.Height = 460;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Get<RadioButton>("PluginsSectionButton").IsChecked = true;
            CheckPluginPage(window, queue, run);
            activeTab.IsChecked = true;
            Click(history);
            window.UpdateLayout();
            var retryRow = list.Items.Cast<DownloadRow>().Single(row => row.Id == failed.Id);
            var signIn = failed with
            {
                Url = "https://www.youtube.com/watch",
                RetryUrl = "https://www.youtube.com/watch?v=abcdefghijk",
                Detail = "YouTube 要求登录或验证。可在网页完成验证后选择登录重试。",
                CanRetry = true,
                RequiresYouTubeSignIn = true
            };
            retryRow.Update(signIn);
            var login = ActionFor(failed.Id, signInAction);
            var retry = ActionFor(failed.Id, "重试下载");
            Check(Fits(login, window) && Fits(retry, window) && login.IsEnabled && retry.IsEnabled &&
                retry.TranslatePoint(new Point(0, retry.ActualHeight), window).Y <= login.TranslatePoint(new Point(), window).Y,
                "YouTube sign-in and ordinary retry fit at minimum width");
            Render(window, Path.Combine(run, "youtube-sign-in-700.png"));
            CheckYouTubeRetry(signIn, media);
            retryRow.Update(signIn with { CanRetry = false });
            Check(!ActionFor(failed.Id, signInAction).IsVisible, "non-retryable failure hides YouTube sign-in");
            retryRow.Update(signIn with { Status = DownloadStatus.Canceled });
            Check(!ActionFor(failed.Id, signInAction).IsVisible && ActionFor(failed.Id, "重试下载").IsVisible,
                "canceled task only offers ordinary retry");
            retryRow.Update(failed with { CanRetry = true });
            window.Width = previousSize.Width;
            window.Height = previousSize.Height;
            settings.IsChecked = true;
            Get<ComboBox>("VideoQualityBox").IsDropDownOpen = true;
            window.UpdateLayout();
            Check(Get<ComboBox>("VideoQualityBox").IsDropDownOpen, "quality menu opens");
            Get<ComboBox>("VideoQualityBox").IsDropDownOpen = false;
            Get<ComboBox>("VideoQualityBox").SelectedIndex = 2;
            Get<ComboBox>("DownloadConcurrencyBox").SelectedIndex = 1;
            Click(Get<Button>("ResetDownloadsButton"));
            Check(new SavePopSettingsStore(run, media).Current == new SavePopSettings(media, 720, false, 2),
                "folder reset, quality and concurrency persist");
            var capture = Get<CheckBox>("CaptureSwitch");
            var formats = Get<WrapPanel>("CaptureFormats").Children.OfType<CheckBox>().ToArray();
            var custom = Get<TextBox>("CaptureCustom");
            var sites = Get<TextBox>("CaptureSites");
            var apply = Get<Button>("ApplyCaptureButton");
            custom.Text = ".dmg，TAR,tar";
            formats.Single(box => (string)box.Tag == "exe").IsChecked = false;
            Check(!FileCaptureRules.Read(run).Extensions.Contains("exe") && custom.Text == ".dmg，TAR,tar",
                "toggling a common format applies immediately without destroying a draft");
            sites.Text = "https://wrong.example/test";
            Click(apply);
            Check(apply.IsEnabled && FileCaptureRules.Read(run).Sites == "" && Get<TextBlock>("CaptureFeedback").Text.Contains("域名"),
                "reject invalid website and retain the saved filters");
            sites.Text = "Example.COM";
            Click(apply);
            var savedRules = new SavePopSettingsStore(run, media).Current.FileCapture;
            Check(!apply.IsEnabled && savedRules == new FileCaptureRules(true, "zip rar 7z pdf dmg tar", "example.com") &&
                FileCaptureRules.Read(run) == savedRules, "custom suffixes and site list persist in the shared settings");
            capture.IsChecked = false;
            Check(FileCaptureRules.Read(run) == (savedRules with { Enabled = false }), "switch off and retain the chosen formats");
            capture.IsChecked = true;
            Check(FileCaptureRules.Read(run) == savedRules && store.Current.MaximumConcurrentDownloads == 2 &&
                store.Current.MaximumVideoHeight == 720, "file settings and media preferences are independent");
            completedTab.IsChecked = true;
            Check(list.Items.Count == 2, "completed filter");
            search.Text = "TOKYO";
            Check(list.Items.Count == 1 && ((DownloadRow)list.Items[0]).Id == second.Id, "case-insensitive title search");
            search.Text = "bilibili";
            Check(list.Items.Count == 1 && ((DownloadRow)list.Items[0]).Id == first.Id, "source search");
            search.Text = "找不到的标题";
            Check(!list.IsVisible && Get<StackPanel>("EmptyState").IsVisible, "empty search");
            Click(Get<Button>("ClearSearchButton"));
            Check(list.Items.Count == 2, "clear search");
            activeTab.IsChecked = true;
            Check(list.Items.Count == 0 && !list.IsVisible, "empty active section");
            Render(window, Path.Combine(run, "empty.png"));
            url.Text = "file:///test.mp4";
            Click(audio);
            Check(feedback.IsVisible && audio.ContextMenu is null && queue.Snapshot().Count == 3,
                "audio rejects local paths typed into URL field");
            Click(add);
            Check(feedback.IsVisible && queue.Snapshot().Count == 3, "invalid URL shown without enqueue");
            window.SetAvailableUpdate(patch);
            completedTab.IsChecked = true;
            search.Text = "TOKYO";
            url.Text = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/waiting.mp4";
            url.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(url)!, 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Wait(() => add.IsEnabled && activeTab.IsChecked == true && search.Text.Length == 0 &&
                list.Items.Count == 1 && url.Text == "", "Enter from a completed search shows the new job in active");
            window.UpdateLayout();
            Check(activeTab.IsChecked == true && Fits(history, window) &&
                list.TranslatePoint(new Point(0, list.ActualHeight), window).Y <= history.TranslatePoint(new Point(), window).Y,
                "new job stays in active and the history link never covers the list");
            Check(upgrade.IsVisible && !upgrade.IsEnabled, "running download disables restart");
            var active = (DownloadRow)list.Items[0];
            Check(queue.Snapshot().Single(item => item.Id == active.Id).Preferences?.AudioFormat is null,
                "Enter always queues the normal video even with audio actions enabled");
            Click(ActionFor(active.Id, "取消下载"));
            Wait(() => list.Items.Count == 0, "cancel removes job from active view");
            Check(upgrade.IsVisible && upgrade.IsEnabled, "empty queue re-enables restart");
            Check(history.Content.Equals("查看失败和取消记录（2）"), "canceled jobs are reachable alongside failures");
            Click(history);
            Check(list.Items.Count == 2 && list.SelectedItem is DownloadRow recentFailure && recentFailure.Id == failed.Id,
                "newer cancellation does not hide the latest failure");
            Click(ActionFor(active.Id, "重试下载"));
            Wait(() => active.IsActive && activeTab.IsChecked == true && list.Items.Count == 1 &&
                ((DownloadRow)list.Items[0]).Id == active.Id && queue.Snapshot().Count == 4, "retry same ID in active");
            Click(ActionFor(active.Id, "取消下载"));
            Wait(() => active.Status == DownloadStatus.Canceled, "cancel retry");
            void ChooseAudio(Button button, string format)
            {
                Click(button);
                var menu = button.ContextMenu!;
                Check(menu.IsOpen && menu.Items.Cast<MenuItem>().Select(mi => (string)mi.Tag)
                    .SequenceEqual(new[] { "mp3", "m4a", "original" }), "all three audio actions available");
                var item = menu.Items.Cast<MenuItem>().Single(mi => (string)mi.Tag == format);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                menu.IsOpen = false;
            }
            url.Text = active.Source!.AbsoluteUri;
            ChooseAudio(audio, "mp3");
            Wait(() => add.IsEnabled && list.Items.Count == 1 && queue.Snapshot().Count == 5 && url.Text == "", "URL audio enqueued");
            var pendingAudio = queue.Snapshot().Single(item => item.Preferences?.AudioFormat == "mp3");
            Click(ActionFor(pendingAudio.Id, "取消下载"));
            Wait(() => queue.Snapshot().Single(item => item.Id == pendingAudio.Id).Status == DownloadStatus.Canceled,
                "audio URL job cancels normally");
            Directory.CreateDirectory(media);
            var fixture = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=64x64:d=1",
                    "-f", "lavfi", "-i", "sine=duration=1", "-c:v", "mpeg4", "-c:a", "aac", first.FilePath! }
            };
            using var fixtureProcess = Process.Start(fixture)!;
            Check(fixtureProcess.WaitForExit(8000) && fixtureProcess.ExitCode == 0, "local video fixture created");
            completedTab.IsChecked = true;
            url.Text = "https://example.invalid/keep-typed-text";
            ChooseAudio(ActionFor(first.Id, extract), "original");
            Wait(() => activeTab.IsChecked == true && queue.Snapshot().Any(item => item.Status == DownloadStatus.Completed &&
                item.Preferences?.AudioFormat == "original"), "local extraction opens active and finishes");
            completedTab.IsChecked = true;
            Wait(() => list.Items.Cast<DownloadRow>().Any(item => item.CanShowFile &&
                item.Summary.Contains("原始音轨")), "WPF extracts local audio through the queue");
            var localAudio = list.Items.Cast<DownloadRow>().Single(item => item.Summary.Contains("原始音轨"));
            Check(File.Exists(localAudio.FilePath) && localAudio.FilePath.EndsWith(".m4a") &&
                url.Text.EndsWith("/keep-typed-text") && !ActionFor(localAudio.Id, extract).IsVisible &&
                ActionFor(localAudio.Id, "在文件夹中显示").IsVisible, "audio result can be located and cannot recurse");
            search.Text = "M4A";
            Check(list.Items.Count == 1 && ((DownloadRow)list.Items[0]).Id == localAudio.Id, "search by output format");
            var removeAudio = ActionFor(localAudio.Id, "删除下载记录");
            AnswerRemoval(window, localAudio, false, () => Click(removeAudio));
            Check(list.Items.Count == 1 && File.Exists(localAudio.FilePath), "dismissal leaves the selected record intact");
            AnswerRemoval(window, localAudio, true, () => Click(removeAudio));
            Wait(() => list.Items.Count == 0 && Get<StackPanel>("EmptyState").IsVisible &&
                window.CompletedCount.Text == "2", "removal refreshes filtered results and completed count");
            Check(File.Exists(localAudio.FilePath) && File.Exists(first.FilePath) && search.Text == "M4A",
                "delete preserves source file, audio and current filter");
            search.Clear();
            activeTab.IsChecked = true;
            Click(history);
            list.SelectedItem = retryRow;
            AnswerRemoval(window, retryRow, true, () => list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(list), Environment.TickCount, Key.Delete)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
            Wait(() => list.Items.Count == 2 && queue.Snapshot().Count == 4 &&
                list.Items.Cast<DownloadRow>().All(r => r.Id != failed.Id && r.Status == DownloadStatus.Canceled),
                "Delete key removes only the selected failed task");
            Click(history);
            Check(history.IsVisible && history.Content.Equals("查看取消记录（2）"), "cancellations stay reachable without failures");
            Click(history);
            Check(list.Items.Count == 2 && list.SelectedItem is DownloadRow { Status: DownloadStatus.Canceled },
                "canceled-only history selects a canceled download");
            search.Text = "missing";
            void Escape() => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Escape();
            Check(search.Text.Length == 0 && list.Items.Count == 2, "Esc clears a history search first");
            Escape();
            Check(activeTab.IsChecked == true && list.Items.Count == 0, "Esc returns to active from history");
            url.Text = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/remove.mp4";
            Click(add);
            Wait(() => list.Items.Count == 1 && add.IsEnabled, "active task to remove");
            var running = (DownloadRow)list.Items[0];
            AnswerRemoval(window, running, false, () => Click(ActionFor(running.Id, "删除下载记录")));
            Check(running.CanCancel, "dismissal does not cancel an active task");
            AnswerRemoval(window, running, true, () => Click(ActionFor(running.Id, "删除下载记录")));
            Wait(() => list.Items.Count == 0 && queue.Snapshot().Count == 4 && window.ActiveCount.Text == "0" &&
                queue.Snapshot().All(row => row.Id != running.Id), "stop and remove leaves no canceled row");
        }
        finally
        {
            queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
            window.Close();
        }
        CheckPostWindow(run, ffmpeg);
        CheckLongHistory(run, media, first);
    }

    private static void AnswerRemoval(MainWindow window, DownloadRow row, bool confirm, Action open)
    {
        bool matched = false;
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = window.OwnedWindows.OfType<RemoveDownloadWindow>().Single();
            matched = dialog.ItemTitle.Text == row.Title && dialog.Back.IsCancel &&
                (string)dialog.Confirm.Content == (row.IsActive ? "停止并删除" : "删除记录") &&
                Fits(dialog.Back, dialog) && Fits(dialog.Confirm, dialog);
            if (matched && confirm)
                Click(dialog.Confirm);
            else
                dialog.Close();
        });
        open();
        Check(matched, "confirmation identifies the exact row and action");
    }

    private static void CheckPluginPage(MainWindow window, DownloadQueue queue, string run)
    {
        window.UpdateLayout();
        var page = (PluginPage)window.FindName("PluginsPane");
        bool Done(Task<bool> task, string operation)
        {
            Wait(() => task.IsCompleted, operation);
            window.UpdateLayout();
            return task.GetAwaiter().GetResult();
        }
        void Toggle(string name)
        {
            var box = Children(page).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == name);
            Check(box.IsEnabled && box.IsVisible, "accessible plugin switch " + name);
            var provider = (System.Windows.Automation.Provider.IToggleProvider)
                new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box);
            provider.Toggle();
            Wait(() => page.PluginList.IsEnabled, "plugin toggle saved");
            window.UpdateLayout();
        }
        const string organizer = "按网站归档", custom = "B站学习视频", audio = "音频提取";
        Toggle(audio);
        Check(window.AudioButton.Visibility == Visibility.Collapsed && page.PluginCount.Text == "已启用 0 / 2",
            "disabling audio removes the action without changing video rules");
        Toggle(audio);
        Check(window.AudioButton.Visibility == Visibility.Visible, "audio action returns without restart");
        Toggle(organizer);
        Check(queue.Plugins.Snapshot()[0].Enabled && page.PluginCount.Text == "已启用 2 / 2",
            "organizer enabled via WPF automation");
        var sample = Path.Combine(run, "test.savepop.json");
        Check(Done(page.ExportAsync(sample), "export embedded plugin") && File.Exists(sample),
            "export example from real desktop assembly");
        Check(Done(page.ImportAsync(sample), "import plugin") && queue.Plugins.Snapshot() is
            [{ Enabled: true }, { Enabled: true }, { Enabled: false }] && page.PluginList.Items.Count == 3,
            "import visible but inactive with existing plugin preserved");
        Check(!Done(page.ImportAsync(sample), "reject duplicate plugin") && page.Notice.IsVisible &&
            page.Feedback.Text.Contains("已安装") && page.PluginList.Items.Count == 3,
            "duplicate plugin error shown without replacing anything");
        Toggle(custom);
        var remove = Children(page).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "移除 " + custom);
        Check(page.PluginCount.Text == "已启用 3 / 3" && Fits(remove, window) &&
            Children(page).OfType<CheckBox>().All(box => box.IsChecked == true && Fits(box, window)),
            "custom plugin active and removal accessible at minimum window width");
        Toggle(organizer);
        Check(Done(page.RemoveAsync("example.bilibili-study"), "remove plugin") &&
            page.PluginCount.Text == "已启用 1 / 2" && File.Exists(sample) &&
            Children(page).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == organizer).IsChecked == false,
            "remove and disable without deleting example");
        using (File.Open(Path.Combine(run, "plugins.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Toggle(organizer);
        Check(!queue.Plugins.Snapshot()[0].Enabled && page.Notice.IsVisible &&
            Children(page).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == organizer).IsChecked == false,
            "failed plugin switch restores control and reports error");
    }

    private static SavePopUpdate CheckReleaseSelection(MainWindow window, Button button)
    {
        Check(button.Visibility == Visibility.Collapsed, "update hidden before a release is found");
        var desktopAssembly = typeof(MainWindow).Assembly;
        Check(desktopAssembly.GetName().Name == "SavePop", "desktop app builds as SavePop.exe");
        string repository = desktopAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "SavePopRepository").Value!;
        var service = new SavePopUpdateService(repository, AppContext.BaseDirectory);
        var installed = new Version(1, 0, 0, 0);
        static JsonElement Release(string tag = "v1.0.1", bool draft = false, bool prerelease = false,
            bool checksum = true, string repo = "JavaYIC/SavePop-Desktop", string name = "SavePop-windows-x64.zip")
        {
            var asset = new
            {
                name,
                state = "uploaded",
                size = 1234,
                digest = checksum ? "sha256:" + new string('a', 64) : null,
                browser_download_url = $"https://github.com/{repo}/releases/download/{tag}/{name}"
            };
            return JsonSerializer.SerializeToElement(new { draft, prerelease, tag_name = tag, assets = new[] { asset } });
        }

        var patch = service.FindUpdate(Release(), installed) ?? throw new InvalidOperationException("Missing v1.0.1 update");
        window.SetAvailableUpdate(patch);
        window.UpdateLayout();
        Check(patch.Version == new Version(1, 0, 1) && button.IsVisible && button.IsEnabled &&
            button.Content as string == "升级并重启", "stable patch enables upgrade from 1.0");
        Check(service.FindUpdate(Release("v1.0.10"), new Version(1, 0, 9, 0))?.Version == new Version(1, 0, 10),
            "patch ordering is numeric");
        foreach (var release in new[]
        {
            Release("v1.0"), Release("v1.0.0"), Release("v0.9.9"), Release("v1.0.1-beta"),
            Release(draft: true), Release(prerelease: true), Release(checksum: false),
            Release(repo: "example/other"), Release(name: "SavePop-edge-extension.zip")
        })
        {
            var result = service.FindUpdate(release, installed);
            window.SetAvailableUpdate(result);
            if (result is not null || button.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"Unexpected update for {release}");
        }
        Check(!button.IsVisible, "current, older, incomplete and untrusted releases hide upgrade");
        return patch;
    }

    private static void CheckLongHistory(string root, string media, DownloadState sample)
    {
        string state = Directory.CreateDirectory(Path.Combine(root, "large")).FullName;
        var store = new SavePopSettingsStore(state, media);
        store.Save(new(media, CheckUpdatesAutomatically: false));
        var rows = Enumerable.Range(0, 2000).Select(i => sample with
        {
            Id = Guid.NewGuid(),
            CompletedAt = sample.CompletedAt?.AddMinutes(-i),
            Title = $"旅行记录 {i:D4} · 2026 / " + new string('长', 130)
        });
        File.WriteAllBytes(Path.Combine(state, "downloads.json"), JsonSerializer.SerializeToUtf8Bytes(rows,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var sw = Stopwatch.StartNew();
        var queue = new DownloadQueue(state, media, root);
        var window = new MainWindow(queue, store)
        {
            Width = 700,
            Height = 460,
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var list = (ListBox)window.FindName("DownloadList");
            Check(window.ActiveSection.IsChecked == true && list.Items.Count == 0 && !window.HistoryButton.IsVisible,
                "completed-only history stays out of the default view");
            window.CompletedSection.IsChecked = true;
            window.UpdateLayout();
            var realized = Children(list).OfType<ListBoxItem>().Count();
            Check(list.Items.Count == 2000 && realized is > 0 and < 50,
                $"virtualization ({realized} of 2000 rows realized, warm layout {sw.ElapsedMilliseconds} ms)");
            var viewer = Children(list).OfType<ScrollViewer>().First();
            CheckScrollBar(viewer);
            ((TextBox)window.FindName("SearchBox")).Text = "1999";
            window.UpdateLayout();
            Check(viewer.ComputedVerticalScrollBarVisibility == Visibility.Collapsed, "filtering to one item hides the scroll bar");
            Check(list.Items.Count == 1 && Children(list).OfType<Button>().Any(b => b.IsVisible &&
                AutomationProperties.GetName(b) == "在文件夹中显示" && Fits(b, window)), "long title leaves room for file action");
        }
        finally
        {
            window.Close();
            queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void CheckYouTubeRetry(DownloadState signIn, string media)
    {
        var audio = signIn with
        {
            Id = Guid.NewGuid(),
            RetryUrl = "https://www.youtube.com/watch?v=01234567890",
            Preferences = new DownloadPreferences(media) { AudioFormat = "original" },
            Title = new string('长', 180)
        };
        var ignored = signIn with { Id = Guid.NewGuid(), RequiresYouTubeSignIn = false };
        var dialog = new YouTubeRetryWindow([audio, ignored, signIn], signIn.Id)
        {
            Left = -20000,
            Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            Width = 460,
            Height = 390
        };
        try
        {
            dialog.Show();
            dialog.UpdateLayout();
            var boxes = Children(dialog.Choices).OfType<CheckBox>().ToArray();
            Check(boxes.Length == 2 && dialog.SelectedIds.SequenceEqual([signIn.Id]) &&
                AutomationProperties.GetName(boxes[1]).Contains("原始音轨") && dialog.SelectedFile is null,
                "only current YouTube failure is selected and audio format is identified");
            Check(Fits(dialog.Login, dialog) && Fits(dialog.Guest, dialog) &&
                Children(dialog.Choices).OfType<Button>().Count(b => Fits(b, dialog)) == 2,
                "YouTube verification controls fit at minimum width");
            boxes[0].SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Check(!dialog.Login.IsEnabled && !dialog.Guest.IsEnabled && dialog.SelectedIds.Length == 0,
                "no retry without explicit selection");
            foreach (var box in boxes) box.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Check(dialog.Login.IsEnabled && dialog.Guest.IsEnabled && dialog.SelectedIds.SequenceEqual([signIn.Id, audio.Id]),
                "batch retry selects both failed formats and no unrelated job");
        }
        finally { dialog.Close(); }
    }

    private static bool Fits(FrameworkElement element, Window window)
    {
        var rect = element.TransformToAncestor(window).TransformBounds(new Rect(new Point(), element.RenderSize));
        return element.IsVisible && rect.Width > 0 && rect.Left >= 0 && rect.Right <= window.ActualWidth;
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }

    private static void CheckScrollBar(ScrollViewer viewer)
    {
        var bar = Children(viewer).OfType<ScrollBar>().Single(s => s.Orientation == Orientation.Vertical);
        Check(bar.IsVisible && viewer.ScrollableHeight > 0, "compact download list overflows");
        if (SystemParameters.HighContrast)
        {
            Check(bar.Template != Application.Current.Resources["MistScrollBar"], "high contrast uses the system scroll bar");
            return;
        }
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        var thumb = track.Thumb;
        var line = (Border)thumb.Template.FindName("Line", thumb);
        Check(line.Width == 4 && Math.Abs(thumb.ActualWidth - 24) < 1 &&
            Children(bar).OfType<RepeatButton>().Count() == 2, "thin indicator, full hit area and no arrows");
        viewer.ScrollToTop();
        viewer.UpdateLayout();
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
        {
            RoutedEvent = UIElement.MouseWheelEvent
        };
        viewer.RaiseEvent(wheel);
        viewer.UpdateLayout();
        Check(wheel.Handled && viewer.VerticalOffset > 0, "mouse wheel scrolls the download list");
        ScrollBar.ScrollToTopCommand.Execute(null, viewer);
        viewer.UpdateLayout();
        Check(viewer.VerticalOffset == 0, "scroll to top command");
        thumb.RaiseEvent(new DragStartedEventArgs(0, 0));
        thumb.RaiseEvent(new DragDeltaEventArgs(0, track.ActualHeight));
        thumb.RaiseEvent(new DragCompletedEventArgs(0, track.ActualHeight, false));
        viewer.UpdateLayout();
        Check(viewer.VerticalOffset > 0 && Math.Abs(viewer.ScrollableHeight - viewer.VerticalOffset) < 1,
            "thumb drag reaches the bottom");
        ScrollBar.PageUpCommand.Execute(null, track.DecreaseRepeatButton);
        viewer.UpdateLayout();
        Check(viewer.VerticalOffset < viewer.ScrollableHeight, "transparent page area scrolls up");
        viewer.ScrollToTop();
        viewer.UpdateLayout();
    }

    private static void Click(Button button)
    {
        if (!button.IsEnabled || !button.IsVisible) throw new InvalidOperationException("Inaccessible button");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void Wait(Func<bool> predicate, string name)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate() && elapsed.Elapsed.TotalSeconds < 8)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
        Check(predicate(), name);
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    private static void Render(Window window, string filename)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        int width = (int)content.ActualWidth;
        int height = (int)content.ActualHeight;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            Rect bounds = new(0, 0, width, height);
            context.DrawRectangle(Brushes.White, null, bounds);
            // Exclude off-screen children retained by the virtualizing list after a resize.
            context.DrawRectangle(new VisualBrush(content)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds
            }, null, bounds);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(filename);
        encoder.Save(stream);
    }
}
