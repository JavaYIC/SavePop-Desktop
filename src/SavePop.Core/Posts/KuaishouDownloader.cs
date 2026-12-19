using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SavePop.Core;

internal sealed record KuaishouClip(string Title, int Milliseconds, MediaFile File, long Bytes, bool HasAudio);

internal static partial class PostParser
{
    private static bool MatchesKuaishouPost(Uri uri, string id)
    {
        // When present this key identifies the public post, not the CDN file.
        foreach (var field in uri.Query.TrimStart('?').Split('&'))
        {
            if (field.StartsWith("clientCacheKey=", StringComparison.Ordinal) &&
                !field.StartsWith("clientCacheKey=" + id + "_", StringComparison.Ordinal)) return false;
            if (field.Equals("watermark=1", StringComparison.OrdinalIgnoreCase) ||
                field.Equals("watermark=true", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    internal static KuaishouClip? ReadKuaishou(PostAddress post, string html, int? ceiling)
    {
        const string marker = "window.INIT_STATE";
        int offset = html.IndexOf(marker, StringComparison.Ordinal);
        if (offset < 0) return null;
        var tail = html.AsSpan(offset + marker.Length).TrimStart();
        if (tail.IsEmpty || tail[0] != '=') return null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(tail[1..].ToString()));
            using var doc = JsonDocument.ParseValue(ref reader);
            foreach (var item in doc.RootElement.Entries())
            {
                var photo = item.At("photo");
                // photoId is an internal number. The public link ID is in share_info.
                if (item.At("result").Number() != 1 || photo.At("photoType").Text() != "VIDEO" ||
                    photo.At("photoStatus").Text() is not (null or "0") ||
                    photo.At("share_info").Text() is not { } info ||
                    !info.TrimStart('?').Split('&').Contains("photoId=" + post.Id, StringComparer.Ordinal)) continue;
                int duration = photo.At("duration").Number();
                if (duration <= 0) continue;
                string caption = photo.At("caption").Text()?.Trim() ?? "";
                string title = DirectMp4Downloader.SafeFileStem(caption.Length > 0 ? caption : $"快手 {post.Id}");
                // Only the playback manifest belongs here. A share export, cover or
                // mainMvUrls default may be branded or below the best available quality.
                var choices = photo.At("manifest", "adaptationSet").Entries()
                    .SelectMany(set => set.At("representation").Entries())
                    .Where(v => v.At("hidden").ValueKind != JsonValueKind.True &&
                        v.At("watermark").ValueKind != JsonValueKind.True && v.At("watermark").Text() is not ("1" or "true"))
                    .Select(v => new
                    {
                        Stream = v,
                        Width = v.At("width").Number(),
                        Height = v.At("height").Number(),
                        Fps = v.At("frameRate").Number(),
                        Rate = v.At("avgBitrate").Number()
                    })
                    .Where(v => v.Width > 0 && v.Height > 0 &&
                        (ceiling is null || Math.Min(v.Width, v.Height) <= ceiling))
                    .OrderByDescending(v => (long)v.Width * v.Height)
                    .ThenByDescending(v => v.Fps).ThenByDescending(v => v.Rate);
                foreach (var choice in choices)
                {
                    var stream = choice.Stream;
                    var url = stream.At("backupUrl").Entries().Append(stream.At("url"))
                        .Select(value => post.Asset(value.Text())).OfType<Uri>()
                        .Where(u => MatchesKuaishouPost(u, post.Id))
                        .OrderByDescending(u => u.IdnHost.EndsWith(".kwaicdn.com", StringComparison.Ordinal))
                        .FirstOrDefault();
                    if (url is null) continue;
                    _ = long.TryParse(stream.At("fileSize").Text(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes);
                    return new(title, duration, new(url, choice.Width, choice.Height, choice.Rate), bytes,
                        stream.At("mute").ValueKind == JsonValueKind.False);
                }
            }
        }
        catch (JsonException) { }
        return null;
    }
}

internal static class KuaishouDownloader
{
    internal static async Task<(string Path, string Title)> DownloadAsync(PostAddress post, PostNetwork network,
        int? ceiling, string work, string ffprobe, Action<string> title, Action<DownloadProgress> report, CancellationToken token)
    {
        report(new(DownloadStatus.Preparing, Detail: "正在读取快手播放清单"));
        KuaishouClip clip;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var page = await network.PageAsync(post, post.Url, timeout.Token).ConfigureAwait(false);
            clip = PostParser.ReadKuaishou(post, page.Body, ceiling)
                ?? throw new DownloadException("未找到符合画质设置的快手播放源，请确认作品可公开播放。");
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            throw new DownloadException("读取快手作品失败，请检查网络后重试。");
        }

        title(clip.Title);
        string temp = Path.Combine(work, "kuaishou.mp4");
        await PostFile.TransferAsync(network, post, clip.File, true, temp, report, token).ConfigureAwait(false);
        report(new(DownloadStatus.Merging, Detail: "正在校验快手画质与时长"));
        await new Mp4Info(clip.Bytes, clip.Milliseconds / 1000d, clip.HasAudio)
            .VerifyAsync("快手", clip.File, temp, work, ffprobe, token).ConfigureAwait(false);
        return (temp, clip.Title);
    }
}
