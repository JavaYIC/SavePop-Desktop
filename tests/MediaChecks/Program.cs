using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

// Offline. Run from the repo with dotnet run --project tests/MediaChecks -- .local/app/tools/ffmpeg.exe
var ffmpeg = args.Length == 1 ? Path.GetFullPath(args[0]) : "ffmpeg";
var sandbox = Directory.CreateTempSubdirectory("SavePop-media-");
try
{
    YouTubeChecks.Run(sandbox.FullName, Check);
    await YouTubeChecks.CheckStartsAsync(Check);
    PluginRules.Run(sandbox.FullName, Check);
    await ResumeRemovalChecks.Run(sandbox.FullName, Check);
    await BrowserFileChecks.Run(sandbox.FullName, Check);
    var setup = new ProcessStartInfo(ffmpeg)
    {
        WorkingDirectory = sandbox.FullName,
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList =
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=2",
            "-f", "lavfi", "-i", "sine=duration=0.2",
            "-map", "0:v", "-c:v", "mpeg4", "-q:v", "2", "video.mp4",
            "-map", "1:a", "-c:a", "aac", "audio.mp4"
        }
    };
    using var process = Process.Start(setup) ?? throw new Exception("Could not start FFmpeg.");
    await process.WaitForExitAsync();
    Check(process.ExitCode == 0, "FFmpeg generated the two local fixtures");
    await EdgePlaybackChecks.RunAsync(sandbox.FullName, ffmpeg, Check);
    var video = File.ReadAllBytes(Path.Combine(sandbox.FullName, "video.mp4"));
    var audio = File.ReadAllBytes(Path.Combine(sandbox.FullName, "audio.mp4"));
    var withSound = await AudioChecks.Run(sandbox.FullName, ffmpeg, Check);
    await PostChecks.Run(sandbox.FullName, ffmpeg, video, Check);
    await RedditChecks.Run(sandbox.FullName, ffmpeg, video, audio, Check);
    await TikTokSoundChecks.Run(sandbox.FullName, ffmpeg, audio, withSound, Check);
    await DouyinChecks.Run(sandbox.FullName, ffmpeg, withSound, Check);
    await KuaishouChecks.Run(sandbox.FullName, ffmpeg, video, Check);
    await ZhihuChecks.Run(sandbox.FullName, ffmpeg, video, Check);
    Check(video.Length >= 512 * 1024, "video is large enough for parallel ranges");
    var files = sandbox.CreateSubdirectory("files").FullName;
    string existing = Path.Combine(files, "video.mp4");
    File.WriteAllText(existing, "keep this");

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    string origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    int cutAt = 64 * 1024;
    bool interrupted = false, resumed = false, restarted = false;
    int limitedRequests = 0;
    var server = ServeAsync(timeout.Token);
    try
    {
        await using var queue = new DownloadQueue(sandbox.FullName, files, sandbox.FullName);
        var result = await DownloadAsync("/video.mp4");
        Check(result.Status == DownloadStatus.Completed && result.FilePath is not null
            && File.ReadAllBytes(result.FilePath).SequenceEqual(video), "repaired MP4 is byte-for-byte identical");
        Check(interrupted && resumed && !restarted, "interrupted range resumed at its exact offset without a full GET");
        Check(File.ReadAllText(existing) == "keep this", "destination collision preserved the existing file");
        foreach (var path in new[] { "/audio.mp4", "/truncated.mp4", "/partial.mp4", "/limited.mp4" })
        {
            var invalid = await DownloadAsync(path);
            Check(invalid is { Status: DownloadStatus.Failed, FilePath: null }
                && !File.Exists(Path.Combine(files, path[1..])), "rejected " + path);
        }
        Check(limitedRequests == 2, "server rate limit stopped both segment retries and full GET fallback");
        await AudioChecks.CheckBridge(sandbox.FullName, ffmpeg, origin + "/sound.mp4", timeout.Token, Check);

        var organizer = queue.Plugins.Snapshot().Single(p => p.Plugin.Id == DownloadPlugin.OrganizerId).Plugin.Id;
        queue.Plugins.SetEnabled(organizer, true);
        var routed = await DownloadAsync("/organized.mp4");
        Check(routed.Status == DownloadStatus.Completed && routed.FilePath is { } output &&
            Path.GetDirectoryName(output) == Path.Combine(files, "127.0.0.1") &&
            File.ReadAllBytes(output).SequenceEqual(video), "organizer routes a real MP4 without changing bytes");

        var pluginFile = Path.Combine(sandbox.FullName, "local.savepop.json");
        File.WriteAllText(pluginFile, """
            {"schemaVersion":1,"id":"test.bridge","name":"测试","version":"1.0","hosts":["127.0.0.1"],"folder":"测试视频"}
            """);
        queue.Plugins.SetEnabled(queue.Plugins.Import(pluginFile).Id, true);
        var pipeName = "savepop-plugins-" + Guid.NewGuid().ToString("N");
        await using (var pipeServer = new PipeServer(queue, pipeName))
        await using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(timeout.Token);
            var message = JsonSerializer.SerializeToUtf8Bytes(new { action = "download", url = origin + "/bridge.mp4" });
            await BridgeFrames.WriteAsync(client, message, timeout.Token);
            using var response = JsonDocument.Parse(await BridgeFrames.ReadAsync(client, timeout.Token)
                ?? throw new EndOfStreamException());
            Check(response.RootElement.GetProperty("ok").GetBoolean(), "browser bridge accepts a plugin-routed job");
            var fromBridge = await WaitForDownload("/bridge.mp4");
            Check(fromBridge.Status == DownloadStatus.Completed && fromBridge.FilePath is { } bridged &&
                Path.GetDirectoryName(bridged) == Path.Combine(files, "测试视频") &&
                File.ReadAllBytes(bridged).SequenceEqual(video), "custom plugin routes bridged MP4 with identical bytes");
        }

        async Task<DownloadState> DownloadAsync(string path)
        {
            var reply = await queue.EnqueueAsync(new(origin + path), timeout.Token);
            if (!reply.Ok)
                throw new InvalidOperationException(reply.Error);
            return await WaitForDownload(path);
        }

        async Task<DownloadState> WaitForDownload(string path)
        {
            while (true)
            {
                if (server.IsCompleted)
                    await server;
                var row = queue.Snapshot().Single(item => item.Url == origin + path);
                if (row.Status is DownloadStatus.Failed or DownloadStatus.Completed)
                    return row;
                await Task.Delay(15, timeout.Token);
            }
        }
    }
    finally
    {
        await timeout.CancelAsync();
        try { await server; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }

    async Task ServeAsync(CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            string path = (await reader.ReadLineAsync(token))!.Split(' ')[1];
            string? range = null;
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                    range = line["Range: bytes=".Length..];

            // Declare a final media box larger than the available payload.
            byte[] payload = path switch
            {
                "/video.mp4" or "/partial.mp4" or "/organized.mp4" or "/bridge.mp4" => video,
                "/audio.mp4" or "/limited.mp4" => audio,
                "/sound.mp4" => withSound,
                "/truncated.mp4" => [.. video, 0, 0, 0, 20, .. "mdat"u8.ToArray(), 1],
                _ => throw new InvalidOperationException("Unexpected request")
            };
            int start = 0, count = payload.Length;
            string status = "200 OK", extra = "";
            if (path == "/limited.mp4")
            {
                limitedRequests++;
                if (range == "0-0")
                {
                    count = 1;
                    status = "206 Partial Content";
                    extra = $"Content-Range: bytes 0-0/{payload.Length}\r\n";
                }
                else
                {
                    count = 0;
                    status = "429 Too Many Requests";
                    extra = "Retry-After: 60\r\n";
                }
            }
            else if (path == "/partial.mp4")
            {
                extra = $"Content-Range: bytes 0-{payload.Length - 1}/{payload.Length + 1}\r\n";
            }
            else if (path == "/video.mp4" && range is not null)
            {
                var limits = range.Split('-');
                start = int.Parse(limits[0]);
                int end = int.Parse(limits[1]);
                count = end - start + 1;
                status = "206 Partial Content";
                extra = $"Content-Range: bytes {start}-{end}/{payload.Length}\r\n";
                resumed |= start == cutAt;
                restarted |= interrupted && start == 0;
            }
            else if (path == "/video.mp4")
            {
                restarted = true;
            }

            string headers = $"HTTP/1.1 {status}\r\n{extra}Content-Length: {count}\r\n" +
                "Content-Type: video/mp4\r\nETag: \"media-test\"\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
            if (!interrupted && path == "/video.mp4" && start == 0 && count > cutAt)
            {
                interrupted = true;
                count = cutAt;
            }
            await stream.WriteAsync(payload.AsMemory(start, count), token);
        }
    }
}
finally
{
    sandbox.Delete(recursive: true);
}

static void Check(bool ok, string name)
{
    if (!ok)
        throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
