using System.Net;
using System.Text.Json;
using SavePop.Core;

internal static class RedditChecks
{
    private const string Video = "https://www.reddit.com/r/videos/comments/abc123/public_clip/";
    private const string Gif = "https://www.reddit.com/r/gifs/comments/xyz123/loop/";
    private const string Image = "https://i.redd.it/original.gif";
    private const string Dash = "https://v.redd.it/clip/DASHPlaylist.mpd";
    private const string Manifest = """
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static"><Period>
        <AdaptationSet>
          <Representation mimeType="video/mp4" height="360"><BaseURL>DASH_360.mp4</BaseURL></Representation>
          <Representation mimeType="video/mp4" height="2160"><BaseURL>https://outside.invalid/v.mp4</BaseURL></Representation>
          <Representation mimeType="video/mp4" height="2160"><BaseURL>/wrong/DASH_2160.mp4</BaseURL></Representation>
          <Representation mimeType="video/mp4" height="1080"><BaseURL>DASH_2_4_M</BaseURL></Representation>
        </AdaptationSet>
        <AdaptationSet mimeType="audio/mp4">
          <Representation bandwidth="128000"><BaseURL>audio</BaseURL></Representation>
        </AdaptationSet></Period></MPD>
        """;

    private static string Embed(string id, string link)
    {
        string data = JsonSerializer.Serialize(new { post = new { id = "t3_" + id, url = link } });
        return $"<shreddit-screenview-data data=\"{WebUtility.HtmlEncode(data)}\"></shreddit-screenview-data>";
    }

    private sealed class PublicMedia(byte[] video, byte[] audio, byte[] gif) : HttpMessageHandler
    {
        public bool Truncate { get; set; }
        public bool DenyAudio { get; set; }
        public bool Redirect { get; set; }
        public int Unexpected;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (request.Headers.Contains("Cookie") || request.Headers.Authorization is not null || url.Query.Length > 0)
                throw new InvalidOperationException("Unexpected credentials or query");
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (url.AbsoluteUri)
            {
                case "https://embed.reddit.com/r/videos/comments/abc123/public_clip/":
                    response.Content = new StringContent("<h1>Demo</h1>" + Embed("abc123", "https://v.redd.it/clip"));
                    break;
                case "https://embed.reddit.com/r/gifs/comments/xyz123/loop/":
                    response.Content = new StringContent("<h1>Loop</h1>" + Embed("xyz123", Image));
                    break;
                case Dash: response.Content = new StringContent(Manifest); break;
                case "https://v.redd.it/clip/DASH_2_4_M": response.Content = new ByteArrayContent(video); break;
                case "https://v.redd.it/clip/audio":
                    if (DenyAudio) response.StatusCode = HttpStatusCode.NotFound;
                    else response.Content = new ByteArrayContent(audio);
                    break;
                case Image:
                    if (Redirect)
                    {
                        response.StatusCode = HttpStatusCode.Found;
                        response.Headers.Location = new Uri("https://outside.invalid/fake.gif");
                    }
                    else response.Content = new ByteArrayContent(Truncate ? gif[..^1] : gif);
                    break;
                default:
                    Unexpected++;
                    response.StatusCode = HttpStatusCode.NotFound;
                    break;
            }
            return Task.FromResult(response);
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] video, byte[] audio, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        var post = PostAddress.Reddit(new Uri(Gif + "?src=share"));
        check(post is { Id: "xyz123", IsDirect: false } && post.Url.Query == "" && PostAddress.Parse(Gif) is null,
            "Reddit uses regular add, ignoring share parameters");
        check(new[] { "https://www.reddit.com/r/gifs/", Gif + "comment", "https://i.redd.it.invalid/a.gif",
            "https://user@i.redd.it/a.gif", "https://i.redd.it:8080/a.gif", "http://i.redd.it/a.gif" }
            .All(s => PostAddress.Reddit(new Uri(s)) is null), "Reddit only accepts individual public post paths and GIF hosts");
        string sample = Embed("unrelated", "https://i.redd.it/wrong.gif") + Embed("xyz123", Image);
        check(RedditDownloader.ReadMedia(sample, "xyz123")?.AbsoluteUri == Image &&
            RedditDownloader.ReadMedia(sample, "other") is null, "match the source post ID and ignore unrelated media");
        check(RedditDownloader.ReadMedia(Embed("xyz123", "https://preview.redd.it/a.gif"), "xyz123") is null &&
            RedditDownloader.ReadMedia(Embed("xyz123", "https://v.redd.it.invalid/clip"), "xyz123") is null,
            "never publish Reddit previews or untrusted origins");
        var tracks = RedditDownloader.ParseManifest(Manifest, new(Dash), null);
        check(tracks.Video.Height == 1080 && tracks.Audio?.Url.AbsolutePath == "/clip/audio" &&
            RedditDownloader.ParseManifest(Manifest, new(Dash), 720).Video.Height == 360,
            "same-asset DASH variants, old extensionless filenames, separate sound and quality limits");
        bool Refused(string xml)
        {
            try { RedditDownloader.ParseManifest(xml, new(Dash), null); return false; }
            catch (Exception ex) when (ex is DownloadException or System.Xml.XmlException) { return true; }
        }
        check(Refused(Manifest.Replace(">audio<", ">https://outside.invalid/file<")) &&
            Refused(Manifest.Replace("<Period>", "<Period><SegmentTemplate/>")) &&
            Refused(Manifest.Replace(@"<Representation bandwidth=""128000""><BaseURL>audio</BaseURL></Representation>", "")) &&
            Refused("<!DOCTYPE MPD>" + Manifest) && Refused(Manifest.Replace("static", "dynamic")),
            "reject foreign or missing audio, DTDs and unsupported live or segmented manifests");

