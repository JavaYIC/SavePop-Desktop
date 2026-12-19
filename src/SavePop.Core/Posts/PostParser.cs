using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SavePop.Protocol;

namespace SavePop.Core;

internal sealed record TikTokSound(Uri Url, string Name, double Duration);

internal static partial class PostParser
{
    private static JsonElement At(this JsonElement value, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value)) return default;
        return value;
    }

    private static string? Text(this JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    private static int Number(this JsonElement value) =>
        int.TryParse(value.Text(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static IEnumerable<JsonElement> Entries(this JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var entry in value.EnumerateArray()) yield return entry;
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var entry in value.EnumerateObject()) yield return entry.Value;
    }

    // Read only data belonging to this post. In particular never scrape suggestions or avatars.
    private static IEnumerable<string> Scripts(string html, string marker)
    {
        int start = 0;
        while ((start = html.IndexOf("<script", start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int body = html.IndexOf('>', start);
            if (body < 0) yield break;
            int end = html.IndexOf("</script", body, StringComparison.OrdinalIgnoreCase);
            if (end < 0) yield break;
            if (html.AsSpan(start, end - start).Contains(marker, StringComparison.Ordinal))
                yield return html[(body + 1)..end];
            start = end + 8;
        }
    }

    private static JsonDocument? Parse(string text)
    {
        try { return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 96 }); }
        catch (JsonException) { return null; }
    }

    private static readonly Regex Resolution = new(@"/(\d{1,5})x(\d{1,5})/", RegexOptions.NonBacktracking);

    private static MediaFile? Variant(PostAddress post, JsonElement entry)
    {
        if (post.Asset(entry.At("url").Text() ?? entry.Text()) is not { } link ||
            !link.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        int width = entry.At("width").Number(), height = entry.At("height").Number();
        if (height == 0 && Resolution.Match(link.AbsolutePath) is { Success: true } size)
        {
            width = int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture);
            height = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        return new(link, width, height, entry.At("bitrate").Number());
    }

    internal static void ReadX(PostBuilder target, string json)
    {
        using var doc = Parse(json);
        if (doc is null) return;
        var tweet = doc.RootElement.At("data", "tweetResult", "result");
        if (tweet.At("tweet").ValueKind == JsonValueKind.Object) tweet = tweet.At("tweet");
        var legacy = tweet.At("legacy");
        if (tweet.ValueKind != JsonValueKind.Object) legacy = doc.RootElement;
        if ((tweet.At("rest_id").Text() ?? legacy.At("id_str").Text()) != target.Post.Id) return;
        var details = legacy.At("extended_entities", "media");
        if (details.ValueKind != JsonValueKind.Array) details = legacy.At("mediaDetails");
        int index = 0;
        foreach (var media in details.Entries().Take(PostAddress.Limit + 1))
            AddXMedia(target, media, ++index);
        if (index > 0) return;

        var card = tweet.At("card");
        if (card.ValueKind != JsonValueKind.Object) card = legacy.At("card");
        if (card.At("legacy").ValueKind == JsonValueKind.Object) card = card.At("legacy");
        ReadXCarousel(target, card.At("binding_values"));
    }

    private static void ReadXCarousel(PostBuilder target, JsonElement bindings)
    {
        // X embeds the card as a JSON string. media_entities is a lookup table,
        // not presentation order, and can include assets that aren't in the slides.
        var binding = bindings.ValueKind == JsonValueKind.Object ? bindings.At("unified_card") :
            bindings.Entries().FirstOrDefault(b => b.At("key").Text() == "unified_card").At("value");
        if (binding.At("string_value").Text() is not { } json) return;
        using var doc = Parse(json);
        if (doc is null) return;
        var card = doc.RootElement;
        var slides = card.At("layout", "data", "slides");
        if (slides.ValueKind != JsonValueKind.Array) return;
        var components = card.At("component_objects");
        var entities = card.At("media_entities");
        int index = 0;
        foreach (var slide in slides.Entries().Take(PostAddress.Limit + 1))
        {
            index++;
            var component = slide.Entries().Take(PostAddress.Limit)
                .Select(part => part.Text() is { Length: > 0 and <= 128 } name ? components.At(name) : default)
                .FirstOrDefault(part => part.At("type").Text() == "media");
            if (component.At("data", "id").Text() is not { Length: > 0 and <= 128 } key)
            {
                target.Partial = true;
                continue;
            }
            AddXMedia(target, entities.At(key), index, key);
        }
    }

    private static void AddXMedia(PostBuilder target, JsonElement media, int index, string? identity = null)
    {
        var image = target.Post.Asset(media.At("media_url_https").Text());
        var type = media.At("type").Text();
        if (type == "photo" && image is not null)
        {
            var orig = new UriBuilder(image) { Query = "name=orig" }.Uri;
            var small = new UriBuilder(image) { Query = "name=small" }.Uri;
            target.Add(PostMediaKind.Photo, index,
                [new(orig, media.At("original_info", "width").Number(), media.At("original_info", "height").Number())],
                small, identity);
        }
        else if (type is "video" or "animated_gif")
        {
            var variants = media.At("video_info", "variants").Entries().Select(v => Variant(target.Post, v)).OfType<MediaFile>();
            target.Add(type == "animated_gif" ? PostMediaKind.Gif : PostMediaKind.Video, index, variants,
                image, identity ?? image?.AbsolutePath);
        }
        else target.Partial = true;
    }

    internal static TikTokSound ReadTikTokSound(PostAddress post, string html)
    {
        foreach (var script in Scripts(html, "__UNIVERSAL_DATA_FOR_REHYDRATION__"))
        {
            using var doc = Parse(script);
            if (doc is null) continue;
            var detail = doc.RootElement.At("__DEFAULT_SCOPE__", "webapp.video-detail");
            if (detail.At("statusCode").Number() == 10204)
                throw new DownloadException("TikTok 提示原帖不存在，无法获取配乐。");
            if (detail.At("statusCode").Number() != 0)
                throw new DownloadException("TikTok 未公开此帖，无法获取配乐。");
            var item = detail.At("itemInfo", "itemStruct");
            if (item.At("id").Text() != post.Id) continue;

            // Only the linked sound belongs here. Never substitute video.playAddr or a suggested song.
            var music = item.At("music");
            double duration = music.At("duration").Number();
            if (double.TryParse(music.At("preciseDuration", "preciseDuration").Text(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double precise) && precise > 0)
                duration = Math.Max(precise, duration);
            return ValidateSound(post, new(post.Id, music.At("id").Text(), music.At("playUrl").Text(), duration,
                music.At("title").Text(), music.At("authorName").Text()));
        }
        throw new DownloadException("TikTok 未返回帖子数据。请在 Edge 打开原帖，加载完成后从 SavePop 扩展下载配乐。");
    }

    internal static TikTokSound ValidateSound(PostAddress post, TikTokSoundHint hint)
    {
        if (!post.SupportsTikTokSound || post.IsShare || hint.PostId != post.Id)
            throw new DownloadException("配乐与当前帖子不匹配，请重新打开扩展。");
        if (hint.MusicId is not { Length: > 0 and <= 24 } id || !id.All(char.IsAsciiDigit) ||
            post.Asset(hint.PlayUrl) is not { } url)
            throw new DownloadException("此帖未提供可下载的独立配乐。只需视频中的声音时，请选「原始音轨」。");
        if (hint.Duration is not (> 0 and <= 86400))
            throw new DownloadException("无法核实 TikTok 配乐时长，未保存文件。");
        static bool IsLabel(string? value) => !string.IsNullOrWhiteSpace(value) &&
            !value.Contains("://", StringComparison.Ordinal);
        var name = IsLabel(hint.Title) ? hint.Title! : $"TikTok {id}";
        if (IsLabel(hint.Author)) name += $" - {hint.Author}";
        return new(url, DirectMp4Downloader.SafeFileStem(name), hint.Duration);
    }

    internal static void ReadTikTok(PostBuilder target, string html)
    {
        foreach (var script in Scripts(html, "__UNIVERSAL_DATA_FOR_REHYDRATION__"))
        {
            using var doc = Parse(script);
            if (doc is null) continue;
            var item = doc.RootElement.At("__DEFAULT_SCOPE__", "webapp.video-detail", "itemInfo", "itemStruct");
            if (item.At("id").Text() != target.Post.Id) continue;
            int index = 0;
            foreach (var image in item.At("imagePost", "images").Entries().Take(PostAddress.Limit + 1))
            {
                index++;
                var full = image.At("imageURL", "urlList").Entries().Select(x => target.Post.Asset(x.Text())).OfType<Uri>();
                var small = image.At("thumbnail", "urlList").Entries().Select(x => target.Post.Asset(x.Text())).OfType<Uri>().FirstOrDefault();
                int width = image.At("imageWidth").Number(), height = image.At("imageHeight").Number();
                target.Add(PostMediaKind.Photo, index, full.Select(uri => new MediaFile(uri, width, height)),
                    small, image.At("imageURL", "uri").Text());
            }
            if (index > 0) return;
        }
    }

    internal static void ReadPinterest(PostBuilder target, string html)
    {
        var id = target.Post.Id;
        // Pinterest serves both Redux hydration and Relay records. Read JSON only, never run the script.
        foreach (var marker in new[] { "__PWS_INITIAL_PROPS__", "__PWS_RELAY_REGISTER_COMPLETED_REQUEST__" })
        {
            foreach (var script in Scripts(html, marker))
            {
                if (!script.Contains(id, StringComparison.Ordinal)) continue;
                int start = script.IndexOf('{'), end = script.LastIndexOf('}');
                if (start < 0 || end <= start) continue;
                using var doc = Parse(script[start..(end + 1)]);
                if (doc is null) continue;
                var pin = doc.RootElement.At("initialReduxState", "pins", id);
                if (pin.ValueKind != JsonValueKind.Object)
                    pin = doc.RootElement.At("data", "v3GetPinQueryv2", "data");
                if ((pin.At("entityId").Text() ?? pin.At("id").Text()) != id) continue;
                int index = 0;
                var pages = pin.At("story_pin_data", "pages").Entries().Concat(pin.At("storyPinData", "pages").Entries());
                foreach (var page in pages.Take(PostAddress.Limit + 1))
                {
                    int before = index;
                    foreach (var block in page.At("blocks").Entries().Take(PostAddress.Limit + 1))
                        if (AddPinMedia(target, block, index + 1)) index++;
                    if (index == before && AddPinMedia(target, page, index + 1)) index++;
                    if (before == index) target.Partial = true;
                }
                var slots = pin.At("carousel_data", "carousel_slots").Entries()
                    .Concat(pin.At("carouselData", "carouselSlots").Entries());
                foreach (var slot in slots.Take(PostAddress.Limit + 1))
                    if (!AddPinMedia(target, slot, ++index)) target.Partial = true;
                if (index == 0 && !target.Partial) AddPinMedia(target, pin, 1);
                if (target.Items.Count > 0) return;
            }
        }
    }

    private static bool AddPinMedia(PostBuilder target, JsonElement entry, int index)
    {
        var image = entry.At("images_orig");
        if (image.ValueKind != JsonValueKind.Object) image = entry.At("images", "orig");
        if (image.ValueKind != JsonValueKind.Object) image = entry.At("image", "images", "originals");
        if (image.ValueKind != JsonValueKind.Object) image = entry.At("images", "originals");
        if (image.At("url").Text() is null) image = entry.At("images_1200x");
        if (image.At("url").Text() is null) image = entry.At("images_750x");
        var link = target.Post.Asset(image.At("url").Text());
        var thumbnail = target.Post.Asset(entry.At("images_236x", "url").Text() ??
            entry.At("images", "236x", "url").Text() ?? entry.At("image", "images", "474x", "url").Text());
        var video = entry.At("video");
        if (video.ValueKind != JsonValueKind.Object) video = entry.At("videos");
        if (video.ValueKind != JsonValueKind.Object) video = entry.At("videoDataV2");
        bool isGif = link?.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) == true;
        if (!isGif && (video.ValueKind == JsonValueKind.Object || entry.At("isVideo").ValueKind == JsonValueKind.True))
        {
            var files = video.At("video_list").Entries().Concat(video.At("videoList").Entries())
                .Concat(video.Entries()).Select(v => Variant(target.Post, v)).OfType<MediaFile>();
            target.Add(PostMediaKind.Video, index, files, thumbnail ?? link, video.At("id").Text());
            return true;
        }
        if (link is null) return false;
        var photo = new MediaFile(link, image.At("width").Number(), image.At("height").Number());
        if (!isGif && photo.Width > 0 && photo.Height > 0 && PostMedia.PinPhotoPath(link) is { } path)
        {
            // A story block and its page cover may share an index but show different images.
            // Only consider full-size alternatives from this very block, never the page cover.
            var sizes = entry.At("image", "images");
            foreach (var alternate in new[] { sizes.At("750x"), sizes.At("736x"), entry.At("images_750x"), entry.At("images", "736x") })
            {
                if (alternate.At("width").Number() != photo.Width || alternate.At("height").Number() != photo.Height ||
                    target.Post.Asset(alternate.At("url").Text()) is not { } url || url.AbsolutePath == link.AbsolutePath ||
                    PostMedia.PinPhotoPath(url) != path) continue;
                photo = photo with { EquivalentPhoto = url };
                break;
            }
        }
        target.Add(PostMediaKind.Photo, index, [photo], thumbnail);
        return true;
    }

    // Only use declared photographs as pictures. A failed video lookup must never silently save its poster.
    internal static void ReadExtractor(PostBuilder target, string json)
    {
        using var doc = Parse(json);
        if (doc is null) return;
        var entry = doc.RootElement;
        var id = entry.At("id").Text();
        if (id is not { Length: > 0 and <= 64 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return;
        int index = entry.At("playlist_index").Number();
        if (index == 0) index = target.Next;
        var best = target.Post.Asset(entry.At("thumbnail").Text());
        var thumbnails = entry.At("thumbnails").Entries()
            .Select(t => target.Post.Asset(t.At("url").Text()) is { } u
                ? new MediaFile(u, t.At("width").Number(), t.At("height").Number()) : null)
            .OfType<MediaFile>().OrderByDescending(t => (long)t.Width * t.Height).ToArray();
        var small = thumbnails.LastOrDefault(t => t.Width >= 220)?.Url;
        var preview = small ?? best;
        if (entry.At("vcodec").Text() is not (null or "none") || entry.At("ext").Text() == "mp4")
        {
            var candidate = target.Post.Asset(entry.At("url").Text()) ?? best;
            if (candidate is null) { target.Partial = true; return; }
            target.Add(PostMediaKind.Video, index, [new(candidate, entry.At("width").Number(), entry.At("height").Number())],
                preview, id, id);
        }
        else if (target.Post.Site is PostSite.Instagram or PostSite.Pinterest && best is not null &&
            entry.At("duration").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            var file = thumbnails.FirstOrDefault(t => t.Url == best) ?? new MediaFile(best);
            target.Add(PostMediaKind.Photo, index, [file], preview, id);
        }
        else target.Partial = true;
    }
}
