using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace SavePop.Core;

internal sealed record Mp4Info(long Bytes, double Seconds, bool HasAudio)
{
    internal async Task VerifyAsync(string site, MediaFile file, string temp, string work, string ffprobe, CancellationToken token)
    {
        if (Bytes > 0 && new FileInfo(temp).Length != Bytes || !VideoDownloader.ContainsMp4Video(temp, token))
            throw new DownloadException($"{site}视频与播放清单不符，未保存文件。");
        var probe = VideoDownloader.CreateToolStartInfo(ffprobe, work,
            ["-v", "error", "-protocol_whitelist", "file", "-f", "mov", "-show_entries",
             "stream=codec_type,width,height,duration", "-of", "csv=p=0", temp]);
        var streams = new List<string>();
        bool MatchesDuration(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
            seconds > 0 && Math.Abs(seconds - Seconds) <= 1;
        if (await VideoDownloader.RunToolAsync(probe, streams.Add, _ => { }, token).ConfigureAwait(false) != 0 ||
            !streams.Any(s => s.Split(',') is ["video", var w, var h, var duration] &&
                int.TryParse(w, out var width) && width == file.Width &&
                int.TryParse(h, out var height) && height == file.Height && MatchesDuration(duration)) ||
            HasAudio && !streams.Any(s => s.Split(',') is ["audio", var length] && MatchesDuration(length)))
            throw new DownloadException($"{site}视频的分辨率、时长或音轨与播放清单不符，未保存文件。");
    }
}

internal static class PostFile
{
    internal static string? ImageExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) return null;
        if (data.StartsWith("GIF89a"u8) || data.StartsWith("GIF87a"u8)) return ".gif";
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data[0] == 0x89 && data[1..8].SequenceEqual("PNG\r\n\x1a\n"u8)) return ".png";
        if (data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)) return ".webp";
        if (data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypavis"u8)) return ".avif";
        return null;
    }

    private static bool CompleteImage(string path, string type)
    {
        using var file = File.OpenRead(path);
        if (file.Length < 16) return false;
        Span<byte> end = stackalloc byte[16];
        file.Position = file.Length - end.Length;
        file.ReadExactly(end);
        if (type == ".gif") return end[^1] == 0x3B;
        if (type == ".jpg") return end[^2] == 0xFF && end[^1] == 0xD9;
        if (type == ".png") return end[8..12].SequenceEqual("IEND"u8);
        if (type == ".webp")
        {
            file.Position = 0;
            file.ReadExactly(end);
            return BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) + 8L == file.Length;
        }
        return type == ".avif";
    }

    internal static Task TransferAsync(PostNetwork network, PostAddress post, MediaFile file, bool video,
        string temp, Action<DownloadProgress> report, CancellationToken token) =>
        TransferAsync(network, post, file, video ? 16L * 1024 * 1024 * 1024 : 128L * 1024 * 1024, temp, report, token);

    internal static async Task TransferAsync(PostNetwork network, PostAddress post, MediaFile file, long max,
        string temp, Action<DownloadProgress> report, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using var response = await network.OpenAsync(post, file.Url, false, stop.Token, file.EquivalentPhoto)
                .ConfigureAwait(false);
            long? length = response.Content.Headers.ContentLength;
            if (length > max) throw new DownloadException("所选媒体超过单个文件的大小限制。");
            await using var input = await response.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
            await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            var buffer = new byte[65536];
            var clock = Stopwatch.StartNew();
            long read = 0, last = -250;
            while (true)
            {
                stop.CancelAfter(TimeSpan.FromSeconds(25));
                int count = await input.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                if (count == 0) break;
                read += count;
                if (read > max) throw new DownloadException("所选媒体超过单个文件的大小限制。");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                if (clock.ElapsedMilliseconds - last < 250) continue;
                last = clock.ElapsedMilliseconds;
                report(new(DownloadStatus.Downloading, length > 0 ? Math.Min(99, 100d * read / length.Value) : null,
                    last > 0 ? read * 1000d / last : null, TotalBytes: length));
            }
            if (read < 16 || length.HasValue && read != length)
                throw new DownloadException("下载内容不完整，请重新选择。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("媒体下载超时，请检查网络后重试。");
        }
        catch (HttpRequestException)
        {
            throw new DownloadException("媒体下载中断，请检查网络后重试。");
        }
    }

    internal static async Task<string> FetchAsync(PostNetwork network, PostMedia item, int? ceiling, string work,
        string ffmpeg, Action<DownloadProgress> report, CancellationToken token)
    {
        var temp = Path.Combine(work, "asset.part");
        await TransferAsync(network, item.Post, item.Pick(ceiling), item.Kind == PostMediaKind.Video,
            temp, report, token).ConfigureAwait(false);

        if (item.Kind == PostMediaKind.Video)
        {
            if (!VideoDownloader.ContainsMp4Video(temp, token))
                throw new DownloadException("所选视频不是完整的 MP4。");
            string video = Path.Combine(work, "asset.mp4");
            File.Move(temp, video);
            return video;
        }

        byte[] header = new byte[16];
        using (var input = File.OpenRead(temp)) input.ReadExactly(header);
        var extension = ImageExtension(header);
        if (item.Kind == PostMediaKind.Gif && item.Post.Site != PostSite.Reddit && extension is null &&
            VideoDownloader.ContainsMp4Video(temp, token))
        {
            // X serves animated GIFs as silent MP4s. Produce an actual GIF, not a renamed video.
            report(new(DownloadStatus.Merging, Detail: "正在生成 GIF"));
            const string filters = "fps=15,scale='min(720,iw)':-1:flags=lanczos,split[a][b];" +
                "[a]palettegen=stats_mode=single[p];[b][p]paletteuse=new=1";
            string gif = Path.Combine(work, "animation.gif");
            await RunAsync(ffmpeg, work, ["-f", "mov", "-i", temp, "-an", "-filter_complex", filters,
                "-fs", "134217728", "-loop", "0", "-n", gif], token).ConfigureAwait(false);
            if (new FileInfo(gif).Length >= 128 * 1024 * 1024) throw new DownloadException("动图过大，无法完整导出 GIF。");
            temp = gif;
            extension = ".gif";
        }
        if (extension is null || !item.Selection.Matches("asset" + extension) || !CompleteImage(temp, extension))
            throw new DownloadException("网站返回的图片格式不符或文件不完整，请重新选择。");

        var demuxer = extension switch
        {
            ".jpg" => "jpeg_pipe",
            ".png" => "png_pipe",
            ".webp" => "webp_pipe",
            ".avif" => "mov",
            _ => "gif"
        };
        string destination = Path.Combine(work, "asset" + extension);
        File.Move(temp, destination);
        string[] frames = extension == ".gif" ? [] : ["-frames:v", "1"];
        await RunAsync(ffmpeg, work, ["-f", demuxer, "-i", destination, "-map", "0:v:0", .. frames,
            "-f", "null", "-"], token).ConfigureAwait(false);
        return destination;
    }

    private static async Task RunAsync(string exe, string work, string[] args, CancellationToken token)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(token);
        limited.CancelAfter(TimeSpan.FromSeconds(90));
        var info = VideoDownloader.CreateToolStartInfo(exe, work,
            ["-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-abort_on", "empty_output",
                "-max_alloc", "268435456", "-protocol_whitelist", "file", .. args]);
        try
        {
            if (await VideoDownloader.RunToolAsync(info, _ => { }, _ => { }, limited.Token).ConfigureAwait(false) != 0)
                throw new DownloadException("无法解码所选图片或动图，未保存不完整的文件。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("图片或动图处理超时，未保存不完整的文件。");
        }
    }
}
