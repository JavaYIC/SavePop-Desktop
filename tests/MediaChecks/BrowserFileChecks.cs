using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

internal static class BrowserFileChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var output = Path.Combine(root, "browser-files");
        Directory.CreateDirectory(output);
        var rules = FileCaptureRules.Parse(true, ".ZIP、.EXE,7z zip", "Example.Com,example.com", out _)!;
        var file = new BrowserFile("资料.ZIP", 0, "cdn.example.com");
        check(rules.Extensions == "zip exe 7z" && rules.Sites == "example.com" && rules.Accepts(file) &&
            !rules.Accepts(file with { Site = "notexample.com" }) && !rules.Accepts(file with { Name = "a.pdf" }) &&
            !new FileCaptureRules(false).Accepts(file) && !new FileCaptureRules(true, "").Accepts(file),
            "file capture normalizes suffixes and checks exact host boundaries, disabled and empty selections");
        check(FileCaptureRules.Parse(true, "*", "", out _) is null &&
            FileCaptureRules.Parse(true, "mp4", "https://example.com/path", out _) is null &&
            new[] { "COM1.txt", "C:\\file.exe", "foo:bar.exe", "..\\hi.zip", "../hi.zip", "NUL.abc.exe",
                "abc\u202Ecod.exe", " .test.exe", "a.txt.", ".exe" }.All(name => !FileCaptureRules.ValidFile(file with { Name = name })),
            "rejects invalid filters, paths, reserved names, hidden extensions and bidi overrides");
        var settings = Path.Combine(output, "settings.json");
        check(FileCaptureRules.Read(output) == new FileCaptureRules(), "older settings have default file filters");
        File.WriteAllText(settings, """{"fileCapture":{"enabled":true,"extensions":"exe","sites":""}}""");
        check(!FileCaptureRules.Read(output).Accepts(file), "native host uses only the desktop's selected extensions");
        File.WriteAllText(settings, "{");
        check(!FileCaptureRules.Read(output).Enabled, "damaged file policy leaves downloads in Edge");
        File.Delete(settings);

        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        using (var stream = zip.CreateEntry("hello.bin", CompressionLevel.NoCompression).Open())
            stream.Write(new byte[2 * 1024 * 1024]);
        var bytes = archive.ToArray();
        file = file with { Bytes = bytes.Length };
        var preferences = new DownloadPreferences(output);
        var installer = new BrowserFile("MarvelousDesigner_Personal_2026_2_171_Installer.exe", 2084323792,
            "installer.marvelousdesigner.com");
        var numbered = installer with { Name = installer.Name.Replace(".exe", " (1).exe") };
        var firstUrl = new Uri("https://installer.marvelousdesigner.com/windows/setup?first");
        var nextUrl = new Uri("https://installer.marvelousdesigner.com/windows/setup?second");
        string originalKey = BrowserFileDownloader.TransferKey(firstUrl, installer);
        check(originalKey == BrowserFileDownloader.TransferKey(nextUrl, numbered) &&
            originalKey != BrowserFileDownloader.TransferKey(nextUrl, numbered with { Bytes = 2 }) &&
            originalKey != BrowserFileDownloader.TransferKey(nextUrl, numbered with { Site = "other.example" }) &&
            originalKey != BrowserFileDownloader.TransferKey(new Uri(firstUrl, "/other?second"), numbered) &&
            originalKey != BrowserFileDownloader.TransferKey(new Uri(firstUrl, "/windows/setup"), installer) &&
            BrowserFileDownloader.TransferKey(new Uri("https://example.org/download?one"), file) !=
                BrowserFileDownloader.TransferKey(new Uri("https://example.org/download?two"), file),
            "only matching versioned installer tickets collapse across queries and Edge suffixes");
        // Include the eight-second manual renewal hint in addition to the network checks.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string origin = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
        int rangeCount = 0;
        const int prefix = 64 * 1024;
        var piece = bytes[..(3 * prefix)];
        await Task.WhenAll(new[] { "resume", "expired", "changed", "cancel", "limited" }.Select(mode =>
            CheckOutage(output, piece, mode, check)));
        const int block = 4 * 1024 * 1024;
        const int span = 2 * block + 4096;
        byte[] large = new byte[span * 8];
        bytes.CopyTo(large, 0);
        large[block] = 0x7a;
        large[2 * block] = 0x8c;
        large[^1] = 0xff;
        var starts = new List<int>();
        int otherRanges = 0;
        int fullRestarts = 0, resumedAt = -1, renewed = 0;
        bool leaked = false;
        var serving = ServeAsync();
        Task<string> Get(string path, BrowserFile entry) =>
            BrowserFileDownloader.DownloadAsync(new(origin + path), Guid.NewGuid(), preferences, entry, _ => { }, stop.Token);
        try
        {
            string existing = Path.Combine(output, file.Name);
            File.WriteAllText(existing, "original");
            string result = await Get("/range?test=ephemeral", file);
            check(rangeCount >= 2 && File.ReadAllBytes(result).SequenceEqual(bytes) &&
                File.ReadAllText(existing) == "original" && Path.GetFileName(result) == "资料 (2).ZIP",
                "Edge files use validated parallel ranges and preserve existing files");
            if (OperatingSystem.IsWindows())
                check(File.ReadAllText(result + ":Zone.Identifier").Trim() == "[ZoneTransfer]\r\nZoneId=3",
                    "download retains Windows Internet zone without recording a URL");
            check(File.ReadAllBytes(await Get("/whole", file with { Bytes = 0 })).SequenceEqual(bytes),
                "non-range server with known response size delivers complete bytes");
            string repeated = await Get("/multi-cut", file with { Name = "multi.zip", Bytes = large.Length });
            using (var actual = File.OpenRead(repeated))
                check(starts.SequenceEqual([0, block, block, block * 2]) && otherRanges == 7 &&
                    System.Security.Cryptography.SHA256.HashData(actual)
                    .SequenceEqual(System.Security.Cryptography.SHA256.HashData(large)),
                    "two cuts and a transient 502 resume at exact offsets without restarting the seven healthy ranges");
            foreach (var (path, entry) in new[] {
                ("/whole", file with { Bytes = bytes.Length + 1 }), ("/login", file with { Bytes = 0 }),
                ("/redirect", file), ("/fake", file with { Name = "broken.exe", Bytes = 0 }) })
            {
                try { await Get(path, entry); throw new InvalidOperationException("unexpected success " + path); }
                catch (DownloadException) { check(true, "browser transfer rejected " + path); }
            }
            check(!leaked && !File.Exists(Path.Combine(output, "broken.exe")), "no cookies, referrer or invalid executable");
            var temporary = new Uri(origin + "/renew?old");
            var small = file with { Name = "fresh.zip", Bytes = piece.Length };
            var jobId = Guid.NewGuid();
            Uri Next(string query) => new(origin + "/renew?" + query);
            check(!BrowserFileDownloader.SameResource(temporary, temporary) &&
                !BrowserFileDownloader.SameResource(temporary, new Uri(origin + "/other?fresh")) &&
                !BrowserFileDownloader.SameResource(temporary, new Uri("https://other.example/renew?fresh")),
                "new download tickets must change the query only, never the server or the resource");
            string refreshed = await BrowserFileDownloader.DownloadAsync(temporary, jobId, preferences, small, _ => { },
                stop.Token, (expired, _) =>
                {
                    renewed++;
                    check(expired == temporary, "the original expiring link is only provided to the in-memory callback");
                    return Task.FromResult<Uri?>(Next("fresh"));
                });
            check(renewed == 1 && fullRestarts == 0 && resumedAt == prefix &&
                File.ReadAllBytes(refreshed).SequenceEqual(piece),
                "403 after a cut connection preserves the journal and only missing bytes resume with a matching ETag");
            foreach (string query in new[] { "different", "ignored", "denied" })
            {
                var rejected = Guid.NewGuid();
                int requests = 0;
                try
                {
                    await BrowserFileDownloader.DownloadAsync(temporary, rejected, preferences, small, _ => { }, stop.Token,
                        (_, _) => { requests++; return Task.FromResult<Uri?>(Next(query)); });
                    throw new InvalidOperationException("invalid renewal succeeded: " + query);
                }
                catch (DownloadException)
                {
                    var directory = SavePopStorage.ExistingDirectWork(preferences, rejected);
                    check(requests == 1 && directory is not null && Mp4ResumeCheckpoint.SavedBytes(directory) == prefix &&
                        fullRestarts == 0, "a changed or unavailable renewal cannot consume the checkpoint or loop: " + query);
                }
            }
            await CheckBridge(output, origin, file, bytes, check, stop.Token);
            await CheckCrashRecovery(output, temporary, small, piece, check, stop.Token);
            var interrupted = Guid.NewGuid();
            string afterRestart = Path.Combine(output, "reopen");
            await using (var first = new DownloadQueue(afterRestart, afterRestart, afterRestart))
            {
                check((await first.EnqueueFileAsync(interrupted, temporary.AbsoluteUri, small, stop.Token)).Ok,
                    "a normal browser job starts before the page closes");
                while (first.FileStatus(interrupted).FileState == "running") await Task.Delay(20, stop.Token);
                check(first.FileStatus(interrupted).FileState == "failed", "the interrupted job has no live page to refresh it");
            }
            await using (var second = new DownloadQueue(afterRestart, afterRestart, afterRestart))
            {
                var prior = second.Snapshot().Single();
                string cache = SavePopStorage.ExistingDirectWork(prior.Preferences!, interrupted)!;
                string sentinel = Path.Combine(cache, "keep.txt");
                File.WriteAllText(sentinel, "unrelated");
                resumedAt = -1;
                var subsequent = Guid.NewGuid();
                check((await second.EnqueueFileAsync(subsequent, Next("fresh").AbsoluteUri, small, stop.Token)).Ok,
                    "the user can reselect the same file with a fresh URL after restarting SavePop");
                while (second.FileStatus(subsequent).FileState == "running") await Task.Delay(20, stop.Token);
                var completed = second.Snapshot().Single(row => row.Id == subsequent);
                check(resumedAt == prefix && completed.FilePath is not null && File.ReadAllBytes(completed.FilePath).SequenceEqual(piece)
                    && File.ReadAllText(sentinel) == "unrelated" && Mp4ResumeCheckpoint.SavedBytes(cache) == 0,
                    "a new job inherits verified bytes only, preserving the original history and unrelated files");
            }
        }
        finally
        {
            stop.Cancel();
            try { await serving; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await server.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                string request = (await reader.ReadLineAsync(stop.Token))!;
                string path = request.Split(' ')[1].Split('?')[0];
                string? range = null;
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Range: bytes=")) range = header[13..];
                    if (header.StartsWith("Cookie:") || header.StartsWith("Referer:")) leaked = true;
                }
                var body = path switch
                {
                    "/renew" => piece,
                    "/multi-cut" => large,
                    "/login" => "<html>sign in</html>"u8.ToArray(),
                    "/fake" => "MZ but this is not a PE image"u8.ToArray(),
                    _ => bytes
                };
                string headers = "200 OK\r\nSet-Cookie: ignored=1\r\n";
                int from = 0, to = body.Length - 1;
                bool cut = false;
                if (path == "/renew" && range is null) fullRestarts++;
                if (range is not null && path is "/range" or "/renew" or "/multi-cut")
                {
                    from = int.Parse(range.Split('-')[0]);
                    to = int.Parse(range.Split('-')[1]);
                    if (to != 0) rangeCount++;
                    headers = $"206 Partial Content\r\nETag: \"v1\"\r\nContent-Range: bytes {from}-{to}/{body.Length}\r\n";
                    if (path == "/multi-cut" && to == span - 1)
                    {
                        starts.Add(from);
                        cut = from < 2 * block;
                        if (starts.Count == 2)
                        {
                            headers = "502 Bad Gateway\r\n";
                            cut = false;
                            to = from - 1;
                        }
                    }
                    else if (path == "/multi-cut" && to > 0) otherRanges++;
                    if (path == "/renew")
                    {
                        string query = request.Split(' ')[1].Split('?')[1];
                        if (query == "different") headers = headers.Replace("\"v1\"", "\"v2\"");
                        if (query == "ignored") { headers = "200 OK\r\n"; to = body.Length - 1; }
                        if (to > 0 && query == "fresh") resumedAt = from;
                        if (to > 0 && query == "old" && from == 0) cut = true;
                        else if (to > 0 && query is "old" or "denied")
                        {
                            headers = "403 Forbidden\r\n";
                            to = from - 1;
                        }
                    }
                }
                if (path == "/redirect") headers = "302 Found\r\nLocation: /whole\r\n";
                int length = to - from + 1;
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {headers}Connection: close\r\nContent-Length: {length}\r\n\r\n"), stop.Token);
                    int sent = !cut ? length : path == "/multi-cut" ? block : prefix;
                    await stream.WriteAsync(body.AsMemory(from, sent), stop.Token);
                }
                catch (IOException) when (path is "/redirect" or "/whole" or "/renew") { }
            }
        }
    }

    private static async Task CheckCrashRecovery(string root, Uri link, BrowserFile file, byte[] bytes,
        Action<bool, string> check, CancellationToken token)
    {
        var directory = Path.Combine(root, "crash-recovery");
        string history = Path.Combine(directory, "downloads.json");
        Guid id = Guid.NewGuid();
        string pending;
        await using (var first = new DownloadQueue(directory, directory, directory))
        {
            check((await first.EnqueueFileAsync(id, link.AbsoluteUri, file, token, canRenew: true)).Ok,
                "crash fixture admitted");
            while (first.FileStatus(id).FileState == "running") await Task.Delay(20, token);
            pending = File.ReadAllText(history);
            check(first.FileStatus(id).FileState == "renew" && !pending.Contains("?old") &&
                pending.Contains("handoffProof"), "the persisted admission contains a proof but no signed URL");
        }
        var web = JsonSerializerOptions.Web;
        var captured = JsonSerializer.Deserialize<DownloadState[]>(pending, web)!.Single();
        File.WriteAllText(history, JsonSerializer.Serialize(new[] { captured with { Status = DownloadStatus.Canceling } }, web));
        await using (var canceled = new DownloadQueue(directory, directory, directory))
        {
            check(canceled.FileStatus(id).FileState == "canceled" && canceled.Snapshot().Single().HandoffProof is null &&
                (await canceled.EnqueueFileAsync(id, link.AbsoluteUri, file, token, true, true)).FileState == "canceled",
                "an exit during cancellation cannot restart a browser download even with a valid checkpoint");
        }

        // Emulate an abrupt exit by retaining the admission but not the graceful shutdown record.
        File.WriteAllText(history, pending);
        await using var reopened = new DownloadQueue(directory, directory, directory);
        string journal = Path.Combine(SavePopStorage.ExistingDirectWork(captured.Preferences!, id)!, ".savepop-resume.json");
        byte[] checkpoint = File.ReadAllBytes(journal);
        File.WriteAllText(journal, "{");
        check(reopened.FileStatus(id).FileState == "failed" &&
            (await reopened.EnqueueFileAsync(id, link.AbsoluteUri, file, token, true, true)).FileState == "declined",
            "a damaged checkpoint does not authorize recovery or trigger another transfer");
        File.WriteAllBytes(journal, checkpoint);
        check(reopened.FileStatus(id).FileState == "restore" &&
            (await reopened.EnqueueFileAsync(id, new Uri(link, "?other").AbsoluteUri, file, token, true, true)).FileState == "declined" &&
            (await reopened.EnqueueFileAsync(id, link.AbsoluteUri, file with { Name = "wrong.zip" }, token, true, true)).FileState == "declined" &&
            (await reopened.EnqueueFileAsync(Guid.NewGuid(), link.AbsoluteUri, file, token, true, true)).FileState == "missing",
            "recovery rejects different URLs, filenames and transfer IDs without starting a new task");
        check((await reopened.EnqueueFileAsync(id, link.AbsoluteUri, file, token, canRenew: true, restore: true)).Ok,
            "authorized Edge recovery readmits the same transfer");
        while (reopened.FileStatus(id).FileState == "running") await Task.Delay(20, token);
        check(reopened.FileStatus(id).FileState == "renew" &&
            reopened.RenewFile(id, new Uri(link, "?fresh").AbsoluteUri, file).Ok,
            "an expired link after a restart renews against the saved checkpoint");
        while (reopened.FileStatus(id).FileState is "running" or "renew") await Task.Delay(20, token);
        var row = reopened.Snapshot().Single();
        check(row.Id == id && row.Status == DownloadStatus.Completed && row.HandoffProof is null &&
            File.ReadAllBytes(row.FilePath!).SequenceEqual(bytes) && !File.ReadAllText(history).Contains("/renew?") &&
            (await reopened.EnqueueFileAsync(id, link.AbsoluteUri, file, token, true, true)).FileState == "completed",
            "replayed recovery after publication reports the original result, with no new row or download");
    }

    private static async Task CheckOutage(string output, byte[] bytes, string mode, Action<bool, string> check)
    {
        const int prefix = 65536;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        using var job = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/file?original");
        var file = new BrowserFile(mode + ".zip", bytes.Length, "example.org");
        var id = Guid.NewGuid();
        var preferences = new DownloadPreferences(output);
        int probes = 0, ranges = 0, renewals = 0, waits = 0;
        bool correct = true;
        var serving = Serve();
        string? path = null;
        try
        {
            path = await BrowserFileDownloader.DownloadAsync(url, id, preferences, file, progress =>
            {
                if (progress.Detail?.Contains("自动重连") != true) return;
                waits++;
                correct &= progress.Percent is > 33.3 and < 33.4;
                if (mode == "cancel") job.Cancel();
            }, job.Token, (old, _) =>
            {
                renewals++;
                return Task.FromResult<Uri?>(new Uri(old, "?fresh"));
            });
        }
        catch (OperationCanceledException) when (mode == "cancel" && !stop.IsCancellationRequested) { }
        catch (DownloadException ex) when (mode == "changed" || mode == "limited" && ex.RetryLater) { }
        finally
        {
            await stop.CancelAsync();
            try { await serving; } catch (OperationCanceledException) { }
        }
        if (mode is "resume" or "expired")
            check(correct && waits == 1 && renewals == (mode == "expired" ? 1 : 0) && path is not null &&
                File.ReadAllBytes(path).SequenceEqual(bytes) && probes == 2 + renewals && ranges == 4,
                "network outage resumes only missing bytes on the original job: " + mode);
        else
            check(correct && path is null && waits == (mode == "limited" ? 0 : 1) && renewals == 0 &&
                !File.Exists(Path.Combine(output, file.Name)) &&
                Mp4ResumeCheckpoint.SavedBytes(SavePopStorage.ExistingDirectWork(preferences, id)!) == prefix,
                "no publishing, unsafe resume, or lost checkpoint on " + mode);

        async Task Serve()
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var request = await reader.ReadLineAsync(stop.Token);
                string? range = null;
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } line)
                    if (line.StartsWith("Range: bytes=")) range = line[13..];
                if (range is null) throw new InvalidOperationException("unexpected full transfer");
                bool probe = range == "0-0";
                if (probe) probes++; else ranges++;
                int from = int.Parse(range.Split('-')[0]);
                int to = int.Parse(range.Split('-')[1]);
                correct &= probe || from == (ranges == 1 ? 0 : prefix);
                if (mode == "limited" && ranges == 2 || mode == "expired" && probe && probes == 2)
                {
                    string status = mode == "limited" ? "429 Too Many Requests" : "403 Forbidden";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
                    continue;
                }
                if (mode == "expired" && probes >= 3) correct &= request!.Contains("?fresh");
                string etag = mode == "changed" && probes > 1 ? "changed" : "original";
                int length = to - from + 1;
                var headers = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{to}/{bytes.Length}\r\n" +
                    $"Content-Length: {length}\r\nETag: \"{etag}\"\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), stop.Token);
                int count = probe || ranges >= 4 ? length : ranges == 1 ? prefix : 0;
                if (count > 0) await stream.WriteAsync(bytes.AsMemory(from, count), stop.Token);
            }
        }
    }

    private static async Task CheckBridge(string output, string origin, BrowserFile file, byte[] expected,
        Action<bool, string> check, CancellationToken token)
    {
        var pipeName = "SavePop.Test." + Guid.NewGuid().ToString("N");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        async Task<BridgeReply> Send(BridgeRequest command)
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000, token);
            await BridgeFrames.WriteAsync(client, JsonSerializer.SerializeToUtf8Bytes(command, json), token);
            return JsonSerializer.Deserialize<BridgeReply>(await BridgeFrames.ReadAsync(client, token)
                ?? throw new EndOfStreamException(), json)!;
        }

        Guid id = Guid.NewGuid();
        var request = new BridgeRequest("file", origin + "/range?test=ephemeral", null) { File = file, TransferId = id };
        var status = new BridgeRequest("file-status", null, null) { TransferId = id };
        var folder = Path.Combine(output, "bridge");
        var settings = Path.Combine(folder, "settings.json");
        await using (var queue = new DownloadQueue(folder, folder, Path.Combine(folder, "missing-tools")))
        await using (var server = new PipeServer(queue, pipeName))
        {
            File.WriteAllText(settings, """{"fileCapture":{"enabled":true,"extensions":"pdf","sites":""}}""");
            check((await Send(request)) is { Ok: false, FileState: "declined" } && queue.Snapshot().Count == 0,
                "desktop explicitly declines a stale extension's unselected file before admission");
            File.WriteAllText(settings, """{"fileCapture":{"enabled":true,"extensions":"zip","sites":"example.com"}}""");
            check(!(await Send(request with { File = file with { Site = "wrong.com" } })).Ok &&
                !(await Send(request with { File = file with { Name = "../bad.zip" } })).Ok &&
                !(await Send(request with { Action = "download" })).Ok &&
                !(await Send(status with { Url = origin })).Ok && (await Send(status)).FileState == "missing",
                "bridge rejects a disallowed website, unsafe name or mixed file and video commands");
            check((await Send(request)) is { Ok: true, FileState: "running" } && !(await Send(request)).Ok,
                "file bridge admits one durable transfer without media tools");
            BridgeReply reply;
            do
            {
                await Task.Delay(20, token);
                reply = await Send(status);
            } while (reply.FileState == "running");
            var row = queue.Snapshot().Single();
            check(reply.FileState == "completed" && row.File == file && row.FilePath is { } path &&
                File.ReadAllBytes(path).SequenceEqual(expected) && row.RetryUrl is null &&
                !File.ReadAllText(Path.Combine(folder, "downloads.json")).Contains("ephemeral"),
                "file status confirms publication; signed parameters never enter history");
            async Task CheckLateDuplicate(BridgeRequest original, string outcome)
            {
                var secondId = Guid.NewGuid();
                var second = original with { TransferId = secondId };
                check((await Send(second)) is { Ok: true, FileState: "duplicate" } &&
                    (await Send(status with { TransferId = secondId })).FileState == "canceled" &&
                    queue.Snapshot().All(item => item.Id != secondId),
                    "a second Edge ID just after " + outcome + " does not enqueue or restart the file");
            }
            await CheckLateDuplicate(request, "completion");
            foreach (bool cancel in new[] { false, true })
            {
                Guid freshId = Guid.NewGuid();
                var first = request with
                {
                    Url = origin + "/renew?old",
                    TransferId = freshId,
                    CanRenew = true,
                    File = file with { Bytes = 3 * 64 * 1024 }
                };
                var tick = status with { TransferId = freshId };
                var next = first with { Action = "file-renew", CanRenew = false, Url = origin + "/renew?fresh" };
                check(!(await Send(next)).Ok && (await Send(first)).Ok, "only an active waiting file accepts renewal");
                do
                {
                    await Task.Delay(20, token);
                    reply = await Send(tick);
                } while (reply.FileState == "running");
                check(reply.FileState == "renew" && !(await Send(next with { Url = first.Url })).Ok &&
                    !(await Send(next with { File = file })).Ok &&
                    !(await Send(next with { Url = origin + "/different?fresh" })).Ok,
                    "waiting bridge refuses reused, substituted, and cross-resource download tickets");
                var waiting = queue.Snapshot().Single(x => x.Id == freshId);
                var extra = Guid.NewGuid();
                check((await Send(first with { TransferId = extra })) is { Ok: true, FileState: "duplicate" } &&
                    (await Send(status with { TransferId = extra })).FileState == "canceled" &&
                    (await Send(tick)).FileState == "renew" && queue.Snapshot().All(row => row.Id != extra),
                    "overlapping Edge clicks acknowledge only one writer, including a lost duplicate reply");
                check(waiting.Status == DownloadStatus.Preparing && waiting.Percent is > 33.3 and < 33.4 &&
                    waiting.Detail == "正在通过 Edge 更新下载链接", "renewal starts with progress and no manual prompt");
                if (cancel) await Send(tick with { Action = "file-abort" });
                else
                {
                    while (queue.Snapshot().Single(x => x.Id == freshId).Detail == waiting.Detail)
                        await Task.Delay(50, token);
                    var prompted = queue.Snapshot().Single(x => x.Id == freshId);
                    check(prompted.Detail == "请回原页再点同一下载按钮" && prompted.Percent == waiting.Percent &&
                        (await Send(tick)).FileState == "renew", "a slow page prompts for a click without losing progress or the renewal");
                    check((await Send(next)).Ok && !(await Send(next)).Ok, "replacement is single-use");
                }
                do
                {
                    await Task.Delay(20, token);
                    reply = await Send(tick);
                } while (reply.FileState is "running" or "renew");
                var updated = queue.Snapshot().Single(x => x.Id == freshId);
                check(cancel ? reply.FileState == "canceled" : reply.FileState == "completed" &&
                    updated.FilePath is not null && File.ReadAllBytes(updated.FilePath).SequenceEqual(expected[..(3 * 64 * 1024)]) &&
                    !File.ReadAllText(Path.Combine(folder, "downloads.json")).Contains("/renew?"),
                    "renewal stays in the same queue row and honors cancellation: " + cancel);
                if (cancel) await CheckLateDuplicate(first, "cancellation");
                check((await queue.RemoveAsync(freshId)).Ok, "renewal job cleaned up");
            }
            // The renewal prompt above already took eight seconds, beyond the short deduplication window.
            var later = Guid.NewGuid();
            check((await Send(request with { TransferId = later })) is { Ok: true, FileState: "running" } &&
                (await queue.RemoveAsync(later, cancelActive: true, cancellationToken: token)).Ok,
                "a later deliberate download is allowed after the window expires");
        }
        await using var restored = new DownloadQueue(folder, folder, folder);
        var saved = restored.Snapshot().Single();
        check(restored.HistoryWarning is null && saved.FilePath is not null && saved.File == file &&
            restored.FileStatus(id).FileState == "completed", "ordinary files survive a restart without video classification");
        string target = saved.FilePath!;
        File.Move(target, target + ".moved");
        check(restored.FileStatus(id).FileState == "failed" && (await restored.RemoveAsync(id)).Ok &&
            restored.FileStatus(id).FileState == "canceled" && File.Exists(target + ".moved"),
            "missing output allows fallback; deliberate deletion suppresses fallback and keeps the file");
    }
}
