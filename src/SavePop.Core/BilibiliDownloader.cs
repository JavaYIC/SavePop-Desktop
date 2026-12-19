using System.Globalization;
using System.Text.Json;

namespace SavePop.Core;

internal static class BilibiliDownloader
{
    private sealed record Track(Uri Url, string? UserAgent);
    private sealed record DashVideo(string Title, Track Video, Track Audio);

    public static bool IsVideoPage(Uri source) =>
        source.Host is ("www.bilibili.com" or "bilibili.com") &&
        source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase);

    // A single DASH selection is on the root object, not in requested_formats.
    // Keep the fast path range downloader but never start an audio transfer here.
    public static async Task<(string File, string Title, double? Duration)?> TryDownloadVideoTrackAsync(
        Uri source, string ytDlp, IReadOnlyList<string> selectionArguments, string work,
        Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        string? json = await InspectAsync(source, ytDlp, selectionArguments, work, token, videoOnly: true).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) throw new DownloadException("未获取到 B 站视频信息。");
        Track track;
        string title;
        double? duration;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (ReadString(root, "ext") != "mp4" || ReadString(root, "vcodec") is null or "none" ||
                ReadString(root, "acodec") != "none" ||
                root.TryGetProperty("has_drm", out var drm) && drm.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                throw new DownloadException("未找到可用的独立 B 站视频轨。");
            if (ReadString(root, "title") is not { Length: > 0 } name || ReadTrack(root) is not { } video) return null;
            title = name;
            track = video;
            duration = root.TryGetProperty("duration", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds > 0 ? seconds : null;
        }
        catch (JsonException) { throw new DownloadException("无法读取 B 站视频轨信息。"); }
        try
        {
            updateTitle(title);
            var staging = Directory.CreateDirectory(Path.Combine(work, "bilibili")).FullName;
            using var transfers = CancellationTokenSource.CreateLinkedTokenSource(token);
            string file = await DownloadTrackAsync(track, new Uri(source.GetLeftPart(UriPartial.Path)), staging,
                "video.m4s", 6, updateProgress, transfers).ConfigureAwait(false);
            return (file, title, duration);
        }
        catch (DownloadException error) when (!error.RetryLater)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static async Task<string> RemuxVideoOnlyAsync(string input, string title, double? duration, string work,
        string ffmpeg, string ffprobe, CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "silent")).FullName;
        var output = Path.Combine(folder, DirectMp4Downloader.SafeFileStem(title) + "（仅视频）.mp4");
        var mux = VideoDownloader.CreateToolStartInfo(ffmpeg, folder,
            ["-nostdin", "-n", "-v", "error", "-xerror", "-protocol_whitelist", "file", "-f", "mov",
             "-i", input, "-map", "0:V:0", "-an", "-c:v", "copy", "-map_chapters", "-1", "-map_metadata", "-1",
             "-movflags", "+faststart", output]);
        if (await VideoDownloader.RunToolAsync(mux, _ => { }, _ => { }, token).ConfigureAwait(false) != 0)
            throw new DownloadException("B 站视频轨封装失败，未保存文件。");

        // Inspect all streams, not just the first video. Reject a truncated or unexpected track.
        var probe = VideoDownloader.CreateToolStartInfo(ffprobe, folder,
            ["-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-show_entries", "stream=codec_type,duration",
             "-of", "csv=p=0", output]);
        var streams = new List<string>();
        int exit = await VideoDownloader.RunToolAsync(probe, streams.Add, _ => { }, token).ConfigureAwait(false);
        if (exit != 0 || streams.Count != 1 || streams[0].Split(',') is not ["video", var length] ||
            !double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) ||
            !double.IsFinite(actual) || actual <= 0 || duration is { } expected && Math.Abs(actual - expected) > 1)
            throw new DownloadException("B 站视频轨不完整或包含额外轨道，未保存文件。");
        return output;
    }

    private static async Task<string?> InspectAsync(Uri source, string ytDlp, IReadOnlyList<string> selectionArguments,
        string work, CancellationToken token, bool videoOnly = false)
    {
        var extract = VideoDownloader.CreateToolStartInfo(ytDlp, work,
            [.. selectionArguments, "--dump-single-json", "--", source.AbsoluteUri]);
        string? json = null;
        string? hint = null;
        int exitCode = await VideoDownloader.RunToolAsync(extract, line => json = line, line =>
        {
            if (!videoOnly || !line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) return;
            hint = line.Contains("requested format is not available", StringComparison.OrdinalIgnoreCase)
                ? "当前画质范围内没有可用的独立 MP4 视频轨。"
                : VideoDownloader.ErrorHint(line, null, false) ?? hint;
        }, token);
        if (videoOnly && exitCode != 0)
            throw new DownloadException(hint ?? "未获取到 B 站视频轨，请检查链接和网络。");
        return exitCode == 0 ? json : null;
    }

    public static async Task<string?> TryDownloadAsync(Uri source, string ytDlp, string ffmpeg,
        IReadOnlyList<string> selectionArguments, string work, Action<string> updateTitle,
        Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        string? json = await InspectAsync(source, ytDlp, selectionArguments, work, token).ConfigureAwait(false);
        if (ParseDashVideo(json) is not { } media)
            return null;

        updateTitle(media.Title);
        string staging = Path.Combine(work, "bilibili");
        Directory.CreateDirectory(staging);
        string[] inputs;
        try
        {
            using var transfers = CancellationTokenSource.CreateLinkedTokenSource(token);
            var referer = new Uri(source.GetLeftPart(UriPartial.Path));
            var progress = new DownloadProgress?[2];
            void Report(int track, DownloadProgress value)
            {
                lock (progress)
                {
                    progress[track] = value;
                    var percent = (progress[0], progress[1]) switch
                    {
                        ({ Percent: { } video, TotalBytes: > 0 and var videoSize },
                            { Percent: { } audio, TotalBytes: > 0 and var audioSize }) =>
                            Math.Min((video * videoSize + audio * audioSize) / ((double)videoSize + audioSize), 99),
                        _ => (double?)null
                    };
                    var speed = (progress[0]?.BytesPerSecond ?? 0) + (progress[1]?.BytesPerSecond ?? 0);
                    var remaining = (TimeLeft(progress[0]), TimeLeft(progress[1])) switch
                    {
                        ({ } video, { } audio) => video > audio ? video : audio,
                        _ => (TimeSpan?)null
                    };
                    updateProgress(new(DownloadStatus.Downloading, percent, speed > 0 ? speed : null,
                        remaining > TimeSpan.Zero ? remaining : null, "正在下载音视频"));
                }
            }

            inputs = await Task.WhenAll(
                DownloadTrackAsync(media.Video, referer, staging, "video.m4s", 6, value => Report(0, value), transfers),
                DownloadTrackAsync(media.Audio, referer, staging, "audio.m4s", 2, value => Report(1, value), transfers));
        }
        catch (DownloadException error) when (!error.RetryLater)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }

        string output = Path.Combine(staging, DirectMp4Downloader.GetMp4FileName(media.Title));
        updateProgress(new(DownloadStatus.Merging, Detail: "正在合并音视频"));
        var mux = VideoDownloader.CreateToolStartInfo(ffmpeg, staging,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-i", inputs[0], "-i", inputs[1],
             "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", output]);
        int exitCode = await VideoDownloader.RunToolAsync(mux, _ => { }, _ => { }, token);
        return exitCode == 0 && File.Exists(output) ? output : null;
    }

    private static TimeSpan? TimeLeft(DownloadProgress? progress) =>
        progress is { Percent: >= 100 } ? TimeSpan.Zero : progress?.EstimatedRemaining;

    private static async Task<string> DownloadTrackAsync(Track track, Uri referer, string staging,
        string fileName, int ranges, Action<DownloadProgress> updateProgress, CancellationTokenSource transfers)
    {
        try
        {
            string? file = await DirectMp4Downloader.TryDownloadTrackAsync(track.Url, referer,
                track.UserAgent, staging, fileName, ranges, updateProgress, transfers.Token);
            if (file is null)
                throw new DownloadException("B 站未返回可用的音视频分轨。");
            updateProgress(new(DownloadStatus.Downloading, 100, TotalBytes: new FileInfo(file).Length));
            return file;
        }
        catch
        {
            transfers.Cancel();
            throw;
        }
    }

    private static DashVideo? ParseDashVideo(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (ReadString(root, "title") is not { Length: > 0 } title ||
                !root.TryGetProperty("requested_formats", out var formats) ||
                formats.ValueKind != JsonValueKind.Array || formats.GetArrayLength() != 2)
            {
                return null;
            }

            Track? video = null;
            Track? audio = null;
            foreach (var format in formats.EnumerateArray())
            {
                if (ReadTrack(format) is not { } track) return null;
                var videoCodec = ReadString(format, "vcodec");
                var audioCodec = ReadString(format, "acodec");
                if (ReadString(format, "ext") == "mp4" && videoCodec is not (null or "none") && audioCodec == "none")
                    video = track;
                if (ReadString(format, "ext") == "m4a" && videoCodec == "none" && audioCodec is not (null or "none"))
                    audio = track;
            }
            return video is not null && audio is not null ? new(title, video, audio) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Track? ReadTrack(JsonElement format)
    {
        if (ReadString(format, "protocol") != "https" ||
            !Uri.TryCreate(ReadString(format, "url"), UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.UserInfo.Length != 0 || !url.IsDefaultPort ||
            !(url.Host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) ||
              url.Host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)) ||
            format.TryGetProperty("fragments", out var fragments) && fragments.ValueKind != JsonValueKind.Null ||
            format.TryGetProperty("has_drm", out var drm) &&
                drm.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)) return null;
        return new Track(url, format.TryGetProperty("http_headers", out var headers)
            ? ReadString(headers, "User-Agent") : null);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
