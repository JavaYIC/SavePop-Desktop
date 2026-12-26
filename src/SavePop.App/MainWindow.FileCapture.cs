using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SavePop.Core;

namespace SavePop.App;

public partial class MainWindow
{
    private static readonly string[] CommonTypes =
        ["exe", "zip", "rar", "7z", "pdf", "msi", "iso", "apk", "gz", "docx", "xlsx", "pptx", "mp3", "mp4"];
    private bool captureDraft;

    private void RefreshCaptureSettings(FileCaptureRules rules)
    {
        if (CaptureFormats.Children.Count == 0)
        {
            foreach (string type in CommonTypes)
            {
                string label = type.ToUpperInvariant();
                var box = new CheckBox { Tag = type, Content = label, Style = (Style)FindResource("CaptureFormat") };
                AutomationProperties.SetName(box, "接管 " + label);
                box.Checked += ChangeCaptureFormat;
                box.Unchecked += ChangeCaptureFormat;
                CaptureFormats.Children.Add(box);
            }
        }
        CaptureSwitch.IsChecked = rules.Enabled;
        var types = rules.Extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (CheckBox box in CaptureFormats.Children)
            box.IsChecked = types.Contains((string)box.Tag);
        CaptureSummary.Text = types.Length > 0 ? $"监听格式  ·  已选 {types.Length} 种" : "未选择格式，所有文件由 Edge 下载";
        if (captureDraft) return;
        CaptureCustom.Text = string.Join(" ", types.Except(CommonTypes)).ToUpperInvariant();
        CaptureSites.Text = rules.Sites;
        ApplyCaptureButton.IsEnabled = false;
        CaptureMessage("勾选立即生效，不影响视频悬浮按钮。");
    }

    private void ChangeCaptureSwitch(object sender, RoutedEventArgs e)
    {
        if (refreshingSettings || !IsLoaded) return;
        SaveSettings(settings.Current with { FileCapture = settings.Current.FileCapture with { Enabled = CaptureSwitch.IsChecked == true } });
    }

    private string SelectedTypes() => string.Join(' ', CaptureFormats.Children.OfType<CheckBox>()
        .Where(box => box.IsChecked == true).Select(box => (string)box.Tag));

    private void ChangeCaptureFormat(object sender, RoutedEventArgs e)
    {
        if (refreshingSettings || !IsLoaded) return;
        var current = settings.Current.FileCapture;
        string custom = string.Join(' ', current.Extensions.Split(' ').Except(CommonTypes));
        if (!SaveCapture(SelectedTypes() + " " + custom, current.Sites))
            RefreshSettingsControls();
    }

    private void CaptureInputChanged(object sender, TextChangedEventArgs e)
    {
        if (refreshingSettings || !IsLoaded) return;
        captureDraft = true;
        ApplyCaptureButton.IsEnabled = true;
        CaptureMessage("按 Enter 或点击「应用」保存输入。");
    }

    private void CaptureInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !captureDraft) return;
        e.Handled = true;
        ApplyCaptureInput(sender, e);
    }

    private void ApplyCaptureInput(object sender, RoutedEventArgs e)
    {
        if (!SaveCapture(SelectedTypes() + " " + CaptureCustom.Text, CaptureSites.Text)) return;
        captureDraft = false;
        RefreshSettingsControls();
        CaptureMessage("已保存，下次下载时生效。", "Success");
    }

    private bool SaveCapture(string types, string sites)
    {
        var rules = FileCaptureRules.Parse(CaptureSwitch.IsChecked == true, types.Trim(), sites, out var error);
        if (rules is not null) return SaveSettings(settings.Current with { FileCapture = rules });
        CaptureMessage(error!, "Danger");
        return false;
    }

    private void CaptureMessage(string text, string color = "Muted")
    {
        CaptureFeedback.Text = text;
        CaptureFeedback.Foreground = (Brush)FindResource(color);
    }
}
