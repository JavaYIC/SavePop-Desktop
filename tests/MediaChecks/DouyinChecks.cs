using System.Net;
using System.Text.Json;
using SavePop.Core;

internal static class DouyinChecks
{
    private const string Id = "7675978395465306057";
    private const string Page = "https://www.douyin.com/video/" + Id;
    private const string Share = "https://www.iesdouyin.com/share/video/" + Id + "/";
    private const string Play = "https://www.iesdouyin.com/aweme/v1/play/?video_id=clip0001&ratio=540p&line=0";
    private const string Cdn = "https://v-test.douyinvod.com/test";

    private static string HTML(string key = "clip0001", int duration = 2000, string id = Id)
    {
        var video = new
        {
            width = 640,
            height = 360,
            duration,
            play_addr = new { uri = key, url_list = new[] { "https://www.iesdouyin.com/aweme/v1/playwm/" } }
        };
        var items = new[] { new { aweme_id = id, desc = "SavePop / 测试", video } };
        var loader = new { videoInfoRes = new { item_list = items } };
        var json = JsonSerializer.Serialize(new { loaderData = new { other = new { }, detail = loader } });
        return $"<script>window._ROUTER_DATA = {json};</script>";
    }

    private sealed class Server(byte[] video) : HttpMessageHandler
    {
        public int Hits;
        public int Duration = 2000;
        public string Redirect = Cdn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var result = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            switch (request.RequestUri!.AbsoluteUri)
            {
                case Share: result.Content = new StringContent(HTML(duration: Duration)); break;
                case Play:
                    result.StatusCode = HttpStatusCode.Redirect;
                    result.Headers.Location = new Uri(Redirect);
                    break;
                case Cdn:
                    Hits++;
                    result.Content = new ByteArrayContent(video);
                    break;
                default: throw new InvalidOperationException("Unexpected Douyin request");
            }
            return Task.FromResult(result);
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] video, Action<bool, string> check)
    {
        var post = PostAddress.Douyin(new Uri(Page + "?from=search"))!;
        check(post.Url.AbsoluteUri == Share && PostAddress.Douyin(new Uri(Share))?.Id == Id &&
            PostAddress.Parse(Page) is null, "Douyin public video is a regular download");
        check(new[] { Page + "/more", Page.Replace(".com/", ".com.invalid/"), Page.Replace("video", "note"),
            Page.Replace("https:", "http:"), Page.Replace(Id, "123x") }.All(s => PostAddress.Douyin(new Uri(s)) is null),
            "Douyin rejects non-video pages and foreign origins");
        var parsed = PostParser.ReadDouyin(HTML(), Id)!;
        check(parsed.Title == "SavePop _ 测试" && parsed.PlaybackId == "clip0001", "Douyin safe title and playback identifier");
        check(PostParser.ReadDouyin(HTML(id: "7206378478969605413"), Id) is null &&
            PostParser.ReadDouyin(HTML("id&ratio=bad"), Id) is null &&
            PostParser.ReadDouyin("window._ROUTER_DATA = {", Id) is null, "Douyin rejects cross-post matches and invalid data");
        check(DouyinDownloader.Qualities(parsed with { Width = 720, Height = 1280 }, null).First() == 720 &&
            DouyinDownloader.Qualities(parsed with { Width = 1920, Height = 1080 }, null).First() == 1080 &&
            DouyinDownloader.Qualities(parsed with { Width = 1920, Height = 1080 }, 720).First() == 720,
            "Douyin portrait and landscape quality limits");

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new Server(video);
        using var client = new HttpClient(server);
        var network = new PostNetwork(client);
        var tools = Path.GetDirectoryName(ffmpeg)!;
        var output = Directory.CreateDirectory(Path.Combine(root, "douyin")).FullName;
        var downloader = new VideoDownloader(tools, network);
        Task<string> Fetch() => downloader.DownloadAsync(new Uri(Page), Guid.NewGuid(), new(output, null),
            _ => { }, _ => { }, limit.Token);
        var path = await Fetch();
        check(server.Hits == 1 && Path.GetFileName(path) == "SavePop _ 测试.mp4" &&
            File.ReadAllBytes(path).SequenceEqual(video), "Douyin saves playback MP4 unchanged without share watermark");
        async Task<bool> Refused()
        {
            try { await Fetch(); return false; }
            catch (DownloadException) { return true; }
        }
        server.Duration = 50000;
        check(await Refused() && server.Hits == 2, "Douyin rejects a truncated clip");
        server.Redirect = "https://www.iesdouyin.com/aweme/v1/playwm/";
        check(await Refused(), "Douyin refuses watermarked export redirect");
        server.Redirect = "https://douyinvod.com.invalid/video";
        check(await Refused() && server.Hits == 2 && Directory.GetFiles(output).Length == 1,
            "Douyin rejects foreign redirect without publishing anything");
    }
}
