using System.IO.Pipes;
using System.Text.Json;
using SavePop.Protocol;

namespace SavePop.Host;

// Only the opted-in extension opens this port. No polling of YouTube and no
// desktop launch while idle. A disconnected browser ends the helper process.
internal static class EdgeVideoRelay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<int> RunAsync(Stream input, Stream output)
    {
        await using var pipe = new NamedPipeServerStream(EdgeVideoPipe.Name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await BridgeFrames.WriteAsync(output, """{"ready":true}"""u8.ToArray());
        // Native messaging stdin can be a synchronous Windows pipe.
        Task<byte[]?> ReadBrowser() => Task.Run(async () => await BridgeFrames.ReadAsync(input));
        var incoming = ReadBrowser();
        while (true)
        {
            var connected = pipe.WaitForConnectionAsync();
            if (await Task.WhenAny(connected, incoming) == incoming) return 0;
            await connected;
            bool pending = false;
            try
            {
                if (!EdgeVideoPipe.IsPartner(pipe)) continue;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(32));
                var request = await BridgeFrames.ReadAsync(pipe, timeout.Token);
                if (request is null) continue;
                // Release the native executable and its DLLs for an in-place update.
                if (request.AsSpan().SequenceEqual("pause"u8)) return 0;
                var task = JsonSerializer.Deserialize<EdgeVideoQuery>(request, Json);
                if (task is not { IsValid: true }) continue;
                pending = true;
                await BridgeFrames.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(task, Json), timeout.Token);
                var response = await incoming.WaitAsync(timeout.Token);
                if (response is null) return 0;
                pending = false;
                incoming = ReadBrowser();
                await BridgeFrames.WriteAsync(pipe, response, timeout.Token);
            }
            catch (Exception error) when (error is IOException or JsonException or OperationCanceledException
                or InvalidDataException)
            {
                // Never pair a late browser response with the next job.
                if (pending) return 0;
            }
            finally
            {
                if (pipe.IsConnected) pipe.Disconnect();
            }
        }
    }
}
