using System.Windows;
using SavePop.Core;

namespace SavePop.App;

internal partial class RemoveDownloadWindow : Window
{
    public RemoveDownloadWindow(DownloadRow row)
    {
        InitializeComponent();
        bool cancelActive = row.IsActive;
        ItemTitle.Text = row.Title;
        Heading.Text = cancelActive ? "停止任务并删除记录？" : "删除这条下载记录？";
        Explanation.Text = row.Status switch
        {
            DownloadStatus.Completed => "只从下载列表中移除，不会删除本地文件。",
            DownloadStatus.Canceled or DownloadStatus.Failed => "删除后无法从此记录重试，已有的续传进度将丢失。已保存的文件会保留。",
            _ => "任务将停止，已有的续传进度将丢失。已保存的文件会保留。"
        };
        Confirm.Content = cancelActive ? "停止并删除" : "删除记录";
        Loaded += (_, _) => Back.Focus();
    }

    private void ConfirmRemoval(object sender, RoutedEventArgs e) => DialogResult = true;
}
