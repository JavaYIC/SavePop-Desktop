using System.Windows;

namespace SavePop.App;

internal partial class RemoveDownloadWindow : Window
{
    public RemoveDownloadWindow(string title, bool cancelActive)
    {
        InitializeComponent();
        ItemTitle.Text = title;
        Heading.Text = cancelActive ? "停止任务并删除记录？" : "删除这条下载记录？";
        Explanation.Text = cancelActive
            ? "任务将停止，删除后无法从此记录重试。已保存的文件会保留。"
            : "只从下载列表中移除，不会删除本地文件。";
        Confirm.Content = cancelActive ? "停止并删除" : "删除记录";
        Loaded += (_, _) => Back.Focus();
    }

    private void ConfirmRemoval(object sender, RoutedEventArgs e) => DialogResult = true;
}
