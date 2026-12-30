using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SavePop.Core;
using Microsoft.Win32;

namespace SavePop.App;

public partial class MainWindow : Window
{
    private static readonly int?[] VideoQualityLimits = [null, 1080, 720];
    private readonly DownloadQueue queue;
    private readonly SavePopSettingsStore settings;
    private readonly ObservableCollection<DownloadRow> rows = [];
    private readonly Dictionary<Guid, DownloadRow> byId = [];
    private readonly HashSet<Guid> removing = [];
    private readonly ICollectionView view;
    private readonly SavePopUpdateService updateService;
    private readonly CancellationTokenSource windowLifetime = new();
    private readonly DispatcherTimer updateTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromHours(1)
    };
    private readonly Version installedVersion;
    private string section = "Active";
    private int failedCount;
    private int canceledCount;
    private string search = "";
    private readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int refreshScheduled;
    private SavePopUpdate? availableUpdate;
    private bool checkingForUpdate;
    private bool preparingUpdate;
    private bool startingUpdater;
    private bool windowClosed;
    private bool refreshingSettings;
    private PostPicker? postPicker;

    public MainWindow(DownloadQueue queue, SavePopSettingsStore settings)
    {
        this.queue = queue;
        this.settings = settings;
        Assembly assembly = typeof(MainWindow).Assembly;
        string repository = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "SavePopRepository")?.Value ?? "";
        installedVersion = assembly.GetName().Version ?? new Version();
        updateService = new SavePopUpdateService(repository, AppContext.BaseDirectory);
        view = CollectionViewSource.GetDefaultView(rows);
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.SortTime), ListSortDirection.Descending));
        view.SortDescriptions.Add(new SortDescription(nameof(DownloadRow.Id), ListSortDirection.Descending));
        view.Filter = item => item is DownloadRow row && IsInSection(row) && row.Matches(search);

        InitializeComponent();
        PluginsPane.CatalogChanged += RefreshAudioActions;
        PluginsPane.Initialize(queue.Plugins);
        DownloadList.ItemsSource = view;
        InstalledVersionLabel.Text = $"当前版本 {FormatVersion(installedVersion)}";
        RefreshSettingsControls();
        ActiveSection.IsChecked = true;
        queue.Changed += QueueChanged;
        Loaded += OnLoaded;
        updateTimer.Tick += OnUpdateTimerTick;
        feedbackTimer.Tick += HideFeedback;
        RefreshRows();
    }

    private void QueueChanged()
    {
        if (Interlocked.Exchange(ref refreshScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref refreshScheduled, 0);
            if (IsLoaded)
            {
                RefreshRows();
            }
        }));
    }

    private void RefreshRows()
    {
        var snapshot = queue.Snapshot();
        bool refreshOrder = false;
        bool countsChanged = snapshot.Count != rows.Count;
        int active = 0;
        int completed = 0;
        failedCount = canceledCount = 0;
        foreach (var item in snapshot)
        {
            if (DownloadRow.IsWaitingOrRunning(item.Status)) active++;
            if (item.Status == DownloadStatus.Completed) completed++;
            if (item.Status == DownloadStatus.Failed) failedCount++;
            if (item.Status == DownloadStatus.Canceled) canceledCount++;
            if (byId.TryGetValue(item.Id, out var row))
            {
                bool refilter = search.Length > 0 && item.Title != row.Title;
                refreshOrder |= row.Update(item);
                refreshOrder |= refilter;
                continue;
            }

            // A removal and a new job can share a dispatcher tick without changing the total.
            countsChanged = true;
            row = new DownloadRow(item, queue.Plugins);
            byId.Add(item.Id, row);
            rows.Add(row);
        }

        if (byId.Count > snapshot.Count)
        {
            var retained = snapshot.Select(item => item.Id).ToHashSet();
            foreach (var id in byId.Keys.Where(id => !retained.Contains(id)).ToArray())
            {
                rows.Remove(byId[id]);
                byId.Remove(id);
            }
        }

        if (refreshOrder)
        {
            view.Refresh();
        }

        if (refreshOrder || countsChanged || ActiveCount.Text.Length == 0)
        {
            ActiveCount.Text = active.ToString();
            CompletedCount.Text = completed.ToString();
            UpdateSection();
            RefreshUpdateButton(active > 0);
        }
        UpdateStorageNotice();
    }

    private void UpdateStorageNotice()
    {
        var pluginWarning = section != "Plugins" && queue.Plugins.LoadWarning is not null
            ? "插件配置无法读取，已暂停使用。请前往「插件」处理。" : null;
        var warnings = string.Join("  ", new[] { queue.HistoryWarning, settings.LoadWarning, pluginWarning }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        if (StorageNotice.Text == warnings) return;
        StorageNotice.Text = warnings;
        StorageNotice.Visibility = warnings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (DownloadPane.IsVisible)
            UrlBox.Focus();
        RefreshRows();
        if (!settings.Current.CheckUpdatesAutomatically)
            return;

        updateTimer.Start();
        await CheckForUpdateAsync();
    }

    private async void OnUpdateTimerTick(object? sender, EventArgs e)
    {
        if (settings.Current.CheckUpdatesAutomatically)
            await CheckForUpdateAsync();
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e) => await CheckForUpdateAsync();

    private async Task CheckForUpdateAsync()
    {
        if (checkingForUpdate || preparingUpdate || windowClosed)
            return;

        checkingForUpdate = true;
        CheckUpdatesButton.IsEnabled = false;
        UpdateCheckStatus.Text = "正在检查更新…";
        try
        {
            var update = await updateService.CheckAsync(installedVersion, windowLifetime.Token);
            if (!windowClosed && !preparingUpdate)
                SetAvailableUpdate(update);
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            // Transient failures must not hide a release found on a previous check.
            Debug.WriteLine($"SavePop update check: {error.GetType().Name}");
            if (!windowClosed)
                UpdateCheckStatus.Text = "检查更新失败，请稍后重试。";
        }
        finally
        {
            checkingForUpdate = false;
            if (!windowClosed)
                CheckUpdatesButton.IsEnabled = !preparingUpdate;
        }
    }

    internal void SetAvailableUpdate(SavePopUpdate? update)
    {
        availableUpdate = update;
        UpdateCheckStatus.Text = update is null ? "没有发现可用更新。" : $"发现新版本 {FormatVersion(update.Version)}。";
        RefreshUpdateButton(HasActiveDownloads());
    }

    private void RefreshUpdateButton(bool hasActiveDownloads)
    {
        CheckUpdatesButton.IsEnabled = !checkingForUpdate && !preparingUpdate;
        UpdateButton.Visibility = availableUpdate is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.IsEnabled = availableUpdate is not null && !preparingUpdate && !hasActiveDownloads;
        UpdateButton.Content = preparingUpdate ? "正在准备升级…" : "升级并重启";
        if (availableUpdate is { } update)
        {
            string version = FormatVersion(update.Version);
            string hint = hasActiveDownloads
                ? $"当前有下载任务，完成后可升级到 {version}。"
                : $"升级到 SavePop {version}，同步更新 Edge 扩展。";
            UpdateButton.ToolTip = hint;
            AutomationProperties.SetHelpText(UpdateButton, hint);
        }
    }

    private static string FormatVersion(Version version) => version.ToString(version.Build <= 0 ? 2 : 3);

    private async void UpdateAndRestart(object sender, RoutedEventArgs e)
    {
        if (availableUpdate is not { } update || preparingUpdate || HasActiveDownloads())
            return;

        preparingUpdate = true;
        RefreshUpdateButton(hasActiveDownloads: false);
        try
        {
            using var prepared = await updateService.PrepareAsync(update, windowLifetime.Token);
            if (windowClosed)
                return;

            // Block new downloads only after the update is ready to install.
            if (!queue.TryBeginUpdate())
            {
                MessageBox.Show(this, "请等当前下载完成后再升级。", "升级 SavePop",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            startingUpdater = true;
            try
            {
                await DownloadQueue.PauseEdgeForUpdateAsync();
                await Task.Run(() => prepared.Start(Environment.ProcessId));
            }
            catch
            {
                queue.EndUpdate();
                throw;
            }
            finally
            {
                startingUpdater = false;
            }

            Close();
            if (!windowClosed)
                queue.EndUpdate();
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (!windowClosed)
            {
                string message = error switch
                {
                    InvalidDataException => "升级包校验未通过，请稍后重试。",
                    HttpRequestException or OperationCanceledException => "升级包下载未完成，请检查网络后重试。",
                    UnauthorizedAccessException => "无法写入升级文件，请检查安装目录的写入权限。",
                    _ => "无法准备升级，请稍后重试。"
                };
                MessageBox.Show(this, message, "升级 SavePop", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            preparingUpdate = false;
            if (!windowClosed)
                RefreshUpdateButton(HasActiveDownloads());
        }
    }

    private static bool IsUpdateError(Exception error) => error is
        HttpRequestException or OperationCanceledException or InvalidDataException or IOException or
        UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException;

    private bool HasActiveDownloads() =>
        queue.Snapshot().Any(item => DownloadRow.IsWaitingOrRunning(item.Status));

    private void SelectSection(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string selected })
            NavigateTo(selected);
    }

    private void NavigateTo(string selected)
    {
        section = selected;
        HideFeedback();
        view.Refresh();
        UpdateSection();
        UpdateStorageNotice();
    }

    private bool IsInSection(DownloadRow row) => section switch
    {
        "Active" => row.IsActive,
        "Completed" => row.Status == DownloadStatus.Completed,
        "Stopped" => row.Status is DownloadStatus.Failed or DownloadStatus.Canceled,
        _ => false
    };

    private void UpdateSection()
    {
        bool showSettings = section == "Settings";
        bool showPlugins = section == "Plugins";
        DownloadPane.Visibility = showSettings || showPlugins ? Visibility.Collapsed : Visibility.Visible;
        SearchPanel.Visibility = DownloadPane.Visibility;
        SettingsPane.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        PluginsPane.Visibility = showPlugins ? Visibility.Visible : Visibility.Collapsed;
        if (showSettings || showPlugins)
        {
            SectionTitle.Text = showPlugins ? "插件" : "设置";
            return;
        }

        var (title, emptyTitle) = section switch
        {
            "Completed" => ("已完成", "还没有已完成的下载"),
            "Stopped" => ("失败与取消", "没有失败或取消的下载"),
            _ => ("进行中", "当前没有进行中的下载")
        };
        int count = DownloadList.Items.Count;
        SectionTitle.Text = title;
        DownloadList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = search.Length > 0 ? "没有匹配的下载" : emptyTitle;
        EmptyHint.Text = search.Length > 0 ? "试试其他关键词，或按 Esc 清除搜索。" : "在 Edge 视频上点击「下载」，或在上方粘贴链接。";
        EmptyHint.Visibility = section == "Active" || search.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(DownloadFooter, count == 0 ? 1 : 2);
        DownloadFooter.Margin = count == 0 ? new Thickness(0, 0, 0, 24) : default;
        bool history = section == "Stopped";
        int stopped = failedCount + canceledCount;
        HistoryButton.Visibility = history || (section == "Active" && search.Length == 0 && stopped > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        string kind = failedCount == 0 ? "取消" : canceledCount == 0 ? "失败" : "失败和取消";
        HistoryButton.Content = history ? "返回进行中" : $"查看{kind}记录（{stopped}）";
    }

    private void ToggleStoppedHistory(object sender, RoutedEventArgs e)
    {
        if (section == "Stopped")
        {
            ShowActiveDownloads();
            ActiveSection.Focus();
            return;
        }
        ActiveSection.IsChecked = false;
        NavigateTo("Stopped");
        if (DownloadList.Items.Count == 0) return;
        var selected = DownloadList.Items.OfType<DownloadRow>().FirstOrDefault(row => row.HasError) ?? DownloadList.Items[0];
        DownloadList.SelectedItem = selected;
        DownloadList.ScrollIntoView(selected);
        DownloadList.Focus();
    }

    private void ShowActiveDownloads()
    {
        SearchBox.Clear();
        ActiveSection.IsChecked = true;
    }

    private void AdjustLayout(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 850;
        NavigationColumn.Width = new GridLength(compact ? 170 : 202);
        Workspace.Margin = compact ? new Thickness(20, 36, 20, 12) : new Thickness(32, 42, 32, 18);
        SearchPanel.Width = compact ? 146 : 204;
        SectionTitle.FontSize = compact ? 25 : 29;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ClearSearchButton is null) return;
        ClearSearchButton.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string next = SearchBox.Text.Trim();
        if (search == next) return;
        search = next;
        view.Refresh();
        UpdateSection();
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void HandleWindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DownloadPane.IsVisible && (SearchBox.Text.Length > 0 || section == "Stopped") &&
            Keyboard.Modifiers == ModifierKeys.None)
        {
            if (SearchBox.Text.Length > 0) SearchBox.Clear();
            else ToggleStoppedHistory(sender, e);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.L or Key.F)
        {
            if (!DownloadPane.IsVisible) ActiveSection.IsChecked = true;
            var field = e.Key == Key.F ? SearchBox : UrlBox;
            field.Focus();
            field.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox)
        {
            return;
        }

        if (!DownloadPane.IsVisible)
            ActiveSection.IsChecked = true;

        UrlBox.Focus();
        UrlBox.SelectAll();
        try { UrlBox.Paste(); }
        catch (ExternalException) { ShowDownloadFeedback("暂时无法读取剪贴板，请重试。", isError: true); }
        e.Handled = true;
    }

    private void DownloadUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (PostButton is not null)
            PostButton.Visibility = PostAddress.Parse(UrlBox.Text.Trim()) is null ? Visibility.Collapsed : Visibility.Visible;
        if (VideoOnlyButton is not null)
            VideoOnlyButton.Visibility = DownloadQueue.BilibiliVideoOnlyUrl(UrlBox.Text.Trim()) is null
                ? Visibility.Collapsed : Visibility.Visible;
        if (DownloadFeedback is not null)
            HideFeedback();
    }

    private void OpenPost(object sender, RoutedEventArgs e)
    {
        string address = UrlBox.Text.Trim();
        if (PostAddress.Parse(address) is not { } post) return;
        var reply = ShowPost(post, [], address);
        if (!reply.Ok) ShowDownloadFeedback(reply.Error!, true);
    }

    internal Task<BridgeReply> OpenPostFromEdgeAsync(PostAddress post, Protocol.PostHint[] hints, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => ShowPost(post, hints, null), DispatcherPriority.Normal, token).Task;

    private BridgeReply ShowPost(PostAddress post, Protocol.PostHint[] hints, string? typedAddress)
    {
        if (windowClosed || startingUpdater || preparingUpdate)
            return new(false, "SavePop 正在关闭或更新，请稍后再试。");
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (postPicker is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing.Post.Url == post.Url && existing.Post.Requested == post.Requested
                ? new(true) : new(false, "请先完成或关闭当前的选择下载窗口。");
        }
        var picker = new PostPicker(queue, post, hints);
        if (typedAddress is null)
        {
            // Browser requests can arrive while the main window is on another monitor.
            // Make the picker directly reachable from the taskbar even if Edge retains focus.
            picker.ShowInTaskbar = true;
            picker.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        else
        {
            picker.Owner = this;
        }
        postPicker = picker;
        picker.Closed += (_, _) =>
        {
            postPicker = null;
            if (picker.Added == 0 || windowClosed) return;
            if (typedAddress is not null && UrlBox.Text.Trim() == typedAddress) UrlBox.Clear();
            ShowActiveDownloads();
            ShowDownloadFeedback($"已加入 {picker.Added} 项下载。", false);
        };
        picker.Show();
        picker.Activate();
        return new(true);
    }

    private async void AddDownload(object sender, RoutedEventArgs e) => await AddDownloadAsync();

    private async void AddVideoOnly(object sender, RoutedEventArgs e) => await AddDownloadAsync(videoOnly: true);

    private async void AddDownloadOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        if (Keyboard.Modifiers == ModifierKeys.Control && PostButton.IsVisible)
        {
            OpenPost(sender, e);
            return;
        }
        await AddDownloadAsync();
    }

    private void RefreshAudioActions()
    {
        AudioButton.Visibility = queue.Plugins.AudioFormatsFor(null).Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in rows) row.RefreshActions();
    }

    private void OpenAudioMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || windowClosed) return;
        var row = button == AudioButton ? null : button.DataContext as DownloadRow;
        var source = row is not null ? row.Source : Protocol.BridgeFrames.ReadSource(UrlBox.Text.Trim());
        if (source is null)
        {
            ShowDownloadFeedback("请先粘贴有效的视频网址或直链。", true);
            UrlBox.Focus();
            return;
        }
        var formats = queue.Plugins.AudioFormatsFor(source);
        if (formats.Count == 0)
        {
            ShowDownloadFeedback("当前网站没有可用的音频格式，请检查「插件」设置。", true);
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            MinWidth = 172,
            FontFamily = FontFamily,
            FontSize = 13,
            Background = (Brush)FindResource("Canvas"),
            BorderBrush = (Brush)FindResource("Rule")
        };
        AutomationProperties.SetName(menu, "选择音频格式");
        if (row is null && formats.Contains(Protocol.AudioFormats.Original) &&
            PostAddress.Parse(source.AbsoluteUri) is { SupportsTikTokSound: true })
        {
            var sound = new MenuItem
            {
                Header = "下载 TikTok 配乐",
                Tag = "tiktok-sound",
                MinHeight = 32,
                ToolTip = "保存帖子关联的独立音源。TikTok 提供的版本可能短于正式发行的歌曲。"
            };
            AutomationProperties.SetName(sound, "下载 TikTok 配乐");
            sound.Click += async (_, _) => await AddDownloadAsync(Protocol.AudioFormats.Original, tikTokSound: true);
            menu.Items.Add(sound);
            menu.Items.Add(new Separator());
        }
        foreach (var format in formats)
        {
            string name = DownloadRow.AudioLabel(format);
            var option = new MenuItem
            {
                Header = name,
                Tag = format,
                MinHeight = 32,
                ToolTip = format switch
                {
                    Protocol.AudioFormats.Mp3 => "通用 MP3，高品质可变码率",
                    Protocol.AudioFormats.M4a => "AAC 或 ALAC 音轨直接复制，其他编码转为 AAC",
                    _ => "不转码，按来源编码自动选择文件类型"
                }
            };
            AutomationProperties.SetName(option, name);
            option.Click += async (_, _) =>
            {
                if (row is null) await AddDownloadAsync(format);
                else await ExtractLocalAudioAsync(row.Id, format);
            };
            menu.Items.Add(option);
        }
        button.ContextMenu = menu;
        menu.Closed += (_, _) => button.ContextMenu = null;
        menu.IsOpen = true;
    }

    private async Task ExtractLocalAudioAsync(Guid videoId, string format)
    {
        if (windowClosed) return;
        try
        {
            var result = await queue.ExtractAudioAsync(videoId, format, windowLifetime.Token);
            if (windowClosed) return;
            if (result.Ok && DownloadPane.IsVisible) ShowActiveDownloads();
            ShowDownloadFeedback(result.Ok ? $"已加入{DownloadRow.AudioLabel(format)}提取任务。" :
                result.Error ?? "无法提取音频。", !result.Ok);
        }
        catch (OperationCanceledException) when (windowClosed) { }
    }

    private async Task AddDownloadAsync(string? format = null, bool tikTokSound = false, bool videoOnly = false)
    {
        if (!AddDownloadButton.IsEnabled || windowClosed)
            return;

        string address = UrlBox.Text.Trim();
        if (address.Length == 0)
        {
            ShowDownloadFeedback("请粘贴视频网址或直链。", isError: true);
            UrlBox.Focus();
            return;
        }

        VideoOnlyButton.IsEnabled = PostButton.IsEnabled = AudioButton.IsEnabled = AddDownloadButton.IsEnabled = false;
        if (format is null && !videoOnly) AddDownloadButton.Content = "添加中…";
        try
        {
            var request = new DownloadRequest(address, AudioFormat: format) { TikTokSound = tikTokSound, VideoOnly = videoOnly };
            var result = await queue.EnqueueAsync(request, windowLifetime.Token);
            if (windowClosed)
                return;

            if (result.Ok)
            {
                if (UrlBox.Text.Trim() == address)
                    UrlBox.Clear();
                if (DownloadPane.IsVisible) ShowActiveDownloads();
            }
            if (result.Ok ? UrlBox.Text.Length == 0 : UrlBox.Text.Trim() == address)
                ShowDownloadFeedback(result.Ok ? (videoOnly ? "已加入仅视频下载任务，不含音轨。" :
                    format is null ? "已加入下载队列。" :
                    tikTokSound ? "已加入 TikTok 配乐下载任务。" :
                    $"已加入{DownloadRow.AudioLabel(format)}提取任务。") : result.Error ?? "无法添加此下载。", !result.Ok);
        }
        catch (OperationCanceledException) when (windowClosed) { }
        finally
        {
            if (!windowClosed)
            {
                VideoOnlyButton.IsEnabled = PostButton.IsEnabled = AudioButton.IsEnabled = AddDownloadButton.IsEnabled = true;
                AddDownloadButton.Content = "添加下载";
            }
        }
    }

    private async void CancelDownload(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadRow row })
            return;

        var id = row.Id;
        var result = await Task.Run(() => queue.Cancel(id));
        if (windowClosed) return;
        if (result.Ok)
            DownloadFeedback.Visibility = Visibility.Collapsed;
        else
            ShowDownloadFeedback(result.Error ?? "无法取消此下载。", isError: true);
    }

    private async void RemoveDownload(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadRow row })
            await ConfirmRemovalAsync(row);
    }

    private async void DownloadListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        // A focused row button can belong to a different item than the last selection.
        var item = ItemsControl.ContainerFromElement(DownloadList, e.OriginalSource as DependencyObject);
        var row = (item as ListBoxItem)?.DataContext as DownloadRow ?? DownloadList.SelectedItem as DownloadRow;
        if (row is not null) await ConfirmRemovalAsync(row);
    }

    private async Task ConfirmRemovalAsync(DownloadRow row)
    {
        if (windowClosed || !removing.Add(row.Id)) return;
        try
        {
            // Snapshot intent before the dialog. A retry must not inherit permission to cancel.
            bool cancelActive = row.IsActive;
            var dialog = new RemoveDownloadWindow(row) { Owner = this };
            if (dialog.ShowDialog() != true || windowClosed) return;
            var result = await queue.RemoveAsync(row.Id, cancelActive, windowLifetime.Token);
            if (windowClosed) return;
            ShowDownloadFeedback(result.Ok ? "已删除下载记录，保留本地文件。" :
                result.Error ?? "无法删除下载记录。", !result.Ok);
        }
        catch (OperationCanceledException) when (windowClosed) { }
        finally { removing.Remove(row.Id); }
    }

    private async void RetryDownload(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadRow { CanRetry: true } row })
            await ShowRetryResultAsync(queue.RetryAsync(row.Id, windowLifetime.Token));
    }

    private async void RetryWithYouTubeSignIn(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadRow { CanRetryWithYouTubeSignIn: true } row })
            return;

        var picker = new YouTubeRetryWindow(queue.Snapshot(), row.Id) { Owner = this };
        if (picker.SelectedIds.Length == 0 || picker.ShowDialog() != true || windowClosed) return;
        await ShowRetryResultAsync(queue.RetryYouTubeSelectionAsync(picker.SelectedIds, picker.SelectedFile, windowLifetime.Token));
    }

    private async Task ShowRetryResultAsync(Task<BridgeReply> request)
    {
        try
        {
            var result = await request;
            if (windowClosed)
                return;

            if (result.Ok)
            {
                if (section == "Stopped") ShowActiveDownloads();
                DownloadFeedback.Visibility = Visibility.Collapsed;
            }
            else
                ShowDownloadFeedback(result.Error ?? "无法重试此下载。", isError: true);
        }
        catch (OperationCanceledException) when (windowClosed) { }
    }

    private void ShowDownloadFeedback(string message, bool isError)
    {
        feedbackTimer.Stop();
        DownloadFeedback.Text = message;
        DownloadFeedback.Foreground = (Brush)FindResource(isError ? "Danger" : "Success");
        DownloadFeedback.Visibility = Visibility.Visible;
        if (!isError) feedbackTimer.Start();
    }

    private void HideFeedback(object? sender = null, EventArgs? e = null)
    {
        feedbackTimer.Stop();
        DownloadFeedback.Visibility = Visibility.Collapsed;
    }

    private void RefreshSettingsControls()
    {
        refreshingSettings = true;
        try
        {
            var current = settings.Current;
            var directory = current.DownloadsDirectory;
            DownloadsPathBox.Text = directory;
            DownloadsPathBox.ToolTip = directory;
            FolderButton.ToolTip = directory;
            ChooseDownloadsButton.IsEnabled = !settings.IsDownloadsDirectoryOverridden;
            ResetDownloadsButton.IsEnabled = !settings.IsDownloadsDirectoryOverridden &&
                !string.Equals(directory, settings.DefaultDownloadsDirectory, StringComparison.OrdinalIgnoreCase);
            DownloadsPathHint.Text = settings.IsDownloadsDirectoryOverridden
                ? "当前下载位置由启动配置指定。" : "更改后，新的下载任务会保存到此位置。";
            VideoQualityBox.SelectedIndex = Array.IndexOf(VideoQualityLimits, current.MaximumVideoHeight);
            DownloadConcurrencyBox.SelectedIndex = current.MaximumConcurrentDownloads - 1;
            AutoUpdateCheckBox.IsChecked = current.CheckUpdatesAutomatically;
            RefreshCaptureSettings(current.FileCapture);
        }
        finally
        {
            refreshingSettings = false;
        }
    }

    private bool SaveSettings(SavePopSettings next)
    {
        try
        {
            settings.Save(next);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RefreshSettingsControls();
            MessageBox.Show(this, "无法保存设置，请检查所选文件夹和应用设置目录是否可以写入。",
                "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var current = settings.Current;
        queue.UpdatePreferences(new DownloadPreferences(current.DownloadsDirectory, current.MaximumVideoHeight,
            current.MaximumConcurrentDownloads));
        RefreshSettingsControls();
        UpdateStorageNotice();
        return true;
    }

    private void RevealDirectoryName(object sender, EventArgs e)
    {
        if (sender is TextBox field)
            field.Dispatcher.InvokeAsync(() =>
            {
                if (field.IsVisible && !field.IsKeyboardFocused)
                    field.ScrollToHorizontalOffset(field.ExtentWidth);
            }, DispatcherPriority.Loaded);
    }

    private void ChooseDownloadsFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择下载文件夹" };
        var directory = settings.Current.DownloadsDirectory;
        if (Directory.Exists(directory))
            dialog.InitialDirectory = directory;

        if (dialog.ShowDialog(this) == true)
            SaveSettings(settings.Current with { DownloadsDirectory = dialog.FolderName });
    }

    private void ResetDownloadsFolder(object sender, RoutedEventArgs e) =>
        SaveSettings(settings.Current with { DownloadsDirectory = settings.DefaultDownloadsDirectory });

    private void ChangeVideoQuality(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingSettings && IsLoaded && VideoQualityBox.SelectedIndex >= 0)
            SaveSettings(settings.Current with { MaximumVideoHeight = VideoQualityLimits[VideoQualityBox.SelectedIndex] });
    }

    private void ChangeDownloadConcurrency(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingSettings && IsLoaded && DownloadConcurrencyBox.SelectedIndex >= 0)
            SaveSettings(settings.Current with { MaximumConcurrentDownloads = DownloadConcurrencyBox.SelectedIndex + 1 });
    }

    private async void ChangeAutomaticUpdateCheck(object sender, RoutedEventArgs e)
    {
        if (refreshingSettings || !IsLoaded)
            return;

        bool enabled = AutoUpdateCheckBox.IsChecked == true;
        if (!SaveSettings(settings.Current with { CheckUpdatesAutomatically = enabled }))
            return;

        if (enabled)
        {
            updateTimer.Start();
            await CheckForUpdateAsync();
        }
        else
        {
            updateTimer.Stop();
        }
    }

    private void OpenDownloads(object sender, RoutedEventArgs e) => OpenFolder(settings.Current.DownloadsDirectory);

    private void OpenEdgeFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = EdgeBundle.DirectoryFor(AppContext.BaseDirectory);
            if (!File.Exists(Path.Combine(folder, "manifest.json")))
                EdgeBundle.Apply(AppContext.BaseDirectory, static () => { });
            OpenFolder(folder);
        }
        catch (Exception ex) when (IsUpdateError(ex) || ex is FormatException or KeyNotFoundException)
        {
            ShowOpenError("无法准备 Edge 扩展目录，请检查目录内容和写入权限。");
        }
    }

    private void ShowFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path })
        {
            return;
        }

        if (!File.Exists(path))
        {
            MessageBox.Show(this, "文件可能已被移动或删除。", "找不到文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch (Win32Exception ex)
        {
            ShowOpenError(ex.Message);
        }
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            ShowOpenError(ex.Message);
        }
    }

    private void ShowOpenError(string reason) =>
        MessageBox.Show(this, reason, "无法打开文件夹", MessageBoxButton.OK, MessageBoxImage.Information);

    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        bool isMaximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = Geometry.Parse(isMaximized
            ? "M 0,2 L 6,2 L 6,8 L 0,8 Z M 2,2 L 2,0 L 8,0 L 8,6 L 6,6"
            : "M 0,0 L 8,0 L 8,8 L 0,8 Z");
        var label = isMaximized ? "还原窗口" : "最大化";
        MaximizeButton.ToolTip = label;
        AutomationProperties.SetName(MaximizeButton, label);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (startingUpdater)
        {
            e.Cancel = true;
        }
        else if (!queue.TryBeginClose(interruptActiveDownloads: false))
        {
            e.Cancel = MessageBox.Show(
                this, "还有下载正在进行或等待中。关闭窗口会中断这些下载。", "关闭 SavePop",
                MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel) != MessageBoxResult.OK;
            if (!e.Cancel)
                e.Cancel = !queue.TryBeginClose(interruptActiveDownloads: true);
        }

        base.OnClosing(e);
        if (e.Cancel)
            queue.EndClose();
    }

    protected override void OnClosed(EventArgs e)
    {
        windowClosed = true;
        if (postPicker is { Owner: null } picker) picker.Close();
        feedbackTimer.Stop();
        feedbackTimer.Tick -= HideFeedback;
        updateTimer.Stop();
        windowLifetime.Cancel();
        windowLifetime.Dispose();
        queue.Changed -= QueueChanged;
        base.OnClosed(e);
    }
}
