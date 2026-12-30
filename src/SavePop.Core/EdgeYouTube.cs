using System.IO.Pipes;
using System.Text.Json;
using SavePop.Protocol;

namespace SavePop.Core;

// Resolve a single canonical watch URL through the user's opted-in Edge extension.
// Browser session data never crosses the pipe. Temporary media URLs are kept in memory.
internal static class EdgeYouTube
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record Media(byte[] Input, int Width, int Height, double Duration, string? PlayerFile = null);

    private sealed record Reply(string Id, int Key, string State, string? Title, double Seconds, Track[]? Tracks);
    private sealed record Track(int Itag, string Url, string Ext, int Width, int Height, int Fps,
        int Bitrate, string Video, string Audio)
    {
        public override string ToString() => nameof(Track);

        public bool Valid()
        {
            if (Itag is <= 0 or > 99999 || Bitrate < 0 || Fps is < 0 or > 1000 ||
                string.IsNullOrWhiteSpace(Url) || Url.Any(c => char.IsWhiteSpace(c) || c == '\\') ||
                BridgeFrames.ReadSource(Url) is not { Scheme: "https", IsDefaultPort: true } uri ||
                !uri.IdnHost.EndsWith(".googlevideo.com", StringComparison.Ordinal) ||
                uri.AbsolutePath != "/videoplayback" || uri.Query.Length < 2 || Url.Contains('#')) return false;
            static bool Codec(string? value, params string[] choices) =>
                value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') &&
                choices.Contains(value.Split('.')[0], StringComparer.Ordinal);
            if (Video == "none")
                return Width == 0 && Height == 0 &&
                    (Ext == "m4a" && Codec(Audio, "mp4a") || Ext == "webm" && Audio == "opus");
            return Ext == "mp4" && Width is > 0 and <= 32768 && Height is > 0 and <= 16384 &&
                Codec(Video, "avc1", "vp09", "vp9", "av01", "hvc1", "hev1") &&
                (Audio == "none" || Codec(Audio, "mp4a"));
        }
    }

    internal static Media? Parse(EdgeVideoQuery query, byte[] frame)
    {
        static DownloadException Invalid() => new("Edge 返回的视频信息不匹配，请刷新原视频后重试。");
        var reply = JsonSerializer.Deserialize<Reply>(frame, Json);
        if (reply is null || reply.Id != query.Id || reply.Key != query.Key || !query.IsValid) throw Invalid();
        switch (reply.State)
        {
            case "verify": throw new DownloadException("YouTube 要求验证，请在已授权的 Edge 中打开原视频后重试。", requiresYouTubeSignIn: true);
            case "signedOut": throw new DownloadException("请在已授权的 Edge 窗口登录 YouTube 后重试。", requiresYouTubeSignIn: true);
            case "limited": throw new DownloadException("YouTube 暂时限制请求，请稍后再试。");
            case "restricted": throw new DownloadException("该视频在当前 Edge 登录状态下不可播放。");
            case "network": throw new DownloadException("Edge 无法读取 YouTube 视频页，请检查网络后重试。");
            case "unavailable" or "unknown": return null;
            case "signedIn": break;
            default: throw Invalid();
        }

        if (reply.Tracks is not { Length: 1 or 2 } tracks ||
            tracks.Any(t => t is null || !t.Valid()) || reply.Seconds is <= 0 or > 604800 ||
            reply.Title is not { Length: > 0 and <= 200 } title || title.Any(char.IsControl) ||
            title.Contains("://", StringComparison.Ordinal)) throw Invalid();
        var first = tracks[0];
        if (query.Audio ? tracks.Length != 1 || first.Audio == "none" :
            first.Video == "none" || query.Height > 0 && first.Height > query.Height ||
            (first.Audio == "none" ? tracks.Length != 2 || tracks[1].Video != "none" || tracks[1].Ext != "m4a" ||
                tracks[1].Itag == first.Itag : tracks.Length != 1)) throw Invalid();

        // Build a fresh, deliberately small input. Do not forward an arbitrary
        // info.json, headers, pathnames or postprocessor options from Edge.
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = query.Id,
            title,
            duration = reply.Seconds,
            webpage_url = "https://www.youtube.com/watch?v=" + query.Id,
            extractor = "youtube",
            extractor_key = "Youtube",
            formats = tracks.Select(t => new
            {
                format_id = t.Itag.ToString(System.Globalization.CultureInfo.InvariantCulture),
                url = t.Url,
                ext = t.Ext,
                protocol = "https",
                vcodec = t.Video,
                acodec = t.Audio,
                width = t.Width,
                height = t.Height,
                fps = t.Fps,
                tbr = t.Bitrate / 1000.0
            })
        });
        return new(input, first.Width, first.Height, reply.Seconds);
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "SavePop.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        var pipe = new NamedPipeClientStream(".", EdgeVideoPipe.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(120, token).ConfigureAwait(false);
            if (EdgeVideoPipe.IsPartner(pipe)) return pipe;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await pipe.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    internal static async Task<(bool Queried, Media? Result)> TryResolveAsync(Uri source, int? height, bool audio,
        EdgePlayback playback, Action<DownloadProgress> progress, CancellationToken token)
    {
        if (DownloadQueue.YouTubeId(source) is not { } id) return (false, null);
        try
        {
            await using var pipe = await ConnectAsync(token).ConfigureAwait(false);
            if (pipe is null) return (false, null);
            progress(new(DownloadStatus.Preparing, Detail: "正在通过 Edge 获取 YouTube 视频"));
            var query = new EdgeVideoQuery(id, audio, height ?? 0,
                Random.Shared.Next(1, int.MaxValue));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await BridgeFrames.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(query, Json), timeout.Token)
                .ConfigureAwait(false);
            var frame = await BridgeFrames.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            if (frame is null) throw new EndOfStreamException();
            using var reply = JsonDocument.Parse(frame);
            if (reply.RootElement.TryGetProperty("state", out var state) && state.ValueEquals("player"))
                return (true, await playback.ReceiveAsync(pipe, query, frame, token).ConfigureAwait(false));
            var media = Parse(query, frame);
            progress(new(DownloadStatus.Preparing, Detail: media is null ?
                "网页未提供完整音视频轨，正在尝试公开链接" : "已通过 Edge 确认 YouTube 登录状态"));
            return (true, media);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or
            OperationCanceledException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            throw new DownloadException("Edge 连接已中断，请打开 SavePop 扩展检查 YouTube 授权后重试。");
        }
    }

    internal static async Task PauseForUpdateAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var pipe = await ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (pipe is null) return;
            await BridgeFrames.WriteAsync(pipe, "pause"u8.ToArray(), timeout.Token).ConfigureAwait(false);
            await BridgeFrames.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
    }
}
