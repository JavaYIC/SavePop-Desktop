using System.Security.Cryptography;
using System.Text;

namespace SavePop.Core;

public enum PostMediaKind { Photo, Gif, Video }

// This is the only extra state written to disk. CDN query strings, previews and headers stay in memory.
public sealed record PostSelection(PostMediaKind Kind, int Number, string Key)
{
    internal bool Valid => Enum.IsDefined(Kind) && Number is > 0 and <= PostAddress.Limit &&
        Key is { Length: 32 } && Key.All(char.IsAsciiHexDigit);

    internal bool Matches(string path) => (Kind, Path.GetExtension(path).ToLowerInvariant()) switch
    {
        (PostMediaKind.Photo, ".jpg" or ".jpeg" or ".png" or ".webp" or ".avif") => true,
        (PostMediaKind.Gif, ".gif") => true,
        (PostMediaKind.Video, ".mp4") => true,
        _ => false
    };
}

internal sealed record MediaFile(Uri Url, int Width = 0, int Height = 0, long Bitrate = 0)
{
    // A second, explicitly published copy of the same photograph at the same resolution.
    internal Uri? EquivalentPhoto { get; init; }
    internal Mp4Info? Expected { get; init; }
}

public sealed class PostMedia
{
    internal PostMedia(PostAddress post, PostMediaKind kind, int number, string identity,
        IReadOnlyList<MediaFile> files, Uri? preview, string? extractorId = null)
    {
        Post = post;
        string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{post.Site}/{post.Id}/{kind}/{value}")).AsSpan(0, 16));
        // Pinterest varies the size directory between its Redux and Relay responses.
        // Canonicalize the identifier only. Network requests always use published URLs.
        if (post.Site == PostSite.Pinterest && !post.IsDirect && kind == PostMediaKind.Photo &&
            identity == files[0].Url.AbsolutePath && PinPhotoPath(files[0].Url) is { } path)
        {
            identity = "/originals/" + path;
            legacyPinKey = Key("/736x/" + path);
        }
        Selection = new(kind, number, Key(identity));
        Files = files;
        Preview = preview;
        ExtractorId = extractorId;
    }

    public PostAddress Post { get; }
    public PostSelection Selection { get; }
    public PostMediaKind Kind => Selection.Kind;
    public int Number => Selection.Number;
    public int Width => Files.FirstOrDefault()?.Width ?? 0;
    public int Height => Files.FirstOrDefault()?.Height ?? 0;
    internal string? VideoTitle { get; init; }
    public string Title => VideoTitle ?? $"{Post.Site} {Post.Id} · {Number:D2}";
    internal IReadOnlyList<MediaFile> Files { get; }
    internal Uri? Preview { get; }
    internal string? ExtractorId { get; }
    private readonly string? legacyPinKey;

    internal bool Matches(PostSelection selection) =>
        selection.Kind == Kind && (selection.Key == Selection.Key || selection.Key == legacyPinKey);

    internal static string? PinPhotoPath(Uri uri)
    {
        if (uri.IdnHost != "i.pinimg.com") return null;
        var path = uri.AbsolutePath;
        if (path.StartsWith("/originals/", StringComparison.Ordinal)) return path["/originals/".Length..];
        if (path.StartsWith("/736x/", StringComparison.Ordinal)) return path["/736x/".Length..];
        return null;
    }

    internal MediaFile Pick(int? ceiling)
    {
        if (Kind != PostMediaKind.Video || ceiling is null) return Files[0];
        if (Post.Site == PostSite.Zhihu)
            return Files.FirstOrDefault(file => Math.Min(file.Width, file.Height) <= ceiling)
                ?? throw new DownloadException($"所选知乎视频没有 {ceiling}p 或更低画质的 MP4。");
        return Files.FirstOrDefault(file => file.Height > 0 && file.Height <= ceiling)
            ?? Files.FirstOrDefault(file => file.Height == 0)
            ?? throw new DownloadException($"所选视频没有 {ceiling}p 或更低画质的 MP4。");
    }
}

public sealed record PostCatalog(IReadOnlyList<PostMedia> Items, string? Notice = null);

internal sealed class PostBuilder(PostAddress post)
{
    private readonly List<PostMedia> items = [];
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    public PostAddress Post => post;
    public IReadOnlyList<PostMedia> Items => items;
    public int Next => items.Count + 1;
    public bool Partial { get; set; }

    public void Add(PostMediaKind kind, int number, IEnumerable<MediaFile> sources,
        Uri? preview = null, string? identity = null, string? extractorId = null, string? videoTitle = null)
    {
        if (number is < 1 or > PostAddress.Limit || items.Count >= PostAddress.Limit)
        {
            Partial = true;
            return;
        }
        var files = sources.Where(x => PostAddress.IsAsset(post.Site, x.Url))
            .DistinctBy(x => x.Url.AbsoluteUri)
            .OrderByDescending(x => (long)x.Width * x.Height).ThenByDescending(x => x.Bitrate).ToArray();
        if (files.Length == 0)
        {
            Partial = true;
            return;
        }
        var first = files[0].Url;
        if (kind == PostMediaKind.Video && post.Site == PostSite.X && first.IdnHost == "video.twimg.com" &&
            first.AbsolutePath.StartsWith("/tweet_video/", StringComparison.Ordinal))
            kind = PostMediaKind.Gif;
        if (kind == PostMediaKind.Photo && first.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            kind = PostMediaKind.Gif;
        if (preview is null && kind != PostMediaKind.Video && !first.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            preview = first;
        var item = new PostMedia(post, kind, number, identity ?? first.AbsolutePath, files, preview, extractorId)
        { VideoTitle = videoTitle };
        if (seen.Add(item.Selection.Key)) items.Add(item);
    }
}
