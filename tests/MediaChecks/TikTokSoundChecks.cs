using System.Net;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

internal static class TikTokSoundChecks
{
    private const string Post = "https://www.tiktok.com/@artist/video/12345";
    private const string Media = "https://v16m.tiktokcdn.com/sound";
    private const string Share = "https://vm.tiktok.com/test1";

    private static string Page(string url, string postId = "12345", int status = 0)
    {
        var item = new
        {
            id = postId,
            video = new { duration = 1, playAddr = "https://v16m.tiktokcdn.com/video" },
            music = new { id = "67890", title = "Light/Day", authorName = "Artist", duration = 4, playUrl = url }
        };
        var detail = new { statusCode = status, itemInfo = new { itemStruct = item } };
        var scope = new Dictionary<string, object> { ["webapp.video-detail"] = detail };
        var json = JsonSerializer.Serialize(new { __DEFAULT_SCOPE__ = scope });
        return $"<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">{json}</script>";
    }

    private sealed class Server(byte[] audio) : HttpMessageHandler
    {
        public byte[] Sound = audio;
        public int Pages, Unexpected;
        public bool Removed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            string url = request.RequestUri!.AbsoluteUri;
            if (url == Share)
            {
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri(Post);
            }
            else if (url == Post)
            {
                Pages++;
                response.Content = new StringContent(Page($"{Media}?generation={Pages}", status: Removed ? 10204 : 0));
            }
            else if (url == $"{Media}?generation={Pages}")
                response.Content = new ByteArrayContent(Sound);
            else
            {
                Unexpected++;
                response.StatusCode = HttpStatusCode.NotFound;
            }
            return Task.FromResult(response);
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] shortAudio, byte[] video, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        var post = PostAddress.Parse(Post)!;
        bool Refused(string html)
        {
            try { PostParser.ReadTikTokSound(post, html); return false; }
            catch (DownloadException) { return true; }
        }
        check(Refused(Page(Media, "54321")) && Refused(Page("")) &&
            Refused(Page("https://v16m.tiktokcdn.com.invalid/track")) && Refused(Page("http://v16m.tiktokcdn.com/track")),
            "TikTok sound requires the exact post and a trusted independent HTTPS asset");

        var create = VideoDownloader.CreateToolStartInfo(ffmpeg, root,
            ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=duration=4", "-c:a", "aac", "track.m4a"]);
        check(await VideoDownloader.RunToolAsync(create, _ => { }, _ => { }, token) == 0, "created longer TikTok music fixture");
        var track = File.ReadAllBytes(Path.Combine(root, "track.m4a"));
        var server = new Server(track);
        using var client = new HttpClient(server);
        string data = Path.Combine(root, "tt-data"), output = Path.Combine(root, "tt-files");
        DownloadQueue Open() => new(data, output, Path.GetDirectoryName(ffmpeg)!, new PostNetwork(client));
        DownloadRequest Sound(string url) => new(url, AudioFormat: AudioFormats.Original) { TikTokSound = true };
        async Task<DownloadState> Wait(DownloadQueue queue, Guid id)
        {
            while (true)
            {
                var row = queue.Snapshot().Single(r => r.Id == id);
                if (row.Status is DownloadStatus.Failed or DownloadStatus.Completed or DownloadStatus.Canceled) return row;
                await Task.Delay(20, token);
            }
        }
        async Task<DownloadState> Add(DownloadQueue queue, string url)
        {
            var prior = queue.Snapshot().Select(row => row.Id).ToHashSet();
            if (!(await queue.EnqueueAsync(Sound(url), token)).Ok) throw new InvalidOperationException("Cannot queue sound");
            return await Wait(queue, queue.Snapshot().Single(r => !prior.Contains(r.Id)).Id);
        }

        Guid retry;
        await using (var queue = Open())
        {
            check(!(await queue.EnqueueAsync(Sound("https://example.org/video.mp4"), token)).Ok &&
                !(await queue.EnqueueAsync(new(Post) { TikTokSound = true }, token)).Ok,
                "sound mode rejects non-TikTok and MP4 requests");
            var song = await Add(queue, Post + "?ref=share");
            check(song.RetryUrl == Post && song.Title.Contains("0:04") && song.FilePath is not null &&
                Path.GetFileName(song.FilePath) == "Light_Day - Artist.m4a" && File.ReadAllBytes(song.FilePath).SequenceEqual(track),
                "independent sound is byte-exact, longer than video, with safe name and duration");
            server.Sound = shortAudio;
            var shortResult = await Add(queue, Share);
            retry = shortResult.Id;
            check(shortResult.Status == DownloadStatus.Failed && shortResult.Detail!.Contains("时长不符"),
                "short audio cannot pass as the entire TikTok sound");
            server.Sound = video;
            check((await Add(queue, Post)).Status == DownloadStatus.Failed, "a returned video cannot be saved as sound");
            server.Removed = true;
            check((await Add(queue, Post)).Detail!.Contains("原帖不存在") && Directory.GetFiles(output).Length == 1,
                "unavailable TikTok posts fail explicitly without publishing partial files");
        }
        check(!File.ReadAllText(Path.Combine(data, "downloads.json")).Contains("generation="), "no transient sound URL persisted");
        await using var restored = Open();
        var failed = restored.Snapshot().Single(row => row.Id == retry);
        check(failed.CanRetry && failed.Preferences?.TikTokSound == true && restored.HistoryWarning is null,
            "restart retains the dedicated TikTok action");
        server.Removed = false;
        server.Sound = track;
        check((await restored.RetryAsync(retry, token)).Ok && (await Wait(restored, retry)).Status == DownloadStatus.Completed &&
            server.Unexpected == 0 && server.Pages == 5 && Directory.GetFiles(output).Length == 2,
            "retry resolves a shared post again without requesting video or overwriting existing music");
        server.Removed = true;
        var hint = new TikTokSoundHint("12345", "67890", Media + "?generation=5", 4, "From Edge", "Artist");
        foreach (var invalid in new[] { hint with { PostId = "12346" }, hint with { MusicId = "" },
            hint with { Duration = 0 }, hint with { PlayUrl = "https://v16m.tiktokcdn.com.invalid/a" } })
            check(!(await restored.EnqueueAsync(Sound(Post) with { SoundHint = invalid }, token)).Ok,
                "reject an untrusted or mismatched Edge sound before scheduling");
        var previous = restored.Snapshot().Select(row => row.Id).ToHashSet();
        check((await restored.EnqueueAsync(Sound(Post) with { SoundHint = hint }, token)).Ok, "Edge sound accepted");
        var edge = await Wait(restored, restored.Snapshot().Single(r => !previous.Contains(r.Id)).Id);
        check(edge.Status == DownloadStatus.Completed && edge.RetryUrl == Post && edge.FilePath is not null &&
            File.ReadAllBytes(edge.FilePath).SequenceEqual(track) && server.Pages == 5 && server.Unexpected == 0,
            "Edge downloads the entire linked audio without a second request to a blocked post");
        check(!File.ReadAllText(Path.Combine(data, "downloads.json")).Contains("generation="),
            "Edge sound hints never enter history");
        restored.Plugins.SetEnabled(DownloadPlugin.AudioId, false);
        check(!(await restored.EnqueueAsync(Sound(Post), token)).Ok, "sound respects disabled audio action");
    }
}
