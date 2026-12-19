using SavePop.Protocol;

namespace SavePop.Core;

/// <summary>Only operates on local media. Every output is checked before it can leave staging.</summary>
internal static class AudioExtractor
{
    private sealed record EncodingPlan(string Extension, string Codec, string[] Arguments);

    // Never let a downloaded playlist or an embedded network reference become an FFmpeg input.
    private static readonly string[] InputOptions =
    [
        "-protocol_whitelist", "file", "-format_whitelist",
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,ogg,mp3,aac,ac3,eac3,flac,asf,wav,mpegts,mpeg,avi,flv,ape,amr"
    ];

    private static string NativeExtension(string codec) => codec switch
    {
        "aac" or "alac" => ".m4a",
        "mp3" => ".mp3",
        "opus" => ".opus",
        "vorbis" => ".ogg",
        "flac" => ".flac",
        "ac3" => ".ac3",
        "eac3" => ".eac3",
        "pcm_s16le" or "pcm_s24le" or "pcm_s32le" or "pcm_f32le" => ".wav",
        _ => ".mka"
    };

    internal static bool MatchesOutput(string path, string? format)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return format switch
        {
            null => ext == ".mp4",
            AudioFormats.Mp3 => ext == ".mp3",
            AudioFormats.M4a => ext == ".m4a",
            AudioFormats.Original => ext is ".m4a" or ".mp3" or ".opus" or ".ogg" or ".flac"
                or ".ac3" or ".eac3" or ".wav" or ".mka",
            _ => false
        };
    }

    private static EncodingPlan Plan(string format, string codec, int channels) => format switch
    {
        AudioFormats.Original => new(NativeExtension(codec), codec, ["-c:a", "copy"]),
        AudioFormats.Mp3 when codec == "mp3" => new(".mp3", "mp3", ["-c:a", "copy"]),
        AudioFormats.Mp3 => new(".mp3", "mp3", ["-c:a", "libmp3lame", "-q:a", "0", "-ac", channels == 1 ? "1" : "2"]),
        AudioFormats.M4a when codec is "aac" or "alac" => new(".m4a", codec, ["-c:a", "copy"]),
        AudioFormats.M4a => new(".m4a", "aac", ["-c:a", "aac", "-b:a", "256k"]),
        _ => throw new DownloadException("不支持此音频格式。")
    };

    internal static async Task<string> ExtractAsync(string input, string work, string format,
        string ffmpeg, string ffprobe, Action<DownloadProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(input) || File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint))
            throw new DownloadException("找不到原文件或文件是链接，请检查下载目录。");

        var (codec, channels, _) = await InspectAsync(input, work, ffprobe, false, token).ConfigureAwait(false);
        var plan = Plan(format, codec, channels);
        string output = Path.Combine(work, Guid.NewGuid().ToString("N") + plan.Extension);
        progress(new(DownloadStatus.Merging, Detail: plan.Codec == codec ? "正在提取音轨" :
            format == AudioFormats.Mp3 ? "正在转换为 MP3" : "正在转换为 M4A"));
        var start = VideoDownloader.CreateToolStartInfo(ffmpeg, work,
            ["-hide_banner", "-nostdin", "-n", "-v", "error", "-xerror", .. InputOptions, "-i", input,
             "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
             .. plan.Arguments, output]);
        int exit = await VideoDownloader.RunToolAsync(start, _ => { }, _ => { }, token).ConfigureAwait(false);
        if (exit != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            throw new DownloadException(format == AudioFormats.Original
                ? "无法原样封装这条音轨，请尝试 MP3 或 M4A。" : "音频提取失败，请检查原文件和可用磁盘空间。");

        var actual = await InspectAsync(output, work, ffprobe, true, token).ConfigureAwait(false);
        if (actual.Codec != plan.Codec || !MatchesOutput(output, format))
            throw new DownloadException("音频格式校验未通过，未保存文件。");
        return output;
    }

    // TikTok supplies a separate file. Preserve it byte-for-byte and measure decoded samples,
    // since a truncated file may still advertise the full duration in its container header.
    internal static async Task<(string Path, TimeSpan Duration)> VerifySoundAsync(string path, string work,
        double expectedSeconds, string ffmpeg, string ffprobe, CancellationToken token)
    {
        var (codec, _, container) = await InspectAsync(path, work, ffprobe, true, token).ConfigureAwait(false);
        string extension = (codec, container) switch
        {
            ("mp3", "mp3") => ".mp3",
            ("aac" or "alac", "mov,mp4,m4a,3gp,3g2,mj2") => ".m4a",
            ("opus" or "vorbis", "ogg") => NativeExtension(codec),
            ("flac", "flac") => ".flac",
            _ => throw new DownloadException("TikTok 返回的配乐格式暂不支持，未保存文件。")
        };
        var start = VideoDownloader.CreateToolStartInfo(ffmpeg, work,
            ["-hide_banner", "-nostdin", "-v", "error", "-xerror", "-progress", "pipe:1", "-nostats",
             .. InputOptions, "-i", path, "-map", "0:a:0", "-af", "asetpts=N/SR/TB", "-f", "null", "-"]);
        long micros = 0;
        int exit = await VideoDownloader.RunToolAsync(start, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), out long value)) micros = value;
        }, _ => { }, token).ConfigureAwait(false);
        double seconds = micros / 1_000_000d;
        if (exit != 0 || seconds <= 0)
            throw new DownloadException("TikTok 配乐解码失败，未保存文件。");
        // The public duration is often rounded or truncated to a whole second.
        if (seconds < expectedSeconds - 0.55 || seconds > expectedSeconds + 1.1)
            throw new DownloadException($"配乐时长不符，TikTok 标注 {expectedSeconds:0.##} 秒，实际 {seconds:0.##} 秒。未保存文件。");
        string output = Path.ChangeExtension(path, extension);
        File.Move(path, output);
        return (output, TimeSpan.FromSeconds(seconds));
    }

    private static async Task<(string Codec, int Channels, string? Container)> InspectAsync(string path, string work,
        string ffprobe, bool output, CancellationToken token)
    {
        string[] selection = output ? ["-count_packets"] : ["-select_streams", "a:0"];
        var start = VideoDownloader.CreateToolStartInfo(ffprobe, work,
            ["-v", "error", .. InputOptions, .. selection, "-show_entries",
             "stream=codec_type,codec_name,channels,nb_read_packets:format=format_name", "-of", "default=nw=1", "-i", path]);
        int streams = 0, channels = 0;
        long packets = 0;
        string? codec = null;
        string? container = null;
        bool audio = false;
        int exit = await VideoDownloader.RunToolAsync(start, line =>
        {
            if (line.StartsWith("codec_type=", StringComparison.Ordinal))
            {
                streams++;
                audio = line == "codec_type=audio";
            }
            else if (line.StartsWith("codec_name=", StringComparison.Ordinal)) codec = line[11..];
            else if (line.StartsWith("format_name=", StringComparison.Ordinal)) container = line[12..];
            else if (line.StartsWith("channels=", StringComparison.Ordinal)) int.TryParse(line.AsSpan(9), out channels);
            else if (line.StartsWith("nb_read_packets=", StringComparison.Ordinal)) long.TryParse(line.AsSpan(16), out packets);
        }, _ => { }, token).ConfigureAwait(false);
        if (exit != 0 || streams != 1 || !audio || channels < 1 || string.IsNullOrEmpty(codec) || output && packets < 1)
            throw new DownloadException(output ? "生成的音频没有有效音轨，未保存文件。" :
                exit == 0 && streams == 0 ? "这段视频没有音轨，无法提取音频。" : "无法读取音轨，请检查原文件的格式和完整性。");
        return (codec, channels, container);
    }
}
