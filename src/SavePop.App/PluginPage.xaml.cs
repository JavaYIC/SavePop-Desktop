using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using SavePop.Core;

namespace SavePop.App;

public partial class PluginPage : UserControl
{
    private sealed class Row(InstalledPlugin entry)
    {
        public string Id => entry.Plugin.Id;
        public string Name => entry.Plugin.Name;
        public bool BuiltIn => entry.IsBuiltIn;
        public bool IsAudio => entry.Plugin.AudioFormats.HasValue;
        public bool Enabled { get; set; } = entry.Enabled;
        public string Badge => BuiltIn ? "内置" : "v" + entry.Plugin.Version;
        public string RemoveLabel => "移除 " + Name;
        public string Scope => entry.Plugin.Hosts[0] == "*" ? "所有网站" : string.Join(" · ", entry.Plugin.Hosts);
        public string Summary
        {
            get
            {
                if (BuiltIn && IsAudio)
                    return "从链接或已完成的视频提取 MP3、M4A 或原始音轨。网页悬浮按钮仍下载 MP4。";
                if (BuiltIn) return "将下载分别保存到「B站」「YouTube」「知乎」等子文件夹，其他网站按域名归档。";
                var effects = new List<string>();
                if (entry.Plugin.AudioFormats is { } formats)
                    effects.Add("可提取 " + string.Join("、", formats.Select(DownloadRow.AudioLabel)));
                if (entry.Plugin.Folder is { } folder) effects.Add($"存入「{folder}」文件夹");
                if (entry.Plugin.MaximumVideoHeight is { } height) effects.Add($"网页视频最高 {height}p");
                return string.Join("，", effects) + "。";
            }
        }
    }

    private DownloadPlugins plugins = null!;
    private bool busy;

    public PluginPage() => InitializeComponent();
    internal event Action? CatalogChanged;

    internal void Initialize(DownloadPlugins catalog)
    {
        plugins = catalog;
        RefreshList();
        if (plugins.LoadWarning is { } warning) ShowMessage(warning, true);
    }

    private void RefreshList()
    {
        PluginList.ItemsSource = plugins.Snapshot().Select(entry => new Row(entry)).ToList();
        UpdateControls();
        CatalogChanged?.Invoke();
    }

    private void UpdateControls()
    {
        var entries = plugins.Snapshot();
        PluginCount.Text = $"已启用 {entries.Count(item => item.Enabled)} / {entries.Count}";
        bool damaged = plugins.LoadWarning is not null;
        ImportButton.IsEnabled = PluginList.IsEnabled = !busy && !damaged;
        ResetButton.Visibility = damaged ? Visibility.Visible : Visibility.Collapsed;
        ResetButton.IsEnabled = ExampleButton.IsEnabled = !busy;
    }

    private void ShowMessage(string text, bool error = false)
    {
        Notice.Background = (Brush)FindResource(error ? "ErrorSurface" : "Tint");
        Feedback.Foreground = (Brush)FindResource(error ? "Danger" : "Accent");
        Feedback.Text = text;
        Notice.Visibility = Visibility.Visible;
        UIElementAutomationPeer.FromElement(Feedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async Task<bool> RunAsync(Action action, string? success = null)
    {
        if (busy) return false;
        busy = true;
        UpdateControls();
        try
        {
            await Task.Run(action);
            if (success is not null) ShowMessage(success);
            else Notice.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (InvalidDataException error) { ShowMessage(error.Message, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowMessage("无法读写插件文件，请检查文件权限、占用情况和可用空间。", true);
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
        return false;
    }

    private async void ImportPlugin(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "导入 SavePop 插件",
            Filter = "SavePop 插件 (*.savepop.json;*.json)|*.savepop.json;*.json",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await ImportAsync(picker.FileName);
    }

    internal async Task<bool> ImportAsync(string filename)
    {
        DownloadPlugin? added = null;
        if (!await RunAsync(() => added = plugins.Import(filename))) return false;
        RefreshList();
        PluginScroll.ScrollToTop();
        ShowMessage($"已导入「{added!.Name}」。确认规则后可打开右侧开关。");
        return true;
    }

    private async void ExportExample(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog
        {
            Title = "导出示例插件",
            Filter = "SavePop 插件 (*.savepop.json)|*.savepop.json",
            FileName = "bilibili-study.savepop.json",
            DefaultExt = ".savepop.json",
            OverwritePrompt = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await ExportAsync(picker.FileName);
    }

    internal Task<bool> ExportAsync(string filename) => RunAsync(() =>
    {
        using var input = typeof(PluginPage).Assembly.GetManifestResourceStream("SavePop.PluginExample.json")
            ?? throw new InvalidDataException("找不到示例文件，请检查 SavePop 安装包。");
        using var output = new FileStream(filename, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }, "已导出「B站学习视频」示例，可直接导入或编辑后再导入。");

    private async void TogglePlugin(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Row row } toggle) return;
        bool enabled = toggle.IsChecked == true;
        if (!toggle.IsLoaded || enabled == row.Enabled) return;
        if (await RunAsync(() => plugins.SetEnabled(row.Id, enabled)))
        {
            row.Enabled = enabled;
            CatalogChanged?.Invoke();
        }
        toggle.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    private async void RemovePlugin(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Row { BuiltIn: false } row }) return;
        if (MessageBox.Show(Window.GetWindow(this),
            $"移除「{row.Name}」？\n原始插件文件和已有下载都会保留。", "移除插件",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await RemoveAsync(row.Id);
    }

    internal async Task<bool> RemoveAsync(string id)
    {
        if (!await RunAsync(() => plugins.Remove(id), "已移除插件，已有下载不受影响。")) return false;
        RefreshList();
        return true;
    }

    private async void ResetStore(object sender, RoutedEventArgs e)
    {
        if (await RunAsync(plugins.ResetDamagedStore, "已保留原配置并重置插件。"))
            RefreshList();
    }
}
