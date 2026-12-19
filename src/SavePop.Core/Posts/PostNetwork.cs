using System.Net;
using System.Text;

namespace SavePop.Core;

/// <summary>Anonymous, bounded requests. Validate every redirect before sending it.</summary>
internal sealed class PostNetwork(HttpClient? testClient = null)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = 6
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    internal async Task<HttpResponseMessage> OpenAsync(PostAddress source, Uri url, bool page, CancellationToken token,
        Uri? equivalentPhoto = null)
    {
        for (int i = 0; i < 6; i++)
        {
            if (!(page ? source.AllowPage(url) : PostAddress.IsAsset(source.Site, url)))
                throw new DownloadException("网站返回了不受支持的媒体地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(source.Site switch
            {
                PostSite.Reddit => "SavePop/1.0 (Windows; public media)",
                PostSite.Douyin or PostSite.Kuaishou => "Mozilla/5.0 (iPhone; CPU iPhone OS 16_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.0 Mobile/15E148 Safari/604.1",
                _ => "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36"
            });
            request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            if (!page && !source.IsDirect)
                request.Headers.Referrer = new Uri(source.Url.GetLeftPart(UriPartial.Authority) + "/");
            var response = await (testClient ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (!page && source.Site == PostSite.Pinterest && equivalentPhoto is not null &&
                    response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    url = equivalentPhoto;
                    equivalentPhoto = null;
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                    response.Headers.Location is { } next && Uri.TryCreate(url, next, out var target))
                {
                    if (source.Site == PostSite.Reddit && target.GetLeftPart(UriPartial.Path) != url.GetLeftPart(UriPartial.Path))
                        throw new DownloadException("Reddit 返回了其他资源，已停止下载。");
                    url = target;
                    continue;
                }
                throw new DownloadException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when source.Site == PostSite.Zhihu =>
                        page ? "知乎限制了公开访问，请确认内容无需登录即可查看。" : "知乎视频地址已过期或限制访问，请重新下载。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when source.Site == PostSite.Kuaishou =>
                        page ? "快手限制了公开访问，请确认作品可公开播放。" : "快手视频地址已失效或限制访问，请重新下载。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when source.Site == PostSite.Douyin =>
                        "抖音限制了公开访问，请确认作品可公开播放。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when source.Site == PostSite.Reddit =>
                        "Reddit 限制了公开访问，请确认帖子是否无需登录即可查看。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when source.Site == PostSite.TikTok =>
                        page ? "TikTok 限制了公开访问，请确认帖子是否无需登录即可查看。" : "TikTok 媒体已失效或限制访问，请稍后重试。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => page
                        ? "网站限制了匿名访问。可在 Edge 打开帖子，再点「选择下载」。"
                        : "媒体链接已失效或网站限制访问，请重新选择。",
                    HttpStatusCode.TooManyRequests => "网站限制了请求频率，请稍后再试。",
                    HttpStatusCode.NotFound => "找不到这条帖子或媒体已被移除。",
                    _ => $"未能读取媒体，网站返回 HTTP {(int)response.StatusCode}。"
                });
            }
        }
        throw new DownloadException("网站跳转次数过多。");
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int maxBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maxBytes) throw new DownloadException("网站数据过大。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > maxBytes) throw new DownloadException("网站数据过大。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal async Task<(string Body, Uri Location)> PageAsync(PostAddress source, Uri url, CancellationToken token)
    {
        using var response = await OpenAsync(source, url, true, token).ConfigureAwait(false);
        var body = await ReadAsync(response, 8 * 1024 * 1024, token).ConfigureAwait(false);
        return (Encoding.UTF8.GetString(body), response.RequestMessage?.RequestUri ?? url);
    }

    internal async Task<byte[]?> PreviewAsync(PostMedia item, CancellationToken cancellationToken)
    {
        if (item.Preview is not { } preview) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            var photo = item.Files[0];
            using var response = await OpenAsync(item.Post, preview, false, timeout.Token,
                preview == photo.Url ? photo.EquivalentPhoto : null).ConfigureAwait(false);
            var bytes = await ReadAsync(response, 3 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            return PostFile.ImageExtension(bytes) is not null ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DownloadException or OperationCanceledException)
        {
            // A missing cover never disables the item.
            return null;
        }
    }
}
