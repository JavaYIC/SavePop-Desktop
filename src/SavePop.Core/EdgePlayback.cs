using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SavePop.Protocol;

namespace SavePop.Core;

// A player may deliver normal, unencrypted tracks without publishing a full
// file URL. Only this job's ordered media packets can enter its scratch folder.
internal sealed class EdgePlayback(string work, string ffmpeg, string? ffprobe,
    Action<string> title, Action<DownloadProgress> progress)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Plan(string Id, int Key, string State, string Title, int Width, int Height, int Fps, double Seconds);
    private sealed record Packet(int Key, int Seq, string Kind, string? Data, double Seconds, bool End)
    {
        public override string ToString() => nameof(Packet);
    }

    private sealed class Track(string path) : IAsyncDisposable
    {
        private FileStream? output;
        public string Format { get; private set; } = "";
        public string Path => path;
        public long Bytes => output?.Position ?? 0;

        public async Task AppendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var format = data.Length >= 8 && data.Span.Slice(4, 4).SequenceEqual("ftyp"u8) ? "mov" :
                data.Length >= 4 && data.Span[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) ? "matroska" : null;
            if (format is not null)
            {
                if (format == "mov" && (data.Span.IndexOf("encv"u8) >= 0 || data.Span.IndexOf("enca"u8) >= 0 ||
                    data.Span.IndexOf("pssh"u8) >= 0)) throw Protected();
                Format = format;
                if (output is null) output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                else
                {
                    // An adaptive quality change sends a new initialization segment. Only
                    // the final complete rendition is eligible for publication.
                    output.SetLength(0);
                    output.Position = 0;
                }
            }
            if (output is null) throw new DownloadException("播放器未提供音视频轨的开头，已停止保存。");
            await output.WriteAsync(data, token).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (output is not null) await output.DisposeAsync().ConfigureAwait(false);
            output = null;
        }
    }

    private static DownloadException Invalid() => new("Edge 播放分段不完整或与原视频不一致，未保存文件。");
    private static DownloadException Protected() => new("此视频受保护，无法保存。");
    private static DownloadException PlayerError(string kind) => kind switch
    {
        "protected" => Protected(),
        "closed" => new("专用播放窗口已关闭，未保存不完整的视频。"),
        "quality" => new("播放器无法保持所选画质，未保存低清预览。"),
        "blocked" => new("Edge 阻止了自动播放，请确认原视频可以在 Edge 播放后重试。"),
        "verify" => new("请在 Edge 中打开原视频完成验证后重试。", requiresYouTubeSignIn: true),
        "stalled" => new("Edge 播放停滞，请检查原视频是否可播放。"),
        "unsupported" => new("当前播放器没有提供可完整保存的公开音视频轨。"),
        _ => Invalid()
    };

    internal async Task<EdgeYouTube.Media> ReceiveAsync(Stream pipe, EdgeVideoQuery query, byte[] frame, CancellationToken token)
    {
        var plan = JsonSerializer.Deserialize<Plan>(frame, Json);
        if (plan is null || plan.State != "player" || plan.Title is not { Length: > 0 and <= 200 } ||
            plan.Width is <= 0 or > 32768 || plan.Height is <= 0 or > 16384 ||
            plan.Fps is < 0 or > 240 || plan.Seconds is <= 0 or > 604800 ||
            plan.Id != query.Id || plan.Key != query.Key || query.Height > 0 && plan.Height > query.Height ||
            plan.Title.Any(char.IsControl) || plan.Title.Contains("://", StringComparison.Ordinal)) throw Invalid();
        if (ffprobe is null) throw new DownloadException("未找到 FFprobe。");
        title(plan.Title);
        progress(new(DownloadStatus.Preparing, Detail: $"正在等待 Edge 播放器 · {plan.Height}p"));
        await using var video = new Track(System.IO.Path.Combine(work, "video.track"));
        await using var audio = new Track(System.IO.Path.Combine(work, "audio.track"));
        var sequence = 0;
        long received = 0;
        var started = Stopwatch.StartNew();
        var lastData = Stopwatch.StartNew();
        var buffer = new byte[192 * 1024];
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            timer.CancelAfter(TimeSpan.FromSeconds(40));
            byte[] packet = await EdgeVideoPipe.ReadPacketAsync(pipe, timer.Token).ConfigureAwait(false) ??
                throw new DownloadException("Edge 播放连接已关闭。");
            var part = JsonSerializer.Deserialize<Packet>(packet, Json);
            if (part is null || part.Key != query.Key || part.Seq != sequence++ ||
                started.Elapsed.TotalSeconds > plan.Seconds * 3 + 300) throw Invalid();
            if (part.End)
            {
                if (part.Kind != "done") throw PlayerError(part.Kind);
                if (video.Bytes == 0 || audio.Bytes == 0 || Math.Abs(part.Seconds - plan.Seconds) > 1.5) throw Invalid();
                break;
            }
            if (part.Kind is "video" or "audio")
            {
                if (part.Data is null || !Convert.TryFromBase64String(part.Data, buffer, out int n) || n <= 0 ||
                    (received += n) > 128L * 1024 * 1024 * 1024) throw Invalid();
                await (part.Kind == "video" ? video : audio).AppendAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                lastData.Restart();
            }
            else if (part.Kind == "progress")
            {
                if (lastData.Elapsed.TotalMinutes > 3) throw PlayerError("stalled");
                if (video.Bytes == 0 || audio.Bytes == 0 || part.Seconds <= 0)
                {
                    progress(new(DownloadStatus.Preparing, Detail: received == 0
                        ? $"正在等待 Edge 播放器 · {plan.Height}p"
                        : $"正在确认画质与音轨 · {plan.Height}p"));
                    continue;
                }
                var pct = Math.Clamp(part.Seconds * 100 / plan.Seconds, 0, 99);
                progress(new(DownloadStatus.Downloading, pct, Detail: $"Edge 播放分段 · {plan.Height}p"));
            }
            else throw Invalid();
        }
        await audio.DisposeAsync().ConfigureAwait(false);
        await video.DisposeAsync().ConfigureAwait(false);
        progress(new(DownloadStatus.Merging, Detail: "正在合并并核对 Edge 音视频轨"));
        var result = Path.Combine(work, DirectMp4Downloader.GetMp4FileName(plan.Title));
        var info = VideoDownloader.CreateToolStartInfo(ffmpeg, work,
            ["-nostdin", "-hide_banner", "-n", "-v", "error", "-xerror",
             "-protocol_whitelist", "file", "-f", video.Format, "-i", video.Path,
             "-protocol_whitelist", "file", "-f", audio.Format, "-i", audio.Path,
             "-map", "0:v:0", "-map", "1:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
             "-c", "copy", "-movflags", "+faststart", "-f", "mp4", result]);
        if (await VideoDownloader.RunToolAsync(info, _ => { }, _ => { }, token).ConfigureAwait(false) != 0) throw Invalid();
        var page = new Uri("https://www.youtube.com/watch?v=" + plan.Id);
        await new Mp4Info(0, plan.Seconds, true).VerifyAsync("YouTube", new MediaFile(page, plan.Width, plan.Height),
            result, work, ffprobe, token).ConfigureAwait(false);
        await VerifyTimelineAsync(result, plan, token).ConfigureAwait(false);
        return new([], plan.Width, plan.Height, plan.Seconds, result);
    }

    // A player can seek to the end after dropping an intermediate segment.
    // Container duration alone is insufficient: check both packet timelines.
    private async Task VerifyTimelineAsync(string result, Plan plan, CancellationToken token)
    {
        double[] last = [double.NaN, double.NaN];
        int frames = 0;
        bool gap = false;
        var probe = VideoDownloader.CreateToolStartInfo(ffprobe!, work,
            ["-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-show_entries",
             "packet=stream_index,dts_time,duration_time", "-of", "csv=p=0", result]);
        var code = await VideoDownloader.RunToolAsync(probe, line =>
        {
            var fields = line.Split(',', 4);
            if (fields.Length < 3 || !int.TryParse(fields[0], out var index) || index is < 0 or > 1 ||
                !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ||
                !double.IsFinite(time)) return;
            if (!double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) ||
                !double.IsFinite(duration) || duration < 0) duration = 0;
            if (index == 0) frames++;
            if (double.IsNaN(last[index]) ? Math.Abs(time) > 0.5 : Math.Abs(time - last[index]) > 0.5)
                gap = true;
            last[index] = time + duration;
        }, _ => gap = true, token).ConfigureAwait(false);
        if (code != 0 || gap || last.Any(v => !double.IsFinite(v) || Math.Abs(v - plan.Seconds) > 1.5) ||
            plan.Fps > 0 && frames < (plan.Seconds - 1) * plan.Fps * 0.94)
            throw new DownloadException("播放分段的时间或帧数不完整，未保存文件。");
    }
}
