using System.Globalization;
using System.Text.RegularExpressions;
using SavePop.Protocol;

namespace SavePop.Core;

public enum PostSite { Instagram, X, TikTok, Pinterest, Reddit, Douyin, Kuaishou, Zhihu }

/// <summary>Only individual public posts and media on the corresponding CDN. No feeds or profiles.</summary>
public sealed class PostAddress
{
    private PostAddress(PostSite site, Uri url, string id, int? requested = null, bool direct = false, bool shared = false)
    {
        Site = site;
        Url = url;
        Id = id;
        Requested = requested;
        IsDirect = direct;
        IsShare = shared;
    }

    public PostSite Site { get; }
    public Uri Url { get; }
    public string Id { get; }
    public int? Requested { get; }
    internal bool IsShare { get; }
    internal bool IsDirect { get; }
    public bool SupportsTikTokSound => Site == PostSite.TikTok && !IsDirect;
    public const int Limit = 100;

    // Single-video pages use the regular Add button, not the multi-item picker.
    internal static PostAddress? Douyin(Uri source)
    {
        if (source is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return null;
        var parts = source.AbsolutePath.Trim('/').Split('/');
        string? id = (source.IdnHost, parts) switch
        {
            ("www.douyin.com" or "douyin.com", ["video", var n]) => n,
            ("jingxuan.douyin.com", ["m", "video", var n]) => n,
            ("www.iesdouyin.com" or "www.douyin.com", ["share", "video", var n]) => n,
            _ => null
        };
        return id is { Length: >= 15 and <= 20 } && id.All(char.IsAsciiDigit)
            ? new(PostSite.Douyin, new Uri($"https://www.iesdouyin.com/share/video/{id}/"), id)
            : null;
    }

    internal static PostAddress? Kuaishou(Uri source)
    {
        if (source is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return null;
        var parts = source.AbsolutePath.Trim('/').Split('/');
        string? id = (source.IdnHost, parts) switch
        {
            ("www.kuaishou.com" or "kuaishou.com", ["short-video", var n]) => n,
            ("v.m.chenzhongtech.com", ["fw", "photo", var n]) => n,
            _ => null
        };
        return id is { Length: >= 8 and <= 32 } && id.All(char.IsAsciiLetterOrDigit)
            ? new(PostSite.Kuaishou, new Uri($"https://v.m.chenzhongtech.com/fw/photo/{id}"), id)
            : null;
    }

    internal static PostAddress? Zhihu(Uri source)
    {
        if (source is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return null;
        var parts = source.AbsolutePath.Trim('/').Split('/');
        static bool Number(string value) => value.Length is >= 1 and <= 20 && value.All(char.IsAsciiDigit);
        if (!Number(parts[^1])) return null;
        string id = parts[^1];
        if (source.IdnHost == "zhuanlan.zhihu.com" && parts is ["p", _])
            return new(PostSite.Zhihu, new Uri($"https://zhuanlan.zhihu.com/p/{id}"), id);
        if (source.IdnHost is not ("www.zhihu.com" or "zhihu.com")) return null;
        string? path = parts switch
        {
            ["pin" or "answer" or "video", _] => $"{parts[0]}/{id}",
            ["question", var q, "answer", _] when Number(q) => $"question/{q}/answer/{id}",
            ["tardis", "zm" or "bd", "ans", _] => $"answer/{id}",
            _ => null
        };
        if (parts is ["tardis", "zm" or "bd", "art", _])
            return new(PostSite.Zhihu, new Uri($"https://zhuanlan.zhihu.com/p/{id}"), id);
        return path is null ? null : new(PostSite.Zhihu, new Uri("https://www.zhihu.com/" + path), id);
    }

    internal static PostAddress? Reddit(Uri? source)
    {
        if (source is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }) return null;
        if (source.IdnHost == "i.redd.it" && IsAsset(PostSite.Reddit, source))
            return new(PostSite.Reddit, source, Path.GetFileNameWithoutExtension(source.AbsolutePath), direct: true);
        if (source.IdnHost is not ("www.reddit.com" or "reddit.com" or "old.reddit.com" or "m.reddit.com"))
            return null;
        var parts = source.AbsolutePath.Trim('/').Split('/');
        if (parts is not (["r", _, "comments", _] or ["r", _, "comments", _, _]) ||
            parts[1].Length is 0 or > 64 || !parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
            parts[3].Length is 0 or > 16 || !parts[3].All(char.IsAsciiLetterOrDigit)) return null;
        var embed = new Uri("https://embed.reddit.com" + source.AbsolutePath.TrimEnd('/') + "/");
        return new(PostSite.Reddit, embed, parts[3]);
    }

    private static readonly Regex Pinterest = new(
        @"^(?:[a-z]{2,3}(?:-[a-z]{2})?\.)?pinterest\.(?:com(?:\.(?:au|mx|br|tr|ar|pt|ph|vn|co))?|co\.(?:uk|nz|kr|za)|de|fr|it|es|ca|nl|jp|ch|at|ru|pt|se|dk|ie|cl|ph|nz|cz|pl|in|kr|id|fi|be)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static PostAddress? Parse(string? address)
    {
        try { return ParseCore(address); }
        catch (UriFormatException) { return null; } // The URL can still be partially typed in the desktop input.
    }

    private static PostAddress? ParseCore(string? address)
    {
        if (BridgeFrames.ReadSource(address) is not { IsDefaultPort: true } uri ||
            uri.HostNameType != UriHostNameType.Dns) return null;
        var host = uri.IdnHost;
        if (Zhihu(uri) is { } zhihu) return zhihu;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        static bool Code(string s) => s.Length is >= 1 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        static bool Username(string s) => s.Length is >= 1 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.');
        static bool Number(string s) => s.Length is >= 1 and <= 24 && s.All(char.IsAsciiDigit);
        static int? Index(string s) =>
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is > 0 and <= Limit ? n : null;
        if (host is "www.instagram.com" or "instagram.com" or "m.instagram.com")
        {
            if (parts is [var owner, "p" or "reel" or "tv", _] && Username(owner)) parts = parts[1..];
            if (parts is ["p" or "reel" or "reels" or "tv", var id] && Code(id))
            {
                var section = parts[0] == "reels" ? "reel" : parts[0];
                var index = uri.Query.TrimStart('?').Split('&').FirstOrDefault(x => x.StartsWith("img_index=", StringComparison.Ordinal));
                return new(PostSite.Instagram, new Uri($"https://www.instagram.com/{section}/{id}/"), id,
                    index is null ? null : Index(index[10..]));
            }
        }
        if (host is "x.com" or "www.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com" or "mobile.x.com")
        {
            if (parts is ["i", "web", "status", _, ..]) parts = ["i", .. parts[2..]];
            if (parts is [var name, "status" or "statuses", var id, ..] && Username(name) && Number(id) &&
                (parts.Length == 3 || parts is [_, _, _, "photo" or "video", var number] && Index(number) is not null))
                return new(PostSite.X, new Uri($"https://x.com/{name}/status/{id}"), id,
                    parts.Length == 5 ? Index(parts[4]) : null);
        }
        if (host is "www.tiktok.com" or "tiktok.com" or "m.tiktok.com")
        {
            if (parts is [var owner, "photo" or "video", var id] && owner.StartsWith('@') && Username(owner[1..]) && Number(id))
                return new(PostSite.TikTok, new Uri($"https://www.tiktok.com/{owner}/{parts[1]}/{id}"), id);
            if (parts is ["t", var code] && Code(code))
                return new(PostSite.TikTok, new Uri($"https://www.tiktok.com/t/{code}/"), code, shared: true);
        }
        if (host is "vm.tiktok.com" or "vt.tiktok.com" or "pin.it" && parts is [var share] && Code(share))
            return new(host == "pin.it" ? PostSite.Pinterest : PostSite.TikTok,
                new Uri($"https://{host}/{share}"), share, shared: true);
        if (Pinterest.IsMatch(host) && parts is ["pin", var pin])
        {
            var id = pin.Split("--", StringSplitOptions.None)[^1];
            if (Number(id)) return new(PostSite.Pinterest, new Uri($"https://www.pinterest.com/pin/{id}/"), id);
        }

        foreach (var site in Enum.GetValues<PostSite>())
        {
            if (site is PostSite.Reddit or PostSite.Douyin or PostSite.Kuaishou or PostSite.Zhihu) continue;
            if (IsAsset(site, uri) && (IsPhotoPath(uri) || uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
                return new(site, uri, "media", direct: true);
        }
        return null;
    }

    internal static bool IsPhotoPath(Uri uri) => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant()
        is ".gif" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".avif" ||
        uri.IdnHost == "pbs.twimg.com" && uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal);

    internal static bool IsAsset(PostSite site, Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.HostNameType != UriHostNameType.Dns ||
            url.UserInfo.Length > 0 || url.AbsoluteUri.Length > BridgeFrames.MaxSourceLength) return false;
        string host = url.IdnHost;
        bool Within(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        return site switch
        {
            PostSite.Instagram => Within("cdninstagram.com") || Within("fbcdn.net"),
            PostSite.X => host is "pbs.twimg.com" or "video.twimg.com",
            PostSite.TikTok => Within("tiktokcdn.com") || Within("tiktokcdn-us.com") || Within("tiktokcdn-eu.com") ||
                Within("tiktokv.com") || Within("tiktokv.us") || Within("muscdn.com") || Within("ibytedtos.com") ||
                Within("tiktokcdn-in.com") || host == "www.tiktok.com" &&
                    url.AbsolutePath.StartsWith("/aweme/v1/play/", StringComparison.Ordinal),
            PostSite.Pinterest => Within("pinimg.com"),
            PostSite.Reddit => RedditDownloader.IsMedia(url),
            PostSite.Zhihu => Within("vzuu.com") && url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                Within("zhimg.com") && IsPhotoPath(url),
            PostSite.Kuaishou => (Within("kwaicdn.com") || Within("kwimgs.com") ||
                host is "cc1.xyydnode.com" or "dl-bm1.yunwillcdn.cn") &&
                url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
                !url.AbsolutePath.Contains("watermark", StringComparison.OrdinalIgnoreCase) &&
                !url.AbsolutePath.Contains("/playwm/", StringComparison.OrdinalIgnoreCase),
            PostSite.Douyin => Within("douyinvod.com") ||
                host == "www.iesdouyin.com" && url.AbsolutePath == "/aweme/v1/play/",
            _ => false
        };
    }

    internal Uri? Asset(string? text) =>
        BridgeFrames.ReadSource(text) is { } value && IsAsset(Site, value) ? value : null;

    internal bool AllowPage(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= BridgeFrames.MaxSourceLength && (Site switch
        {
            PostSite.Pinterest => Pinterest.IsMatch(uri.IdnHost) || uri.IdnHost == "pin.it",
            PostSite.TikTok => uri.IdnHost is "www.tiktok.com" or "m.tiktok.com" or "tiktok.com" or "vm.tiktok.com" or "vt.tiktok.com",
            PostSite.Reddit => uri == Url || RedditDownloader.IsManifest(uri),
            PostSite.Douyin or PostSite.Kuaishou => uri == Url,
            PostSite.Zhihu => uri == ZhihuDownloader.Page(this) || uri.IdnHost == "lens.zhihu.com" &&
                uri.Query.Length == 0 && uri.AbsolutePath.Split('/') is ["", "api", "v4", "videos", var lens] &&
                ZhihuDownloader.IsVideoId(lens),
            _ => false
        });
}
