using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

internal static class AudioChecks
{
    public static async Task<byte[]> Run(string root, string ffmpeg, Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        string profile = Directory.CreateDirectory(Path.Combine(root, "audio-profile")).FullName;
        string files = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
        string tools = Path.GetDirectoryName(ffmpeg) ?? root;
        async Task<string> Media(params string[] args)
        {
            string output = "";
            var info = VideoDownloader.CreateToolStartInfo(ffmpeg, root,
                ["-nostdin", "-hide_banner", "-v", "error", "-xerror", .. args]);
            if (await VideoDownloader.RunToolAsync(info, line => output = line, _ => { }, token) != 0)
                throw new InvalidOperationException("Audio test media could not be created or decoded");
            return output;
        }
        Task<string> Hash(string path) => Media("-i", path, "-map", "0:a:0", "-c:a", "copy", "-f", "hash", "-");
        string source = Path.Combine(root, "音轨 sample.mp4");
        string opus = Path.Combine(root, "source-opus.mp4");
        await Media("-i", "video.mp4", "-i", "audio.mp4", "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", source);
        await Media("-i", source, "-c:v", "copy", "-c:a", "libopus", "-ar", "48000", opus);
        byte[] initial = File.ReadAllBytes(source);
        var only = VideoDownloader.GetSelectionArguments(720, videoOnly: true);
        check(only[Array.IndexOf(only, "--format") + 1] == "bv[ext=mp4][acodec=none][height<=720]" &&
            only.Contains("res,fps,vbr,abr") && VideoDownloader.GetSelectionArguments(null).Contains("bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]"),
            "silent format excludes audio even on fallback, regular selector unchanged");
        string probe = Path.Combine(tools, "ffprobe.exe");
        string remux = await BilibiliDownloader.RemuxVideoOnlyAsync(source, new string('长', 150), 2, root, ffmpeg, probe, token);
        Task<string> VideoHash(string path) => Media("-i", path, "-map", "0:v:0", "-c:v", "copy", "-f", "hash", "-");
        check(remux.EndsWith("（仅视频）.mp4") && await VideoHash(source) == await VideoHash(remux),
            "silent remux strips audio, preserves encoded frames and keeps suffix on long names");
        try
        {
            await BilibiliDownloader.RemuxVideoOnlyAsync(source, "short", 30, root, ffmpeg, probe, token);
            check(false, "reject short video before publication");
        }
        catch (DownloadException error)
        {
            check(error.Message.Contains("不完整"), "short track rejected before publication");
        }
        string existing = Path.Combine(files, "音轨 sample.m4a");
        File.WriteAllText(existing, "keep");
        var now = DateTimeOffset.UtcNow;
        DownloadState Video(string path) => new(Guid.NewGuid(), "https://example.invalid/clip",
            Path.GetFileNameWithoutExtension(path), DownloadStatus.Completed, 100, null, path, now, now);
        var clip = Video(source);
        var opusClip = Video(opus);
        var silent = Video(Path.Combine(root, "video.mp4"));
        var missing = Video(Path.Combine(root, "missing.mp4"));
        File.WriteAllText(Path.Combine(profile, "downloads.json"), JsonSerializer.Serialize(new[] { clip, opusClip, silent, missing }));
        Guid retryId;
        await using (var queue = new DownloadQueue(profile, files, tools))
        {
            queue.UpdatePreferences(new(files, 720, 2));
            foreach (string fmt in new[] { "mp3", "m4a", "original" })
                check((await queue.ExtractAudioAsync(clip.Id, fmt, token)).Ok, "accepted local audio " + fmt);
            await WaitForIdle(queue, token);
            var completed = queue.Snapshot().Where(r => r.SourceVideoId == clip.Id).ToArray();
            check(completed.Length == 3 && completed.All(x => x.Status == DownloadStatus.Completed &&
                    x.Preferences!.MaximumVideoHeight is null && File.Exists(x.FilePath)) &&
                completed.Select(x => x.FilePath).Distinct().Count() == 3 && File.ReadAllText(existing) == "keep" &&
                SHA256.HashData(initial).SequenceEqual(SHA256.HashData(File.ReadAllBytes(source))),
                "parallel extractions leave the MP4 and colliding filenames untouched");
            string aacHash = await Hash(source);
            foreach (var file in completed)
            {
                await Media("-i", file.FilePath!, "-map", "0:a", "-f", "null", "-");
                if (file.Preferences!.AudioFormat == "mp3")
                    check(file.FilePath!.EndsWith(".mp3"), "MP3 decodes as a separate file");
                else
                    check(file.FilePath!.EndsWith(".m4a") && aacHash.StartsWith("SHA256=") &&
                        await Hash(file.FilePath) == aacHash, "AAC packets preserved for " + file.Preferences.AudioFormat);
            }
            check(!(await queue.ExtractAudioAsync(completed[0].Id, "mp3", token)).Ok &&
                !(await queue.ExtractAudioAsync(clip.Id, "unknown", token)).Ok, "reject recursive and arbitrary actions");
            await queue.ExtractAudioAsync(opusClip.Id, "original", token);
            await queue.ExtractAudioAsync(opusClip.Id, "m4a", token);
            await queue.ExtractAudioAsync(silent.Id, "mp3", token);
            await queue.ExtractAudioAsync(missing.Id, "mp3", token);
            await WaitForIdle(queue, token);
            var snapshot = queue.Snapshot();
            var original = snapshot.Single(r => r.SourceVideoId == opusClip.Id && r.Preferences?.AudioFormat == "original");
            var converted = snapshot.Single(r => r.SourceVideoId == opusClip.Id && r.Preferences?.AudioFormat == "m4a");
            check(original.FilePath?.EndsWith(".opus") == true && await Hash(opus) == await Hash(original.FilePath) &&
                converted.FilePath?.EndsWith(".m4a") == true, "original Opus preserves packets while M4A converts to AAC");
            await Media("-i", converted.FilePath!, "-map", "0:a", "-f", "null", "-");
            check(snapshot.Single(r => r.SourceVideoId == silent.Id) is
            { Status: DownloadStatus.Failed, FilePath: null, Detail: "这段视频没有音轨，无法提取音频。" } &&
                !File.Exists(Path.Combine(files, "video.mp3")), "silent video leaves no misleading output");
            var failed = snapshot.Single(r => r.SourceVideoId == missing.Id);
            check(failed is { CanRetry: true, FilePath: null, RetryUrl: null }, "missing local video never falls back to network");
            retryId = failed.Id;
            queue.Plugins.SetEnabled(DownloadPlugin.AudioId, false);
        }
        await using (var queue = new DownloadQueue(profile, files, tools))
        {
            check(queue.HistoryWarning is null && queue.Snapshot().Count(r => r.SourceVideoId is not null &&
                r.Status == DownloadStatus.Completed && File.Exists(r.FilePath)) == 5, "all audio formats restored alongside legacy MP4 history");
            File.Copy(source, missing.FilePath!);
            check(!(await queue.ExtractAudioAsync(clip.Id, "m4a", token)).Ok &&
                (await queue.RetryAsync(retryId, token)).Ok, "disabling affects new requests but preserves retry intent");
            await WaitForIdle(queue, token);
            var retry = queue.Snapshot().Single(r => r.Id == retryId);
            check(retry.Status == DownloadStatus.Completed && retry.FilePath!.EndsWith(".mp3") &&
                retry.SourceVideoId == missing.Id, "retry after restart reuses the local file and chosen format");
        }
        return initial;
    }

