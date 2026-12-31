using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

internal static class EdgePlaybackChecks
{
    internal static async Task RunAsync(string sandbox, string ffmpeg, Action<bool, string> check)
    {
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        var command = VideoDownloader.CreateToolStartInfo(ffmpeg, sandbox,
            ["-nostdin", "-v", "error", "-i", "video.mp4", "-f", "lavfi", "-i", "sine=duration=2",
             "-map", "0:v", "-c:v", "copy", "-movflags", "frag_keyframe+empty_moov", "edge.mp4",
             "-map", "1:a", "-c:a", "libopus", "edge.webm"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var token = timeout.Token;
        check(await VideoDownloader.RunToolAsync(command, _ => { }, _ => { }, token) == 0,
            "created fragmented MP4 and WebM source buffers");
        var task = new EdgeVideoQuery("Tester_1234", false, 0, 7);
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = task.Id,
            key = task.Key,
            state = "player",
            title = "分段合并",
            width = 640,
            height = 360,
            fps = 24,
            seconds = 2
        });
        var bytes = File.ReadAllBytes(Path.Combine(sandbox, "edge.mp4"));
        var sound = File.ReadAllBytes(Path.Combine(sandbox, "edge.webm"));
        List<DownloadProgress> updates = [];
        async Task<EdgeYouTube.Media> Read(string mode)
        {
            var dir = Directory.CreateDirectory(Path.Combine(sandbox, "edge-" + mode)).FullName;
            using var input = new MemoryStream();
            var seq = 0;
            async Task Send(string kind, bool end, string? data = null)
            {
                var part = JsonSerializer.SerializeToUtf8Bytes(new { key = task.Key, seq = seq++, kind, end, data, seconds = 2 });
                await EdgeVideoPipe.WritePacketAsync(input, part, token);
            }
            if (mode == "protected") await Send("protected", true);
            if (mode == "closed") await Send("closed", true);
            if (mode is "stalled" or "quality" or "blocked") await Send(mode, true);
            if (mode == "missing") seq++;
            if (mode == "no-init") await Send("audio", false, "AAAA");
            await Send("progress", false);
            foreach (var piece in bytes.Chunk(100000)) await Send("video", false, Convert.ToBase64String(piece));
            await Send("progress", false);
            if (mode != "silent") await Send("audio", false, Convert.ToBase64String(sound));
            await Send("progress", false);
            await Send("done", true);
            input.Position = 0;
            var playback = new EdgePlayback(dir, ffmpeg, ffprobe, _ => { }, updates.Add);
            return await playback.ReceiveAsync(input, mode == "cap" ? task with { Height = 240 } : task, frame, token);
        }
        var result = await Read("ok");
        check(result.Height == 360 && result.Duration == 2 && File.Exists(result.PlayerFile),
            "reassembled clear video and audio pass full timeline and quality checks");
        check(updates.Count == 5 && updates.Take(3).All(step => step.Status == DownloadStatus.Preparing && step.Percent is null)
            && updates[3] is { Status: DownloadStatus.Downloading, Percent: 99 } && updates[4].Status == DownloadStatus.Merging,
            "Edge heartbeats and a single track never report an active download percentage");
        foreach (var mode in new[] { "missing", "no-init", "protected", "silent", "closed", "cap", "stalled", "quality", "blocked" })
        {
            bool failed = false;
            try { await Read(mode); }
            catch (DownloadException) { failed = true; }
            check(failed, $"Edge rejects an incomplete or unsuitable playback ({mode})");
        }
        using var tooBig = new MemoryStream();
        try
        {
            await EdgeVideoPipe.WritePacketAsync(tooBig, new byte[256 * 1024 + 1], token);
            throw new Exception("Oversized packet was accepted.");
        }
        catch (InvalidDataException) { check(tooBig.Length == 0, "oversized player packet rejected before write"); }
    }
}
