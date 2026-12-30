using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

internal static class EdgeYouTubeChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string id = "ABCDEFGHIJK";
        const string video = "https://rr1.example.googlevideo.com/videoplayback?itag=137";
        const string audio = "https://rr1.example.googlevideo.com/videoplayback?itag=140";
        var task = new EdgeVideoQuery(id, false, 1080, 31);
        var v = new { itag = 137, url = video, width = 1920, height = 1080, ext = "mp4", video = "avc1", audio = "none" };
        var a = new { itag = 140, url = audio, width = 0, height = 0, ext = "m4a", video = "none", audio = "mp4a.40.2" };
        byte[] Frame(string state = "signedIn", object[]? tracks = null) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                key = task.Key,
                id,
                state,
                title = "测试",
                seconds = 24,
                tracks = tracks ?? [v, a],
                arbitrary = "do-not-forward"
            });
        bool Rejected(EdgeVideoQuery input, byte[] frame, bool login = false)
        {
            try { EdgeYouTube.Parse(input, frame); }
            catch (DownloadException failure)
            {
                return failure.RequiresYouTubeSignIn == login &&
                    !failure.Message.Contains("googlevideo") && !failure.Message.Contains("do-not-forward");
            }
            return false;
        }
        check(DownloadQueue.YouTubeId(new("https://youtu.be/ABCDEFGHIJK")) == id &&
            DownloadQueue.YouTubeId(new("https://www.youtube.com/shorts/ABCDEFGHIJK")) == id &&
            DownloadQueue.YouTubeId(new("https://www.youtube.com/watch?v=ABCDEFGHIJK&v=another_123")) is null &&
            DownloadQueue.YouTubeId(new("https://www.youtube.com.invalid/watch?v=ABCDEFGHIJK")) is null &&
            DownloadQueue.YouTubeId(new("https://www.youtube.com:123/watch?v=ABCDEFGHIJK")) is null,
            "Edge accepts only unambiguous YouTube IDs");
        var media = EdgeYouTube.Parse(task, Frame())!;
        using var info = JsonDocument.Parse(media.Input);
        var json = info.RootElement;
        check(media is { Width: 1920, Height: 1080, Duration: 24 } && json.GetProperty("formats").GetArrayLength() == 2 &&
            json.GetProperty("formats")[1].GetProperty("ext").GetString() == "m4a" &&
            !json.GetRawText().Contains("do-not-forward") && !media.ToString().Contains("googlevideo"),
            "Edge sends two selected tracks to the downloader over stdin without arbitrary fields");
        check(EdgeYouTube.Parse(task with { Audio = true }, Frame(tracks: [a])) is { Width: 0 } &&
            EdgeYouTube.Parse(task, Frame(tracks: [v with { audio = "mp4a" }])) is { Width: 1920 },
            "Edge supports audio-only tasks and self-contained MP4");
        check(Rejected(task with { Id = "abcdefghijk" }, Frame()) &&
            Rejected(task with { Key = 32 }, Frame()) && Rejected(task with { Height = 720 }, Frame()) &&
            Rejected(task, Frame(tracks: [v])) && Rejected(task, Frame(tracks: [a, v])) &&
            Rejected(task, Frame(tracks: [v, a, a])) &&
            Rejected(task with { Audio = true }, Frame(tracks: [v])),
            "late answers, mismatched quality, absent sound and unexpected streams are rejected");
        foreach (string bad in new[] { "file:///bad", "https://localhost/videoplayback?x", "https://a.googlevideo.com.bad.test/videoplayback?x",
            "https://a.googlevideo.com:555/videoplayback?x", "https://a.googlevideo.com/other?x", video + "#hidden" })
            check(Rejected(task, Frame(tracks: [v with { url = bad }, a])), "foreign Edge media address rejected");
        check(Rejected(task, Frame("signedOut"), true) && Rejected(task, Frame("verify"), true) &&
            Rejected(task, Frame("limited")) && Rejected(task, Frame("restricted")) &&
            EdgeYouTube.Parse(task, Frame("unavailable")) is null,
            "Edge login, restriction and rate limits stop instead of generating another browser request");
    }
}