        var create = VideoDownloader.CreateToolStartInfo(ffmpeg, root,
            ["-nostdin", "-v", "error", "-i", "video.mp4", "-vf", "scale=80:45", "-frames:v", "3", "loop.gif"]);
        check(await VideoDownloader.RunToolAsync(create, _ => { }, _ => { }, token) == 0, "created local GIF fixture");
        var gif = File.ReadAllBytes(Path.Combine(root, "loop.gif"));
        var handler = new PublicMedia(video, audio, gif);
        using var client = new HttpClient(handler);
        string data = Path.Combine(root, "reddit-data"), output = Path.Combine(root, "reddit-files");
        DownloadQueue Open() => new(data, output, Path.GetDirectoryName(ffmpeg)!, new PostNetwork(client));
        async Task<DownloadState> Add(DownloadQueue q, string url)
        {
            var prior = q.Snapshot().Select(row => row.Id).ToHashSet();
            if (!(await q.EnqueueAsync(new(url), token)).Ok) throw new InvalidOperationException("Unable to enqueue");
            while (true)
            {
                var row = q.Snapshot().Single(item => !prior.Contains(item.Id));
                if (row.Status is DownloadStatus.Failed or DownloadStatus.Completed or DownloadStatus.Canceled) return row;
                await Task.Delay(20, token);
            }
        }
        await using (var queue = Open())
        {
            var clip = await Add(queue, Video);
            check(clip.FilePath is not null && VideoDownloader.ContainsMp4Video(clip.FilePath, token),
                "pasting a Reddit post merges the published video and audio");
            var image = await Add(queue, Gif + "?src=share");
            check(image.FilePath is not null && File.ReadAllBytes(image.FilePath).SequenceEqual(gif) && image.RetryUrl == Gif,
                "pasted Reddit post saves exact GIF bytes and clean retry URL");
            var direct = await Add(queue, Image);
            check(direct.FilePath is not null && File.ReadAllBytes(direct.FilePath).SequenceEqual(gif),
                "direct Reddit GIF supported without transcoding");
            handler.Truncate = true;
            check((await Add(queue, Gif)).Status == DownloadStatus.Failed, "truncated GIF is not published");
            handler.Redirect = true;
            check((await Add(queue, Image)).Status == DownloadStatus.Failed && handler.Unexpected == 0,
                "Reddit asset redirects to other hosts rejected before sending");
            handler.DenyAudio = true;
            check((await Add(queue, Video)).Status == DownloadStatus.Failed && Directory.GetFiles(output).Length == 3,
                "missing promised audio fails without a silent or partial output");
        }
        await using var reload = Open();
        check(reload.HistoryWarning is null && reload.Snapshot().Count(r => File.Exists(r.FilePath)) == 3 &&
            reload.Snapshot().Count(r => r.Status == DownloadStatus.Failed && r.CanRetry) == 3,
            "Reddit MP4, GIF and retry state survive a queue restart");
    }
}
