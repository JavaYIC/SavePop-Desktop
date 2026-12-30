using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using SavePop.Core;
using SavePop.Protocol;

namespace SavePop.Host;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string AppPath = Path.Combine(AppContext.BaseDirectory, "SavePop.exe");

    private static async Task<int> Main(string[] args)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Reply reply;
        try
        {
            // Keep one native connection open while Edge is holding a paused file.
            // Media commands retain their existing one-message lifetime.
            bool first = true;
            while (true)
            {
                byte[]? data = await BridgeFrames.ReadAsync(input);
                if (data is null) return 0;
                if (first && args.FirstOrDefault() == EdgeVideoPipe.Extension &&
                    JsonSerializer.Deserialize<BridgeRequest>(data, Json)?.Action == "youtube-edge")
                    return await EdgeVideoRelay.RunAsync(input, output);
                first = false;
                reply = await HandleAsync(data);
                if (reply.FileState is not ("running" or "renew" or "restore")) break;
                await BridgeFrames.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(reply, Json));
            }
        }
        catch (JsonException)
        {
            reply = new Reply(false, "下载请求的格式有误。");
        }
        catch (InvalidDataException)
        {
            reply = new Reply(false, "下载请求的数据大小不正确。");
        }
        catch (OperationCanceledException)
        {
            reply = new Reply(false, "SavePop 响应超时，请打开桌面端后重试。");
        }
        catch (TimeoutException)
        {
            reply = new Reply(false, "无法连接 SavePop，请打开桌面端后重试。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            reply = new Reply(false, "连接 SavePop 失败，请打开桌面端后重试。");
        }

        try
        {
            await BridgeFrames.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(reply, Json));
            return 0;
        }
        catch (IOException)
        {
            return 1;
        }
    }

    private static async Task<Reply> HandleAsync(byte[] data)
    {
        var request = JsonSerializer.Deserialize<BridgeRequest>(data, Json);
        if (request?.Action == "file-rules")
        {
            var directory = SavePopStorage.DataDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            return new Reply(true, FileRules: File.Exists(AppPath) ? FileCaptureRules.Read(directory) : new(false));
        }
        if (request is { TransferId: not null } or { File: not null } or { CanRenew: true })
        {
            if (!FileCaptureRules.ValidRequest(request)) return new Reply(false, "文件接管请求无效。", FileState: "declined");
            return await ForwardAsync(data, start: request.Action == "file", fileAdmission: request.Action == "file");
        }
        if (request?.Action == "ping")
        {
            if (!File.Exists(AppPath)) return new Reply(false, "找不到 SavePop 桌面端，请检查安装目录。");
            if (BridgeFrames.ReadSource(request.Url) is not { } origin)
            {
                var version = typeof(Program).Assembly.GetName().Version!;
                return new Reply(true, DesktopVersion: version.ToString(version.Build > 0 ? 3 : 2));
            }
            // A popup may query available actions without starting the app or migrating a profile.
            string workspace = SavePopStorage.DataDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            var formats = DownloadPlugins.ReadAudioFormats(workspace, origin);
            return new Reply(true, AudioFormats: formats, TikTokSound: formats.Contains(AudioFormats.Original) &&
                origin.IdnHost is "www.tiktok.com" or "m.tiktok.com" or "tiktok.com",
                BiliVideoOnly: origin.IsDefaultPort && origin.IdnHost is "www.bilibili.com" or "bilibili.com" or "m.bilibili.com");
        }

        if (request is not ({ Action: "download", Format: null, Media: null } or { Action: "audio", Media: null }
                or { Action: "download", Format: BridgeFrames.VideoOnly, Media: null }
                or { Action: "tiktok-sound", Format: null, Media: null }
                or { Action: "select", Format: null, Media: null or { Length: <= PostAddress.Limit } }) ||
            request.Sound is not null && request.Action != "tiktok-sound" ||
            request.Format == BridgeFrames.VideoOnly && DownloadQueue.BilibiliVideoOnlyUrl(request.Url) is null ||
            request.Action == "tiktok-sound" && PostAddress.Parse(request.Url) is not { SupportsTikTokSound: true } ||
            request.Action == "select" && PostAddress.Parse(request.Url) is null ||
            request.Action == "audio" && !AudioFormats.IsSupported(request.Format) ||
            BridgeFrames.ReadSource(request.Url) is null)
        {
            return new Reply(false, "请选择有效的 HTTP 或 HTTPS 视频地址。");
        }

        return await ForwardAsync(data, start: true);
    }

    private static async Task<Reply> ForwardAsync(byte[] data, bool start, bool fileAdmission = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(start ? 12 : 3));
        NamedPipeClientStream connection;
        try
        {
            connection = await ConnectAsync(timeout.Token, start);
        }
        catch (Exception ex) when (fileAdmission && ex is IOException or UnauthorizedAccessException or
            Win32Exception or TimeoutException or OperationCanceledException)
        {
            // Nothing was sent. After the first write only a status query can
            // resolve a lost acknowledgement without risking a duplicate.
            return new Reply(false, "无法连接 SavePop，文件交还 Edge。", FileState: "declined");
        }
        await using var pipe = connection;
        // Both ends deserialize the same contract. Encoding again can expand query
        // separators into JSON escapes and push a valid request past the frame limit.
        await BridgeFrames.WriteAsync(pipe, data, timeout.Token);
        byte[]? response = await BridgeFrames.ReadAsync(pipe, timeout.Token);
        return response is not null && JsonSerializer.Deserialize<Reply>(response, Json) is { } reply
            ? reply
            : new Reply(false, "SavePop 未确认收到任务，请查看桌面下载列表。");
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken cancellationToken, bool start)
    {
        var pipe = new NamedPipeClientStream(
            ".", BridgeFrames.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try
            {
                await pipe.ConnectAsync(start ? 300 : 1500, cancellationToken);
            }
            catch (TimeoutException) when (start)
            {
                if (!File.Exists(AppPath))
                {
                    throw new FileNotFoundException("The desktop app is missing.");
                }

                using var app = Process.Start(new ProcessStartInfo
                {
                    FileName = AppPath,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true
                });
                await pipe.ConnectAsync(8_000, cancellationToken);
            }

            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private sealed record Reply(bool Ok, string? Error = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AudioFormats = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TikTokSound = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool BiliVideoOnly = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DesktopVersion = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileCaptureRules? FileRules = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileState = null);
}
