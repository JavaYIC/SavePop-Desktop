using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SavePop.Protocol;

namespace SavePop.Core;

internal static class RedditDownloader
{
    private static readonly Regex PostData = new(
        @"<shreddit-screenview-data\b[^>]*?\sdata=""([^""]+)""", RegexOptions.NonBacktracking);
    private static readonly Regex Heading = new(@"<h1\b[^>]*>([^<]+)</h1>", RegexOptions.NonBacktracking);
    private static readonly Regex GifPath = new(@"^/[a-zA-Z0-9_-]+\.gif$", RegexOptions.NonBacktracking);
    private static readonly Regex VideoPath = new(@"^/[a-zA-Z0-9_-]+/?$", RegexOptions.NonBacktracking);
    private static readonly Regex TrackPath = new(
        @"^/[a-zA-Z0-9_-]+/(?:DASH_[a-zA-Z0-9_-]+|audio)(?:\.mp4)?$", RegexOptions.NonBacktracking);

    internal static bool IsMedia(Uri uri) =>
        uri.IdnHost == "i.redd.it" && GifPath.IsMatch(uri.AbsolutePath) ||
        uri.IdnHost == "v.redd.it" && TrackPath.IsMatch(uri.AbsolutePath);

    internal static bool IsManifest(Uri uri) => uri.IdnHost == "v.redd.it" &&
        uri.AbsolutePath.EndsWith("/DASHPlaylist.mpd", StringComparison.Ordinal) &&
        VideoPath.IsMatch(uri.AbsolutePath[..^"DASHPlaylist.mpd".Length]);

