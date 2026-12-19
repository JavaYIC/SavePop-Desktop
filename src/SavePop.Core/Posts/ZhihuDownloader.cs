using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SavePop.Core;

internal sealed record ZhihuEmbed(string Id, string Title, int Number);

internal static partial class PostParser
{
    private static readonly Regex VideoAnchor = new(@"<a\s[^>]*>", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);
    private static readonly Regex VideoAttributes = new("""\s([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)')""",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);

    private static string PlainTitle(string? value, string fallback)
    {
        string text = WebUtility.HtmlDecode(Regex.Replace(value ?? "", "<[^>]*>", " ", RegexOptions.NonBacktracking)).Trim();
        int divider = text.IndexOf(" | ", StringComparison.Ordinal);
        if (divider > 0) text = text[..divider];
        return DirectMp4Downloader.SafeFileStem(text.Length > 0 ? text : fallback);
    }

    // Only process the requested document's rich text, never the related answers
    // and recommendations serialized alongside it or links quoted as plain text.
    internal static List<ZhihuEmbed> ZhihuEmbeds(PostAddress post, string html)
    {
        const string marker = "window.g_initialProps";
        var result = new List<ZhihuEmbed>();
        int offset = html.IndexOf(marker, StringComparison.Ordinal);
        if (offset < 0) return result;
        var tail = html.AsSpan(offset + marker.Length).TrimStart();
        if (tail.IsEmpty || tail[0] != '=') return result;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(tail[1..].ToString()));
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement.At("renderHtml");
        bool article = post.Url.IdnHost == "zhuanlan.zhihu.com";
        if (root.At("type").Text() != (article ? "art" : "ans") ||
            root.At("content").Text() is not { } content) return result;
        if (root.At("deeplink_url").Text() is { } link && Uri.TryCreate(link, UriKind.Absolute, out var deep) &&
            deep.AbsolutePath.TrimEnd('/').Split('/')[^1] != post.Id) return result;
        if (post.Url.AbsolutePath.Split('/') is ["", "question", var question, "answer", _] &&
            root.At("question_token").Text() is { } actual && question != actual) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match tag in VideoAnchor.Matches(content))
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match attr in VideoAttributes.Matches(tag.Value))
                attrs[attr.Groups[1].Value] = attr.Groups[2].Success ? attr.Groups[2].Value : attr.Groups[3].Value;
            if (!attrs.TryGetValue("class", out var cls) || !cls.Split(' ').Contains("video-box") ||
                attrs.GetValueOrDefault("data-video-playable") == "false") continue;
            string? id = attrs.GetValueOrDefault("data-lens-id");
            if (string.IsNullOrEmpty(id) && Uri.TryCreate(attrs.GetValueOrDefault("href"), UriKind.Absolute, out var href) &&
                href.IdnHost == "www.zhihu.com" && href.AbsolutePath.TrimEnd('/').Split('/') is ["", "video", var video])
                id = video;
            if (id is null || !ZhihuDownloader.IsVideoId(id) || !seen.Add(id)) continue;
            var name = PlainTitle(attrs.GetValueOrDefault("data-name"), root.At("title").Text() ?? $"知乎 {post.Id}");
            result.Add(new(id, name, result.Count + 1));
            if (result.Count > PostAddress.Limit) break;
        }
        return result;
    }

    private static IEnumerable<MediaFile> ZhihuStreams(PostAddress post, JsonElement video)
    {
        static double Real(JsonElement value) => double.TryParse(value.Text(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : 0;
        foreach (var v in video.At("playlist").Entries().Concat(video.At("playlist_v2").Entries()))
        {
            int width = v.At("width").Number(), height = v.At("height").Number();
            double seconds = Real(v.At("duration"));
            if (v.At("format").Text() != "mp4" || width <= 0 || height <= 0 || seconds <= 0 ||
                post.Asset(v.At("play_url").Text() ?? v.At("url").Text()) is not { } url ||
                !url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) continue;
            _ = long.TryParse(v.At("size").Text(), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
            yield return new MediaFile(url, width, height, (long)(Real(v.At("bitrate")) * 1000))
            { Expected = new(size, seconds, v.At("channels").Number() > 0) };
        }
    }

    internal static void ReadZhihuPin(PostBuilder result, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var pin = doc.RootElement;
        if (pin.At("type").Text() != "pin" || pin.At("id").Text() != result.Post.Id ||
            pin.At("is_deleted").ValueKind == JsonValueKind.True || pin.At("view_permission").Text() != "all") return;
        var text = pin.At("content").Entries().FirstOrDefault(v => v.At("type").Text() == "text");
        var title = PlainTitle(text.At("title").Text(), PlainTitle(text.At("content").Text(), $"知乎 {result.Post.Id}"));
        int number = 0;
        foreach (var video in pin.At("content").Entries().Where(v => v.At("type").Text() == "video"))
        {
            if (video.At("status").Text() != "success" || video.At("video_id").Text() is not { } id ||
                !ZhihuDownloader.IsVideoId(id)) continue;
            var files = ZhihuStreams(result.Post, video).Concat(ZhihuStreams(result.Post, video.At("video_info")));
            result.Add(PostMediaKind.Video, ++number, files, result.Post.Asset(video.At("thumbnail").Text()), id,
                videoTitle: number == 1 ? title : $"{number:D2} · {title}");
        }
    }

    internal static void ReadZhihuLens(PostBuilder result, ZhihuEmbed embed, string json, bool multiple)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var name = multiple ? $"{embed.Number:D2} · {embed.Title}" : embed.Title;
        result.Add(PostMediaKind.Video, embed.Number, ZhihuStreams(result.Post, root),
            result.Post.Asset(root.At("cover_url").Text()), embed.Id, videoTitle: name);
    }
}

internal static class ZhihuDownloader
{
    internal static bool IsVideoId(string id) => id.Length is >= 8 and <= 20 && id.All(char.IsAsciiDigit);
    private static Uri Lens(string id) => new($"https://lens.zhihu.com/api/v4/videos/{id}");
    internal static Uri Page(PostAddress post) => post.Url.AbsolutePath.Split('/')[1] switch
    {
        "pin" => new($"https://www.zhihu.com/api/v4/pins/{post.Id}"),
        "video" => Lens(post.Id),
        "p" => new($"https://www.zhihu.com/tardis/zm/art/{post.Id}"),
        _ => new($"https://www.zhihu.com/tardis/zm/ans/{post.Id}")
    };

    internal static async Task<PostBuilder> ReadAsync(PostAddress post, PostNetwork network, bool firstOnly, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(32));
        var result = new PostBuilder(post);
        try
        {
            var page = Page(post);
            var (body, _) = await network.PageAsync(post, page, stop.Token).ConfigureAwait(false);
            if (page.IdnHost == "lens.zhihu.com")
                PostParser.ReadZhihuLens(result, new(post.Id, $"知乎 {post.Id}", 1), body, false);
            else if (page.AbsolutePath.StartsWith("/api/v4/pins/", StringComparison.Ordinal))
                PostParser.ReadZhihuPin(result, body);
            else
            {
                var embeds = PostParser.ZhihuEmbeds(post, body);
                result.Partial = embeds.Count > PostAddress.Limit;
                int consecutiveFailures = 0;
                foreach (var embed in embeds.Take(firstOnly ? 1 : PostAddress.Limit))
                {
                    try
                    {
                        var data = await network.PageAsync(post, Lens(embed.Id), stop.Token).ConfigureAwait(false);
                        PostParser.ReadZhihuLens(result, embed, data.Body, embeds.Count > 1);
                        consecutiveFailures = 0;
                    }
                    catch (Exception ex) when (!firstOnly && embeds.Count > 1 && ex is DownloadException or JsonException)
                    {
                        result.Partial = true;
                        if (++consecutiveFailures >= 2) break;
                    }
                }
            }
        }
        catch (JsonException) { throw new DownloadException("知乎未返回有效的视频清单。"); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            throw new DownloadException("读取知乎视频失败，请检查网络后重试。");
        }
        if (result.Items.Count == 0) throw new DownloadException("未找到可公开播放的知乎内嵌视频。");
        return result;
    }

    internal static async Task<(string Path, string Title)> DownloadAsync(PostAddress post, PostMedia? selected,
        PostNetwork network, int? ceiling, string work, string ffprobe, Action<string> title,
        Action<DownloadProgress> report, CancellationToken token)
    {
        report(new(DownloadStatus.Preparing, Detail: "正在读取知乎视频"));
        var item = selected ?? (await ReadAsync(post, network, true, token).ConfigureAwait(false)).Items[0];
        var file = item.Pick(ceiling);
        if (item.Post.Url != post.Url || file.Expected is not { } expected)
            throw new DownloadException("知乎视频与当前页面不匹配，请重新选择。");
        title(item.Title);
        string temp = Path.Combine(work, "zhihu.mp4");
        await PostFile.TransferAsync(network, post, file, true, temp, report, token).ConfigureAwait(false);
        report(new(DownloadStatus.Merging, Detail: "正在校验知乎画质与时长"));
        await expected.VerifyAsync("知乎", file, temp, work, ffprobe, token).ConfigureAwait(false);
        return (temp, item.Title);
    }
}
