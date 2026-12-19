using System.ComponentModel;
using System.Diagnostics;
using SavePop.Protocol;

namespace SavePop.Core;

internal sealed class PostReader(VideoDownloader downloader, PostNetwork network)
{
    private const string NoItems = "没有读到这条帖子的公开媒体。可在 Edge 打开帖子，加载所需内容后点「选择下载」。";
    private readonly RecentXPost recent = new();

    internal Task<byte[]?> PreviewAsync(PostMedia item, CancellationToken token) => network.PreviewAsync(item, token);

    internal async Task<PostCatalog> InspectAsync(PostAddress post, IReadOnlyList<PostHint>? hints, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (recent.Find(post, Stopwatch.GetTimestamp()) is { } cached && cached.Items.Count >= (hints?.Count ?? 0))
            return cached;
        var catalog = await InspectFreshAsync(post, hints, token).ConfigureAwait(false);
        recent.Remember(post, catalog, Stopwatch.GetTimestamp());
        return catalog;
    }

    private async Task<PostCatalog> InspectFreshAsync(PostAddress post, IReadOnlyList<PostHint>? hints, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        string? notice = null;
        try
        {
            var data = await ReadAsync(post, limit.Token).ConfigureAwait(false);
            if (data.Items.Count > 0)
                return new(data.Items, data.Partial ? "部分媒体不可用，仅列出可识别的项目。" : null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { notice = "读取超时，请检查网络后重试。"; }
        catch (DownloadException ex) { notice = ex.Message; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Win32Exception or UriFormatException)
        {
            notice = "读取帖子失败，请检查网址和网络，或从 Edge 打开选择下载。";
        }

        token.ThrowIfCancellationRequested();
        if (post.Site != PostSite.Zhihu && hints is { Count: > 0 and <= PostAddress.Limit } && !post.IsDirect && !post.IsShare)
        {
            var visible = new PostBuilder(post);
            foreach (var hint in hints)
            {
                if (hint is null || hint.Type is not ("image" or "video" or "gif") ||
                    post.Asset(hint.Url) is not { } url || hint.Width is < 0 or > 65535 || hint.Height is < 0 or > 65535)
                    continue;
                bool video = url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
                if (hint.Type == "video" && !video || hint.Type == "image" && video) continue;
                var kind = hint.Type switch
                {
                    "video" => PostMediaKind.Video,
                    "gif" => PostMediaKind.Gif,
                    _ => PostMediaKind.Photo
                };
                visible.Add(kind, hint.Index is > 0 and <= PostAddress.Limit ? hint.Index : visible.Next,
                    [new(url, hint.Width, hint.Height)]);
            }
            if (visible.Items.Count > 0)
                return new(visible.Items, "仅显示 Edge 在当前帖子中已加载的媒体，请核对后选择。");
        }
        return new([], notice ?? NoItems);
    }

    internal async Task<PostMedia> ResolveAsync(Uri source, PostSelection selection, CancellationToken token)
    {
        if (PostAddress.Parse(source.AbsoluteUri) is not { } post)
            throw new DownloadException("请重新打开原帖子选择媒体。");
        // A retry must refresh the CDN addresses even when the picker was just opened.
        var catalog = await InspectFreshAsync(post, null, token).ConfigureAwait(false);
        var item = catalog.Items.FirstOrDefault(m => m.Matches(selection));
        if (item is null)
            throw new DownloadException(catalog.Items.Count == 0 && catalog.Notice is not null
                ? catalog.Notice : "帖子已变化或原媒体不可用，请重新打开帖子选择。");
        return item;
    }

    private static async Task<(PostAddress Post, string? Page)> ResolveShareAsync(
        PostNetwork network, PostAddress post, CancellationToken token)
    {
        if (!post.IsShare) return (post, null);
        var redirect = await network.PageAsync(post, post.Url, token).ConfigureAwait(false);
        var final = PostAddress.Parse(redirect.Location.AbsoluteUri);
        if (final is null || final.Site != post.Site || final.IsShare || final.IsDirect)
            throw new DownloadException("分享链接没有指向可识别的帖子，请粘贴完整详情页网址。");
        return (final, redirect.Body);
    }

    private static async Task<string> TikTokPageAsync(PostNetwork network, PostAddress post,
        string? sharedPage, CancellationToken token)
    {
        var detail = new Uri(post.Url.AbsoluteUri.Replace("/photo/", "/video/", StringComparison.Ordinal));
        return sharedPage is not null && post.Url == detail ? sharedPage :
            (await network.PageAsync(post, detail, token).ConfigureAwait(false)).Body;
    }

    internal static async Task<TikTokSound> ReadSoundAsync(PostNetwork network, PostAddress source, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            var (post, page) = await ResolveShareAsync(network, source, limit.Token).ConfigureAwait(false);
            var html = await TikTokPageAsync(network, post, page, limit.Token).ConfigureAwait(false);
            return PostParser.ReadTikTokSound(post, html);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("读取 TikTok 配乐超时，请检查网络后重试。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new DownloadException("无法读取 TikTok 配乐，请检查网络后重试。");
        }
    }

    private async Task<PostBuilder> ReadAsync(PostAddress source, CancellationToken token)
    {
        var (post, sharedPage) = await ResolveShareAsync(network, source, token).ConfigureAwait(false);
        var result = new PostBuilder(post);
        if (post.IsDirect)
        {
            var kind = PostAddress.IsPhotoPath(post.Url) ? PostMediaKind.Photo : PostMediaKind.Video;
            result.Add(kind, 1, [new(post.Url)]);
            return result;
        }

        switch (post.Site)
        {
            case PostSite.Zhihu:
                return await ZhihuDownloader.ReadAsync(post, network, false, token).ConfigureAwait(false);
            case PostSite.X:
                await ReadXAsync(result, token).ConfigureAwait(false);
                return result;
            case PostSite.TikTok:
                var html = await TikTokPageAsync(network, post, sharedPage, token).ConfigureAwait(false);
                PostParser.ReadTikTok(result, html);
                if (post.Url.AbsolutePath.Contains("/photo/", StringComparison.Ordinal)) return result;
                break;
            case PostSite.Pinterest:
                var body = sharedPage ?? (await network.PageAsync(post, post.Url, token).ConfigureAwait(false)).Body;
                PostParser.ReadPinterest(result, body);
                break;
        }
        if (result.Items.Count == 0)
            await ReadExtractorAsync(result, token).ConfigureAwait(false);
        return result;
    }

    private async Task ReadXAsync(PostBuilder target, CancellationToken token)
    {
        // The ordinary video list discards photos and renumbers mixed posts. Inspect only the
        // matching public post from the anonymous extractor's in-memory output. Never log or store it.
        var tool = downloader.FindTool("yt-dlp.exe") ?? throw new DownloadException("未找到 yt-dlp，请检查工具目录。");
        var info = VideoDownloader.CreateToolStartInfo(tool, Path.GetDirectoryName(tool)!,
        [
            "--ignore-config", "--no-plugin-dirs", "--socket-timeout", "12", "--retries", "0",
            "--extractor-retries", "0", "--no-warnings", "--no-colors", "--yes-playlist", "--skip-download",
            "--dump-pages", "--ignore-no-formats-error", "--", target.Post.Url.AbsoluteUri
        ]);
        var gate = new object();
        string? error = null;
        void Read(string line)
        {
            if (line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                error = ExtractorError(line) ?? error;
                return;
            }
            if (line.Length is < 256 or > 8388608 || line.Length % 4 != 0) return;
            lock (gate)
            {
                if (target.Items.Count > 0) return;
                byte[] bytes = new byte[line.Length / 4 * 3];
                if (!Convert.TryFromBase64String(line, bytes, out int size)) return;
                var page = bytes.AsSpan(0, size);
                if (page.IndexOf("media_url_https"u8) < 0 && page.IndexOf("unified_card"u8) < 0) return;
                PostParser.ReadX(target, System.Text.Encoding.UTF8.GetString(bytes, 0, size));
            }
        }
        int exit = await VideoDownloader.RunToolAsync(info, Read, Read, token).ConfigureAwait(false);
        if (target.Items.Count == 0 && (error is not null || exit != 0))
            throw new DownloadException(error ?? "暂时无法读取 X 帖子，请检查网络后重试。");
    }

    // Do not expose raw tool output or CDN parameters in UI errors or stored history.
    private static string? ExtractorError(string line)
    {
        bool Has(string part) => line.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has("429") || Has("rate limit")) return "网站限制了请求频率，请稍后再试。";
        if (Has("login") || Has("sign in") || Has("HTTP Error 403"))
            return "网站要求登录或验证，请在 Edge 打开原帖后选择下载。";
        if (Has("unavailable") || Has("not found") || Has("does not exist") || Has("not available"))
            return "暂时无法读取这条帖子，请确认它仍可公开访问，或从 Edge 中选择。";
        if (Has("timed out") || Has("connection")) return "读取帖子时连接中断，请检查网络。";
        return null;
    }

    private async Task ReadExtractorAsync(PostBuilder target, CancellationToken token)
    {
        var tool = downloader.FindTool("yt-dlp.exe") ?? throw new DownloadException("未找到 yt-dlp，请检查工具目录。");
        var info = VideoDownloader.CreateToolStartInfo(tool, Path.GetDirectoryName(tool)!,
        [
            "--ignore-config", "--no-plugin-dirs", "--yes-playlist", "--playlist-end", (PostAddress.Limit + 1).ToString(),
            "--skip-download", "--ignore-no-formats-error", "--socket-timeout", "12", "--retries", "0",
            "--extractor-retries", "0", "--no-colors", "--encoding", "utf-8",
            "--print", "%(.{id,playlist_index,vcodec,ext,width,height,duration,thumbnail,thumbnails,url})j",
            "--", target.Post.Url.AbsoluteUri
        ]);
        string? error = null;
        var exit = await VideoDownloader.RunToolAsync(info, line =>
        {
            if (line.Length <= 1024 * 1024) PostParser.ReadExtractor(target, line);
            else target.Partial = true;
        }, line =>
        {
            error = ExtractorError(line) ?? error;
        }, token).ConfigureAwait(false);
        if (exit != 0) target.Partial = true;
        if (target.Items.Count == 0 && error is not null) throw new DownloadException(error);
    }
}

// Keep only the latest complete multi-item X listing in memory for a quick second selection.
// The picker still uses the newly pasted link's /video/N to decide which tile to check.
internal sealed class RecentXPost
{
    private sealed record Entry(Uri Source, PostCatalog Catalog, long Created);
    private volatile Entry? last;

    internal void Remember(PostAddress post, PostCatalog catalog, long now)
    {
        if (post.Site != PostSite.X || post.IsDirect) return;
        last = catalog.Notice is null && catalog.Items.Count > 1 ? new(post.Url, catalog, now) : null;
    }

    internal PostCatalog? Find(PostAddress post, long now)
    {
        var entry = last;
        if (entry is null || entry.Source != post.Url || Stopwatch.GetElapsedTime(entry.Created, now) >= TimeSpan.FromSeconds(45))
            return null;
        if (post.Requested is { } index && !entry.Catalog.Items.Any(item => item.Number == index)) return null;
        return entry.Catalog;
    }
}