    public static async Task CheckBridge(string root, string ffmpeg, string url, CancellationToken token, Action<bool, string> check)
    {
        string path = Path.Combine(root, "bridge-audio");
        await using var queue = new DownloadQueue(path, Path.Combine(path, "output"), Path.GetDirectoryName(ffmpeg) ?? root);
        // Neither a plugin nor an attempt to persist a global format can change the default.
        queue.UpdatePreferences(new(Path.Combine(path, "output"), null, 2) { AudioFormat = "mp3" });
        string name = "savepop-audio-" + Guid.NewGuid().ToString("N");
        await using var pipe = new PipeServer(queue, name);
        async Task<bool> Send(string action, string? format)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(token);
            await BridgeFrames.WriteAsync(client, JsonSerializer.SerializeToUtf8Bytes(new { action, url, format }), token);
            var response = await BridgeFrames.ReadAsync(client, token);
            using var result = JsonDocument.Parse(response!);
            return result.RootElement.GetProperty("ok").GetBoolean();
        }
        check(await Send("download", null) && await Send("audio", "original"), "video and audio requests for one URL coexist");
        await WaitForIdle(queue, token);
        var rows = queue.Snapshot();
        check(rows.Count == 2 && rows.All(row => row.Status == DownloadStatus.Completed) &&
            rows.Single(row => row.Preferences?.AudioFormat is null).FilePath!.EndsWith(".mp4") &&
            rows.Single(row => row.Preferences?.AudioFormat == "original").FilePath!.EndsWith(".m4a"),
            "legacy bridge remains MP4 and explicit audio action returns M4A");
    }

    private static async Task WaitForIdle(DownloadQueue queue, CancellationToken token)
    {
        while (queue.Snapshot().Any(item => item.Status is not
            (DownloadStatus.Failed or DownloadStatus.Completed or DownloadStatus.Canceled)))
            await Task.Delay(15, token);
    }
}
