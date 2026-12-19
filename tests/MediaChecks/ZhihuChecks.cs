using System.Net;
using System.Text.Json;
using SavePop.Core;

internal static class ZhihuChecks
{
    private const string Id = "2088240063423460530";
    private const string Pin = "https://www.zhihu.com/pin/" + Id;
    private const string Answer = "https://www.zhihu.com/question/123/answer/456";
    private const string Article = "https://zhuanlan.zhihu.com/p/456";
    private const string One = "1692486339616940033";
    private const string Two = "1692683371455717376";
    private const string Cdn = "https://vdn3.vzuu.com/";

    private static object Variant(int width, int height, double rate, string address, int size = 0) =>
        new { width, height, bitrate = rate, format = "mp4", play_url = address, size, duration = 2.0 };
    private static string PinJson(object[] playlist, string id = Id, bool deleted = false) =>
        JsonSerializer.Serialize(new
        {
            id,
            type = "pin",
            is_deleted = deleted,
            view_permission = "all",
            content = new object[]
            {
                new { type = "text", content = "<p>测试 / 片段</p>" },
                new { type = "video", status = "success", video_id = One, playlist }
            }
        });

    private static string Markup(string type, string question = "123")
    {
        static string Embed(string id) => $"<a class='video-box' data-lens-id='{id}' data-name='示例 &amp; 视频'></a>";
        var main = new
        {
            type,
            question_token = question,
            title = "文档标题",
            content = $"<p>https://www.zhihu.com/video/1234567890</p>{Embed(One)}{Embed(One)}{Embed(Two)}",
            next_answer = new { content = Embed("111111111111") }
        };
        return "window.g_initialProps = " + JsonSerializer.Serialize(new { renderHtml = main }) + ";";
    }

    private sealed class Server(byte[] bytes) : HttpMessageHandler
    {
        public int SecondRequests;
        public bool WrongLength;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            var uri = request.RequestUri!;
            object Track(string name) => Variant(640, 360, 500, Cdn + name + ".mp4", bytes.Length + (WrongLength ? 1 : 0));
            switch (uri.AbsoluteUri)
            {
                case "https://www.zhihu.com/api/v4/pins/" + Id:
                    response.Content = new StringContent(PinJson([Track(One)]));
                    break;
                case "https://www.zhihu.com/tardis/zm/ans/456":
                    response.Content = new StringContent(Markup("ans"));
                    break;
                case "https://www.zhihu.com/tardis/zm/art/456":
                    response.Content = new StringContent(Markup("art"));
                    break;
                case "https://lens.zhihu.com/api/v4/videos/" + One:
                case "https://lens.zhihu.com/api/v4/videos/" + Two:
                    if (uri.Segments[^1] == Two) SecondRequests++;
                    var manifest = new { playlist = new { HD = Track(uri.Segments[^1]) } };
                    response.Content = new StringContent(JsonSerializer.Serialize(manifest));
                    break;
                case Cdn + One + ".mp4":
                case Cdn + Two + ".mp4":
                    response.Content = new ByteArrayContent(bytes);
                    break;
                default: throw new InvalidOperationException("Unexpected Zhihu URL");
            }
            return Task.FromResult(response);
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] video, Action<bool, string> check)
    {
        var pin = PostAddress.Parse(Pin + "?scene=share")!;
        var answer = PostAddress.Parse(Answer)!;
        var article = PostAddress.Parse(Article)!;
        check(pin.Url.AbsoluteUri == Pin && answer.Id == "456" && article.Id == "456" &&
            PostAddress.Parse("https://www.zhihu.com/tardis/zm/art/456")?.Url == article.Url,
            "Zhihu canonical pin, answer and article URLs");
        check(new[] { Pin + "/x", Pin.Replace("zhihu.com", "zhihu.com.invalid"),
            "https://www.zhihu.com/question/123", "https://www.zhihu.com/zvideo/123456789",
            "https://www.zhihu.com/pin/a" }.All(s => PostAddress.Parse(s) is null),
            "Zhihu does not claim the feed, standalone videos or lookalike hosts");
        check(!pin.AllowPage(new Uri("https://lens.zhihu.com/api/v4/users/1234567890")) &&
            pin.Asset("https://vzuu.com.invalid/file.mp4") is null && pin.Asset("http://vdn.vzuu.com/file.mp4") is null,
            "Zhihu refuses unrelated APIs and foreign assets");
        var target = new PostBuilder(pin);
        object[] files = [Variant(476, 848, 703, Cdn + "ld.mp4"), Variant(720, 1280, 456.5, Cdn + "low.mp4"),
            Variant(720, 1280, 1066, Cdn + "best.mp4"), Variant(1080, 1920, 1200, "https://invalid.example/file.mp4")];
        PostParser.ReadZhihuPin(target, PinJson(files, Id + "1"));
        PostParser.ReadZhihuPin(target, PinJson(files, deleted: true));
        check(target.Items.Count == 0, "Zhihu rejects unrelated and deleted pins");
        PostParser.ReadZhihuPin(target, PinJson(files));
        check(target.Items.Single().Pick(720).Url.AbsolutePath == "/best.mp4" &&
            target.Items.Single().Pick(480).Url.AbsolutePath == "/ld.mp4",
            "Zhihu sorts portrait playback by real pixels then bitrate within cap");
        var embeds = PostParser.ZhihuEmbeds(answer, Markup("ans"));
        check(embeds.Count == 2 && embeds[1].Id == Two && embeds[1].Title == "示例 & 视频" &&
            PostParser.ZhihuEmbeds(answer, Markup("ans", "222")).Count == 0 &&
            PostParser.ZhihuEmbeds(article, Markup("ans")).Count == 0,
            "Zhihu embeds preserve body order, deduplicate and exclude links and related answers");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new Server(video);
        using var client = new HttpClient(server);
        var network = new PostNetwork(client);
        var output = Directory.CreateDirectory(Path.Combine(root, "zhihu")).FullName;
        var downloader = new VideoDownloader(Path.GetDirectoryName(ffmpeg)!, network);
        Task<string> Fetch(string url, PostMedia? selected = null) => downloader.DownloadAsync(new Uri(url), Guid.NewGuid(),
            new(output), _ => { }, _ => { }, stop.Token, selectedMedia: selected);
        var saved = await Fetch(Pin);
        check(Path.GetFileName(saved) == "测试 _ 片段.mp4" && File.ReadAllBytes(saved).SequenceEqual(video),
            "Zhihu pin preserves original video and sanitizes title");
        check(Path.GetFileName(await Fetch(Answer)).StartsWith("01", StringComparison.Ordinal) && server.SecondRequests == 0,
            "Zhihu direct download reads only the first embedded stream");
        var picker = new PostReader(downloader, network);
        var catalog = await picker.InspectAsync(article, null, stop.Token);
        var selected = catalog.Items[1];
        var refreshed = await picker.ResolveAsync(article.Url, selected.Selection, stop.Token);
        check(catalog.Items.Count == 2 && refreshed.Number == 2 && refreshed.Pick(null).Url.AbsolutePath == "/" + Two + ".mp4" &&
            Path.GetFileName(await Fetch(Article, refreshed)).StartsWith("02", StringComparison.Ordinal),
            "Zhihu selected article video keeps its identity on refresh");
        server.WrongLength = true;
        try { await Fetch(Pin); check(false, "Zhihu must reject mismatched file sizes"); }
        catch (DownloadException) { check(Directory.GetFiles(output).Length == 3, "Zhihu size mismatch publishes no file"); }
    }
}
