using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using SavePop.Core;

namespace SavePop.App;

public sealed class DownloadRow : INotifyPropertyChanged
{
    private DownloadState state;

    private readonly DownloadPlugins? plugins;

    public DownloadRow(DownloadState state, DownloadPlugins? plugins = null)
    {
        this.state = state;
        this.plugins = plugins;
    }

    public Guid Id => state.Id;
    public string Title => state.Title;
    public DownloadStatus Status => state.Status;
    public double Percent => Math.Clamp(state.Percent ?? 0, 0, 100);
    private bool RenewingFile => Status == DownloadStatus.Preparing && state.File is not null && state.Percent.HasValue;
    public bool HasProgress => RenewingFile || (Status == DownloadStatus.Downloading && state.Percent.HasValue);
    public string Error => HasError ? state.Detail ?? "请重试此任务" : "";
    public bool HasError => Status == DownloadStatus.Failed;
    public string? FilePath => state.FilePath;
    public bool CanShowFile => Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(FilePath);
    private string? AudioFormat => state.Preferences?.AudioFormat;
    private bool IsGif => state.Media?.Kind == PostMediaKind.Gif ||
        FilePath?.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) == true;
    private string MediaDescription => state.Media?.Kind switch
    {
        _ when state.File is { } file => Path.GetExtension(file.Name)[1..].ToUpperInvariant() + " 文件",
        PostMediaKind.Photo => "图片",
        _ when IsGif => "GIF",
        PostMediaKind.Video => "MP4",
        _ when state.Preferences?.VideoOnly == true => "仅视频 MP4",
        _ when state.Preferences?.TikTokSound == true => FilePath is null ? "TikTok 配乐" :
            $"TikTok 配乐（{Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant()}）",
        _ => AudioDescription
    };
    internal Uri? Source => Protocol.BridgeFrames.ReadSource(state.Url);
    public bool CanExtractAudio => CanShowFile && state.File is null && AudioFormat is null && state.Preferences?.VideoOnly != true && Source is { } source &&
        FilePath!.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
        plugins?.AudioFormatsFor(source).Count > 0;
    internal void RefreshActions() => PropertyChanged?.Invoke(this, new(nameof(CanExtractAudio)));
    internal static string AudioLabel(string format) => format switch
    {
        Protocol.AudioFormats.Mp3 => "MP3",
        Protocol.AudioFormats.M4a => "M4A",
        Protocol.AudioFormats.Original => "原始音轨",
        _ => "音频"
    };
    private string AudioDescription => AudioFormat == Protocol.AudioFormats.Original && FilePath is not null
        ? $"原始音轨（{Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant()}）"
        : AudioFormat is null ? "" : AudioLabel(AudioFormat);
    public bool CanCancel => Status is DownloadStatus.Queued or DownloadStatus.Preparing or
        DownloadStatus.Downloading or DownloadStatus.Merging;
    public bool CanRetry => state.CanRetry && Status is (DownloadStatus.Failed or DownloadStatus.Canceled);
    public bool CanRetryWithYouTubeSignIn => DownloadQueue.YouTubeVerificationUrl(state) is not null;
    public bool IsActive => IsWaitingOrRunning(Status);
    public DateTimeOffset SortTime => state.CompletedAt ?? state.CreatedAt;
    public string AccessibleName => Title + (MediaDescription.Length == 0 ? "" : "，" + MediaDescription) +
        "，" + StatusLabel + (HasError ? "，" + Error : "");
    public bool Matches(string query) => query.Length == 0 ||
        Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        state.Url.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        MediaDescription.Contains(query, StringComparison.OrdinalIgnoreCase);
    public string Summary => MediaDescription.Length == 0 ? Activity : $"{MediaDescription}  ·  {Activity}";
    private string Activity
    {
        get
        {
            if (Status == DownloadStatus.Downloading && FormatTransfer() is { } transfer)
                return state.Detail is { } stage && (stage.Contains("分片") || stage == "正在下载音频")
                    ? $"{stage}  ·  {transfer}" : transfer;

            if (IsActive && !string.IsNullOrWhiteSpace(state.Detail))
            {
                return state.Detail;
            }

            var time = SortTime.ToLocalTime();
            var label = time.Date == DateTime.Today ? time.ToString("HH:mm") : time.ToString("M月d日 HH:mm");
            return Uri.TryCreate(state.Url, UriKind.Absolute, out var uri) ? $"{uri.Host}  ·  {label}" : label;
        }
    }

    private string? FormatTransfer()
    {
        string? speed = state.BytesPerSecond is { } bytes && double.IsFinite(bytes) && bytes > 0
            ? bytes switch
            {
                >= 1_000_000 => $"{bytes / 1_000_000.0:0.0} MB/s",
                >= 1_000 => $"{bytes / 1_000.0:0.0} KB/s",
                _ => $"{bytes:0} B/s"
            }
            : null;
        string? remaining = state.EstimatedRemaining is { } time && time > TimeSpan.Zero
            ? $"剩余约 {FormatRemaining(time)}" : null;
        return speed is null ? remaining : remaining is null ? speed : $"{speed}  ·  {remaining}";
    }

    private static string FormatRemaining(TimeSpan time)
    {
        long seconds = (long)Math.Ceiling(time.TotalSeconds);
        if (seconds >= 3600)
            return $"{seconds / 3600} 小时 {seconds / 60 % 60} 分";

        return seconds >= 60 ? $"{seconds / 60} 分 {seconds % 60} 秒" : $"{seconds} 秒";
    }

    public string StatusLabel => Status switch
    {
        DownloadStatus.Queued => "等待下载",
        DownloadStatus.Preparing when RenewingFile => $"续传中 {Percent:0}%",
        DownloadStatus.Preparing => state.File is null ? "正在解析" : "正在连接",
        DownloadStatus.Downloading when HasProgress => $"下载中 {Percent:0}%",
        DownloadStatus.Downloading => "下载中",
        DownloadStatus.Merging when state.Media?.Kind == PostMediaKind.Gif => "生成动图",
        DownloadStatus.Merging when state.Preferences?.TikTokSound == true => "正在校验",
        DownloadStatus.Merging when state.Preferences?.VideoOnly == true => "正在封装",
        DownloadStatus.Merging => AudioFormat is not null ? "正在提取" : "正在合并",
        DownloadStatus.Canceling => "正在取消",
        DownloadStatus.Canceled => "已取消",
        DownloadStatus.Completed => "已完成",
        DownloadStatus.Failed => "下载失败",
        _ => ""
    };

    public string Glyph => Status switch
    {
        DownloadStatus.Completed when state.File is not null => "\uE8A5",
        DownloadStatus.Completed when AudioFormat is not null => "\uE8D6",
        DownloadStatus.Completed when state.Media?.Kind == PostMediaKind.Photo || IsGif => "\uEB9F",
        DownloadStatus.Completed => "\uE8B2",
        DownloadStatus.Failed => "\uE7BA",
        DownloadStatus.Canceled or DownloadStatus.Canceling => "\uE711",
        DownloadStatus.Downloading => "\uE896",
        DownloadStatus.Merging => "\uE895",
        _ => "\uE823"
    };
    public Brush IconSurface => Resource(Status == DownloadStatus.Failed ? "ErrorSurface" :
        IsActive ? "Tint" : "Hover");
    public Brush StatusColor => Resource(Status switch
    {
        DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Preparing => "Accent",
        DownloadStatus.Completed => "Success",
        DownloadStatus.Failed => "Danger",
        _ => "Muted"
    });

    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool Update(DownloadState updated)
    {
        if (state == updated)
        {
            return false;
        }

        var sortTime = SortTime;
        var status = Status;
        state = updated;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        return SortTime != sortTime || Status != status;
    }

    internal static bool IsWaitingOrRunning(DownloadStatus status) =>
        status is DownloadStatus.Queued or DownloadStatus.Preparing or DownloadStatus.Downloading or
            DownloadStatus.Merging or DownloadStatus.Canceling;

    private static Brush Resource(string name) => (Brush)Application.Current.FindResource(name);
}
