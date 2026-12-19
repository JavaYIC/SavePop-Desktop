using System.Net;
using System.Text.Json;
using SavePop.Core;

internal static class KuaishouChecks
{
    private const string Id = "3x5pf8ia4zc76tc";
    private const string Page = "https://www.kuaishou.com/short-video/" + Id;
    private const string Share = "https://v.m.chenzhongtech.com/fw/photo/" + Id;
    private const string Asset = "https://v1.kwaicdn.com/clip.mp4?clientCacheKey=" + Id + "_b.mp4";

    private static object Variant(int width, int height, int rate = 900, int fps = 30, string url = Asset,
        long fileSize = 0, bool mute = true, bool hidden = false, bool watermark = false) =>
        new { width, height, avgBitrate = rate, frameRate = fps, url, fileSize, mute, hidden, watermark };

    private static string Html(object[] variants, string id = Id, int duration = 2000)
    {
        var photo = new
        {
            photoType = "VIDEO",
            photoStatus = 0,
            share_info = "userId=other&photoId=" + id,
            duration,
            caption = "公开 / 测试",
            mainMvUrls = new[] { new { url = "https://v1.kwaicdn.com/export.mp4" } },
            manifest = new { adaptationSet = new[] { new { representation = variants } } }
        };
        var data = new { ignored = new { result = 0 }, item = new { result = 1, photo } };
        return $"<script>window.INIT_STATE = {JsonSerializer.Serialize(data)};</script>";
    }

    private sealed class Server(byte[] video) : HttpMessageHandler
    {
        public string Body = Html([Variant(640, 360, fileSize: video.Length)]);
        public int Hits;
        public bool Redirect;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            switch (request.RequestUri!.AbsoluteUri)
            {
                case Share: response.Content = new StringContent(Body); break;
                case Asset:
                    Hits++;
                    if (Redirect)
                    {
                        response.StatusCode = HttpStatusCode.Redirect;
                        response.Headers.Location = new Uri("https://kuaishou.com.invalid/wrong.mp4");
                    }
                    else response.Content = new ByteArrayContent(video);
                    break;
                default: throw new InvalidOperationException("Unexpected Kuaishou URL");
            }
            return Task.FromResult(response);
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] video, Action<bool, string> check)
    {
        var post = PostAddress.Kuaishou(new Uri(Page + "?from=test"))!;
        check(post.Url.AbsoluteUri == Share && PostAddress.Kuaishou(new Uri(Share))?.Id == Id &&
            PostAddress.Parse(Page) is null, "Kuaishou page enters normal download without opening picker");
        check(new[] { Page + "/other", Page.Replace("short-video", "profile"), Page.Replace("https:", "http:"),
            Page.Replace(".com/", ".com.invalid/"), Page.Replace(Id, "bad_id") }
            .All(s => PostAddress.Kuaishou(new Uri(s)) is null), "Kuaishou rejects unrelated pages");
        KuaishouClip? Parse(string html, int? limit = null) => PostParser.ReadKuaishou(post, html, limit);
        string source = Html([Variant(720, 960, 975), Variant(1080, 1440, 680), Variant(1440, 1920, hidden: true),
            Variant(2160, 3840, watermark: true), Variant(1080, 1440, 980, 24)]);
        check(Parse(source)?.File is { Width: 1080, Height: 1440, Bitrate: 680 } &&
            Parse(source, 720)?.File.Width == 720 && Parse(source, 360) is null, "Kuaishou honors portrait quality cap, fps and visible playback only");
        check(Parse(Html([Variant(960, 720, 973), Variant(960, 720, 1365)]))?.File.Bitrate == 1365,
            "Kuaishou prefers higher bitrate at equal resolution and fps");
        check(Parse(Html([Variant(960, 720)], Id + "1")) is null && Parse("window.INIT_STATE = {") is null &&
            Parse(Html([])) is null, "Kuaishou requires exact post and playback manifest");
        check(new[] { Asset.Replace(Id, "other"), Asset.Replace(".com/", ".com.invalid/"),
            Asset.Replace("clip.mp4", "watermark.mp4"), Asset + "&watermark=1" }
            .All(s => Parse(Html([Variant(640, 360, url: s)])) is null), "Kuaishou rejects wrong post, foreign and watermark assets");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new Server(video);
        using var client = new HttpClient(server);
        var output = Directory.CreateDirectory(Path.Combine(root, "kuaishou")).FullName;
        var downloader = new VideoDownloader(Path.GetDirectoryName(ffmpeg)!, new PostNetwork(client));
        Task<string> Fetch() => downloader.DownloadAsync(new Uri(Page), Guid.NewGuid(), new(output),
            _ => { }, _ => { }, limit.Token);
        var path = await Fetch();
        check(server.Hits == 1 && Path.GetFileName(path) == "公开 _ 测试.mp4" && File.ReadAllBytes(path).SequenceEqual(video),
            "Kuaishou preserves playback bytes through normal download");
        async Task<bool> Refused(string html)
        {
            server.Body = html;
            try { await Fetch(); return false; }
            catch (DownloadException) { return true; }
        }
        check(await Refused(Html([Variant(640, 360, fileSize: video.Length + 5)])) &&
            await Refused(Html([Variant(640, 360)], duration: 9000)), "Kuaishou rejects size or duration mismatch");
        check(await Refused(Html([Variant(720, 960)])) && await Refused(Html([Variant(640, 360, mute: false)])),
            "Kuaishou rejects wrong resolution and missing expected sound");
        server.Redirect = true;
        check(await Refused(Html([Variant(640, 360)])) && Directory.GetFiles(output).Length == 1,
            "Kuaishou blocks foreign redirects and leaves no failed downloads");
    }
}
