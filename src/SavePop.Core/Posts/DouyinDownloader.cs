using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SavePop.Core;

internal sealed record DouyinClip(string Title, string PlaybackId, int Width, int Height, int Milliseconds);

internal static partial class PostParser
{
    internal static DouyinClip? ReadDouyin(string html, string id)
    {
        const string marker = "window._ROUTER_DATA";
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        var tail = html.AsSpan(start + marker.Length).TrimStart();
        if (tail.IsEmpty || tail[0] != '=') return null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(tail[1..].ToString()));
            using var doc = JsonDocument.ParseValue(ref reader);
            foreach (var loader in doc.RootElement.At("loaderData").Entries())
            {
                foreach (var item in loader.At("videoInfoRes", "item_list").Entries())
                {
                    if (item.At("aweme_id").Text() != id || item.At("images").Entries().Any()) continue;
                    var video = item.At("video");
                    // The share page also contains watermarked exports and recommendations.
                    // Use only the matched post's playback ID, never an arbitrary media URL.
                    if (video.At("play_addr", "uri").Text() is not { Length: >= 8 and <= 128 } key ||
                        !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) continue;
                    int width = video.At("width").Number(), height = video.At("height").Number();
                    int duration = video.At("duration").Number();
                    if (width <= 0 || height <= 0 || duration <= 0) continue;
                    string title = item.At("desc").Text()?.Trim() ?? "";
                    return new(DirectMp4Downloader.SafeFileStem(title.Length > 0 ? title : $"抖音 {id}"),
                        key, width, height, duration);
                }
            }
        }
        catch (JsonException) { }
        return null;
    }
}

internal static class DouyinDownloader
{
    // Douyin labels portrait and landscape renditions by their shorter side.
    // An unsupported high ratio can silently return a *smaller* preview.
    internal static IEnumerable<int> Qualities(DouyinClip clip, int? ceiling)
    {
        int target = Math.Min(Math.Min(clip.Width, clip.Height), ceiling ?? int.MaxValue);
        int[] levels = [540, 720, 1080, 1440, 2160];
        int first = levels.FirstOrDefault(n => n >= target, levels[^1]);
        return levels.Reverse().Where(n => n <= first && (ceiling is null || n <= ceiling));
    }

    internal static async Task<(string Path, string Title)> DownloadAsync(PostAddress post, PostNetwork network,
        int? ceiling, string work, string ffprobe, Action<string> title, Action<DownloadProgress> report, CancellationToken token)
    {
        report(new(DownloadStatus.Preparing, Detail: "正在读取抖音作品"));
        DouyinClip clip;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var page = await network.PageAsync(post, post.Url, timeout.Token).ConfigureAwait(false);
            clip = PostParser.ReadDouyin(page.Body, post.Id)
                ?? throw new DownloadException("未找到这条抖音视频，请确认是公开的视频作品链接。");
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            throw new DownloadException("读取抖音作品失败，请检查网络后重试。");
        }
        title(clip.Title);
        int target = Math.Min(Math.Min(clip.Width, clip.Height), ceiling ?? int.MaxValue);
        string? best = null;
        long pixels = 0;
        foreach (int ratio in Qualities(clip, ceiling))
        {
            token.ThrowIfCancellationRequested();
            var url = new Uri($"https://www.iesdouyin.com/aweme/v1/play/?video_id={clip.PlaybackId}&ratio={ratio}p&line=0");
            string temp = Path.Combine(work, $"douyin-{ratio}.mp4");
            await PostFile.TransferAsync(network, post, new MediaFile(url), true, temp, report, token).ConfigureAwait(false);
            report(new(DownloadStatus.Merging, Detail: "正在校验抖音画质与时长"));
            var (width, height) = await VerifyAsync(temp, work, ffprobe, clip.Milliseconds, token).ConfigureAwait(false);
            int resolution = Math.Min(width, height);
            if (resolution > ceiling || (long)width * height <= pixels)
            {
                File.Delete(temp);
                continue;
            }
            if (best is not null) File.Delete(best);
            pixels = (long)width * height;
            best = temp;
            if (resolution >= target) break;
        }
        if (best is null) throw new DownloadException("未找到符合画质设置的抖音 MP4。");
        return (best, clip.Title);
    }

    private static async Task<(int Width, int Height)> VerifyAsync(string path, string work, string ffprobe,
        int milliseconds, CancellationToken token)
    {
        var probe = VideoDownloader.CreateToolStartInfo(ffprobe, work,
            ["-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-select_streams", "V:0",
             "-show_entries", "stream=width,height,duration", "-of", "csv=p=0", path]);
        var lines = new List<string>();
        if (!VideoDownloader.ContainsMp4Video(path, token) ||
            await VideoDownloader.RunToolAsync(probe, lines.Add, _ => { }, token).ConfigureAwait(false) != 0 ||
            lines.Count != 1 || lines[0].Split(',') is not [var w, var h, var length] ||
            !int.TryParse(w, out int width) || !int.TryParse(h, out int height) || width <= 0 || height <= 0 ||
            !double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || Math.Abs(seconds * 1000 - milliseconds) > 1000)
            throw new DownloadException("抖音视频格式或时长校验失败，未保存不完整文件。");
        return (width, height);
    }
}
