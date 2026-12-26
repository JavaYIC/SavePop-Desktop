using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string origin = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
        int rangeCount = 0;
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
            foreach (var (path, entry) in new[] {
                ("/whole", file with { Bytes = bytes.Length + 1 }), ("/login", file with { Bytes = 0 }),
                ("/redirect", file), ("/fake", file with { Name = "broken.exe", Bytes = 0 }) })
            {
                try { await Get(path, entry); throw new InvalidOperationException("unexpected success " + path); }
                catch (DownloadException) { check(true, "browser transfer rejected " + path); }
            }
            check(!leaked && !File.Exists(Path.Combine(output, "broken.exe")), "no cookies, referrer or invalid executable");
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
                    "/login" => "<html>sign in</html>"u8.ToArray(),
                    "/fake" => "MZ but this is not a PE image"u8.ToArray(),
                    _ => bytes
                };
                string headers = "200 OK\r\nSet-Cookie: ignored=1\r\n";
                int from = 0, to = body.Length - 1;
                if (range is not null && path == "/range")
                {
                    from = int.Parse(range.Split('-')[0]);
                    to = int.Parse(range.Split('-')[1]);
                    if (to != 0) rangeCount++;
                    headers = $"206 Partial Content\r\nETag: \"v1\"\r\nContent-Range: bytes {from}-{to}/{body.Length}\r\n";
                }
                if (path == "/redirect") headers = "302 Found\r\nLocation: /whole\r\n";
                int length = to - from + 1;
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {headers}Connection: close\r\nContent-Length: {length}\r\n\r\n"), stop.Token);
                    await stream.WriteAsync(body.AsMemory(from, length), stop.Token);
                }
                catch (IOException) when (path is "/redirect" or "/whole") { }
            }
        }
    }
}
