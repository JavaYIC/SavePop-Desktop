using System.IO.Pipes;
using System.Text.Json;
using SavePop.Protocol;

namespace SavePop.Core;

public sealed class PipeServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource stop = new();
    private readonly Task server;

    public PipeServer(DownloadQueue queue) : this(queue, BridgeFrames.PipeName) { }

    public PipeServer(DownloadQueue queue, string pipeName) : this(queue, pipeName, null) { }

    public PipeServer(DownloadQueue queue, string pipeName,
        Func<PostAddress, PostHint[], CancellationToken, Task<BridgeReply>>? showPicker)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        server = ServeAsync(queue, pipeName, showPicker);
    }

    private async Task ServeAsync(DownloadQueue queue, string pipeName,
        Func<PostAddress, PostHint[], CancellationToken, Task<BridgeReply>>? showPicker)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
                    1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                BridgeReply result;
                try
                {
                    var bytes = await BridgeFrames.ReadAsync(pipe, requestTimeout.Token).ConfigureAwait(false);
                    if (bytes is null)
                        continue;
                    var request = JsonSerializer.Deserialize<BridgeRequest>(bytes, Json);
                    result = request switch
                    {
                        { TransferId: { } id } when FileCaptureRules.ValidRequest(request) => request.Action switch
                        {
                            "file" or "file-restore" => await queue.EnqueueFileAsync(id, request.Url!, request.File!,
                                requestTimeout.Token, request.CanRenew, restore: request.Action == "file-restore").ConfigureAwait(false),
                            "file-renew" => queue.RenewFile(id, request.Url, request.File),
                            "file-status" => queue.FileStatus(id),
                            _ => queue.Cancel(id, fileOnly: true)
                        },
                        { TransferId: not null } or { File: not null } or { CanRenew: true } => new(false, "文件接管请求无效。"),
                        { Sound: not null, Action: not "tiktok-sound" } => new(false, "配乐信息与操作不匹配。"),
                        { Action: "ping" } => new(true),
                        { Action: "select", Format: null, Media: null or { Length: <= PostAddress.Limit } } when
                            showPicker is not null && PostAddress.Parse(request.Url) is { } post =>
                            await showPicker(post, request.Media ?? [], requestTimeout.Token).ConfigureAwait(false),
                        { Action: "download", Url: { } url, Format: null, Media: null } =>
                            await queue.EnqueueAsync(new(url, request.Title), requestTimeout.Token).ConfigureAwait(false),
                        { Action: "download", Url: { } url, Format: BridgeFrames.VideoOnly, Media: null } =>
                            await queue.EnqueueAsync(new(url, request.Title) { VideoOnly = true }, requestTimeout.Token).ConfigureAwait(false),
                        { Action: "tiktok-sound", Url: { } url, Format: null, Media: null } =>
                            await queue.EnqueueAsync(new(url, AudioFormat: AudioFormats.Original)
                            { TikTokSound = true, SoundHint = request.Sound },
                                requestTimeout.Token).ConfigureAwait(false),
                        { Action: "audio", Url: { } url, Format: { } format, Media: null } when AudioFormats.IsSupported(format) =>
                            await queue.EnqueueAsync(new(url, request.Title, format), requestTimeout.Token).ConfigureAwait(false),
                        _ => new(false, "下载请求格式不正确。")
                    };
                }
                catch (InvalidDataException)
                {
                    result = new(false, "下载请求的数据大小不正确。");
                }
                catch (JsonException)
                {
                    result = new(false, "无法读取下载请求。");
                }

                await BridgeFrames.WriteAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(result, Json),
                    requestTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException)
            {
                // A browser tab can disappear before the response is written.
                if (stop.IsCancellationRequested) break;
                await Task.Delay(30).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                // A previous connection may still own the last server instance.
                if (stop.IsCancellationRequested) break;
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        try { await server.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
