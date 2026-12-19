using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SavePop.Core;

namespace SavePop.App;

internal partial class YouTubeRetryWindow : Window
{
    private sealed class Choice(DownloadState row, Uri watch, bool selected, Action refresh)
    {
        public Guid Id => row.Id;
        public Uri Watch => watch;
        public string Title => row.Title;
        public string Detail => $"{Format}  ·  {watch.Query[3..]}";
        public string Description => $"{Title}，{Detail}";
        private string Format => row.Preferences?.AudioFormat is { } audio ? DownloadRow.AudioLabel(audio) :
            row.Preferences?.MaximumVideoHeight is { } height ? $"MP4 · 最高 {height}p" : "MP4 · 最高画质";
        public bool Selected
        {
            get => selected;
            set { selected = value; refresh(); }
        }
    }

    private readonly Choice[] items;
    internal Guid[] SelectedIds => items.Where(x => x.Selected).Select(x => x.Id).ToArray();
    internal string? SelectedFile { get; private set; }

    public YouTubeRetryWindow(IReadOnlyList<DownloadState> rows, Guid current)
    {
        InitializeComponent();
        items = rows.Select(row => (Row: row, Watch: DownloadQueue.YouTubeVerificationUrl(row)))
            .Where(item => item.Watch is not null)
            .OrderByDescending(item => item.Row.Id == current)
            .Select(item => new Choice(item.Row, item.Watch!, item.Row.Id == current, RefreshSelection))
            .ToArray();
        Choices.ItemsSource = items;
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        int count = items.Count(x => x.Selected);
        Count.Text = $"已选 {count} / {items.Length} 项";
        Guest.IsEnabled = Login.IsEnabled = count > 0;
    }

    private void OpenVideo(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Choice item }) return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Watch.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            ShowError("无法打开默认浏览器，请检查系统设置。");
        }
    }

    private void UseGuest(object sender, RoutedEventArgs e) => DialogResult = true;

    private void UseFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = $"为选中的 {SelectedIds.Length} 项选择自己的 YouTube 登录文件",
            Filter = "Netscape 格式的 Cookie 文件 (*.txt)|*.txt",
            AddToRecent = false,
            RestoreDirectory = true,
            DereferenceLinks = false
        };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            SelectedFile = picker.FileName;
            DialogResult = true;
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException)
        {
            ShowError("无法使用该登录文件，请检查文件和读取权限。");
        }
    }

    private void ShowError(string message)
    {
        Problem.Text = message;
        Problem.Visibility = Visibility.Visible;
    }
}