    // Match only the original post's structured metadata. Preview players can serve
    // a transcoded loop instead of a GIF, and other cards can refer to unrelated posts.
    internal static Uri? ReadMedia(string html, string id)
    {
        foreach (Match tag in PostData.Matches(html))
        {
            try
            {
                using var doc = JsonDocument.Parse(WebUtility.HtmlDecode(tag.Groups[1].Value));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("post", out var post) ||
                    post.ValueKind != JsonValueKind.Object || !post.TryGetProperty("id", out var key) ||
                    key.ValueKind != JsonValueKind.String || !key.ValueEquals("t3_" + id) ||
                    !post.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
                    BridgeFrames.ReadSource(url.GetString()) is not
                    { Scheme: "https", IsDefaultPort: true } asset) continue;
                if (asset.IdnHost == "i.redd.it" && GifPath.IsMatch(asset.AbsolutePath) ||
                    asset.IdnHost == "v.redd.it" && VideoPath.IsMatch(asset.AbsolutePath)) return asset;
            }
            catch (JsonException) { }
        }
        return null;
    }

    internal sealed record Tracks(MediaFile Video, MediaFile? Audio);

    internal static Tracks ParseManifest(string xml, Uri manifest, int? ceiling)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 2 * 1024 * 1024
        });
        var root = XElement.Load(reader);
        var ns = root.Name.Namespace;
        if (root.Name.LocalName != "MPD" || (string?)root.Attribute("type") == "dynamic" ||
            root.Elements(ns + "Period").Take(2).Count() != 1)
            throw new DownloadException("暂不支持此 Reddit 视频清单。");
        var period = root.Element(ns + "Period")!;
        if (period.Descendants(ns + "SegmentTemplate").Any() || period.Descendants(ns + "SegmentList").Any())
            throw new DownloadException("该 Reddit 视频使用了暂不支持的分片清单。");
        var videos = new List<MediaFile>();
        MediaFile? audio = null;
        bool hasAudio = false;
        foreach (var group in period.Elements(ns + "AdaptationSet"))
        {
            hasAudio |= (string?)group.Attribute("contentType") == "audio" ||
                ((string?)group.Attribute("mimeType"))?.StartsWith("audio/", StringComparison.Ordinal) == true;
            foreach (var rep in group.Elements(ns + "Representation"))
            {
                string? mime = (string?)rep.Attribute("mimeType") ?? (string?)group.Attribute("mimeType");
                hasAudio |= mime?.StartsWith("audio/", StringComparison.Ordinal) == true;
                if (mime is not ("audio/mp4" or "video/mp4")) continue;
                var path = rep.Element(ns + "BaseURL")?.Value.Trim();
                if (string.IsNullOrEmpty(path) || !Uri.TryCreate(manifest, path, out var uri) ||
                    !PostAddress.IsAsset(PostSite.Reddit, uri) || uri.IdnHost != manifest.IdnHost ||
                    uri.Segments[1] != manifest.Segments[1])
                    continue;
                _ = int.TryParse((string?)rep.Attribute("bandwidth"), out int rate);
                if (mime == "audio/mp4")
                {
                    if (audio is null || rate > audio.Bitrate) audio = new(uri, Bitrate: rate);
                }
                else if (int.TryParse((string?)rep.Attribute("height"), out int height) && height > 0 &&
                    (ceiling is null || height <= ceiling))
                {
                    _ = int.TryParse((string?)rep.Attribute("width"), out int width);
                    videos.Add(new(uri, width, height, rate));
                }
            }
        }
        if (hasAudio && audio is null) throw new DownloadException("未找到可用的 Reddit 音轨，未保存无声副本。");
        var video = videos.OrderByDescending(v => v.Height).ThenByDescending(v => v.Bitrate).FirstOrDefault()
            ?? throw new DownloadException("未找到符合画质设置的 Reddit 视频。");
        return new(video, audio);
    }

    internal static async Task<(string Path, string Title)?> TryDownloadAsync(PostAddress post, PostNetwork network,
        int? ceiling, string work, string ffmpeg, Action<string> updateTitle, Action<DownloadProgress> report,
        CancellationToken token)
    {
        try
        {
            string title = $"Reddit {post.Id}";
            Uri asset = post.Url;
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
            lookup.CancelAfter(TimeSpan.FromSeconds(40));
            if (!post.IsDirect)
            {
                var html = (await network.PageAsync(post, post.Url, lookup.Token).ConfigureAwait(false)).Body;
                // Other link posts still go through the existing general-purpose downloader.
                if (ReadMedia(html, post.Id) is not { } original) return null;
                asset = original;
                var heading = WebUtility.HtmlDecode(Heading.Match(html).Groups[1].Value).Trim();
                if (heading.Length > 0) title = heading;
            }
            title = Path.GetFileNameWithoutExtension(DirectMp4Downloader.GetMp4FileName(title));
            updateTitle(title);
            if (asset.IdnHost == "i.redd.it")
            {
                var gif = new PostMedia(post, PostMediaKind.Gif, 1, asset.AbsolutePath, [new(asset)], null);
                string saved = await PostFile.FetchAsync(network, gif, null, work, ffmpeg, report, token).ConfigureAwait(false);
                return (saved, title);
            }

            var manifest = new Uri(asset.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/DASHPlaylist.mpd");
            var xml = (await network.PageAsync(post, manifest, lookup.Token).ConfigureAwait(false)).Body;
            var tracks = ParseManifest(xml, manifest, ceiling);
            string video = Path.Combine(work, "video.m4s"), audio = Path.Combine(work, "audio.m4s");
            string output = Path.Combine(work, "result.mp4");
            await PostFile.TransferAsync(network, post, tracks.Video, true, video,
                p => report(tracks.Audio is null ? p : p with { Percent = p.Percent * 0.9 }), token).ConfigureAwait(false);
            if (tracks.Audio is not null)
                await PostFile.TransferAsync(network, post, tracks.Audio, true, audio,
                    p => report(p with { Percent = 90 + p.Percent * 0.1, Detail = "正在下载音频" }), token).ConfigureAwait(false);

            report(new(DownloadStatus.Merging, Detail: tracks.Audio is null ? "正在封装视频" : "正在合并音视频"));
            string[] audioArgs = tracks.Audio is null ? ["-map", "0:v:0"] :
                ["-protocol_whitelist", "file", "-f", "mov", "-i", audio, "-map", "0:v:0", "-map", "1:a:0"];
            var start = VideoDownloader.CreateToolStartInfo(ffmpeg, work,
                ["-nostdin", "-hide_banner", "-v", "error", "-xerror", "-abort_on", "empty_output_stream",
                 "-protocol_whitelist", "file", "-f", "mov", "-i", video, .. audioArgs,
                 "-c", "copy", "-movflags", "+faststart", "-n", output]);
            if (await VideoDownloader.RunToolAsync(start, _ => { }, _ => { }, token).ConfigureAwait(false) != 0 ||
                !File.Exists(output) || !VideoDownloader.ContainsMp4Video(output, token))
                throw new DownloadException("Reddit 视频封装失败，未保存不完整的文件。");
            return (output, title);
        }
        catch (XmlException) { throw new DownloadException("Reddit 返回的视频清单无效。"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("读取 Reddit 帖子超时，请检查网络后重试。");
        }
        catch (HttpRequestException) { throw new DownloadException("无法连接 Reddit，请检查网络后重试。"); }
    }
}
