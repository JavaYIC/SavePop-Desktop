using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SavePop.Core;
using SavePop.Protocol;

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

const string prefix = "https://example.invalid/movie.mp4?q=";
string longest = prefix.PadRight(BridgeFrames.MaxSourceLength, 'x');
Check(BridgeFrames.ReadSource(longest)?.AbsoluteUri == longest, "8192 character address");
Check(BridgeFrames.ReadSource(longest + "x") is null, "overlong address");
Check(BridgeFrames.ReadSource(prefix + "a&b#view")?.AbsoluteUri == prefix + "a&b", "fragment removed, query intact");
Check(new[] { null, "", "file:///movie.mp4", "https://user@example.invalid/", prefix + "\n" }
    .All(address => BridgeFrames.ReadSource(address) is null), "invalid address rejection");

using var stream = new MemoryStream();
var payload = Encoding.UTF8.GetBytes("视频");
await BridgeFrames.WriteAsync(stream, payload);
stream.Position = 0;
byte[]? decoded = await BridgeFrames.ReadAsync(stream);
Check(BinaryPrimitives.ReadInt32LittleEndian(stream.GetBuffer()) == payload.Length &&
    payload.SequenceEqual(decoded), "UTF-8 byte framing");
Check(await BridgeFrames.ReadAsync(stream) is null, "clean EOF");

var directory = Directory.CreateTempSubdirectory("savepop-bridge-checks-");
string pipeName = "savepop-check-" + Guid.NewGuid().ToString("N");
try
{
    await using var queue = new DownloadQueue(directory.FullName, directory.FullName, directory.FullName);
    int opened = 0;
    await using var server = new PipeServer(queue, pipeName, (post, hints, token) =>
    {
        opened++;
        return Task.FromResult(new BridgeReply(post.Site == PostSite.Instagram && post.Requested == 2 &&
            hints is [{ Type: "image" }]));
    });
    Check(await SendAsync("""{"action":"ping"}"""), "isolated pipe ping");
    Check(!await SendAsync(null), "invalid frame rejected");
    Check(await SendAsync("""{"action":"ping"}"""), "listener remains available");
    Check(!await SendAsync("{"), "invalid JSON rejected");
    Check(!await SendAsync("""{"action":"download","url":"file:///movie.mp4"}"""), "invalid download rejected");
    foreach (string bad in new[]
    {
        """{"action":"audio","url":"https://example.org/a.mp4"}""",
        """{"action":"audio","format":"--exec","url":"https://example.org/a.mp4"}""",
        """{"action":"download","format":"mp3","url":"https://example.org/a.mp4"}""",
        """{"action":"download","format":"video-only","url":"https://example.org/a.mp4"}""",
        """{"action":"audio","format":"video-only","url":"https://www.bilibili.com/video/BV1234567890"}""",
        """{"action":"download","format":"video-only","url":"https://www.bilibili.com/video/BV1234567890","media":[]}""",
        """{"action":"download","format":"video-only","url":"https://www.bilibili.com/video/BV1234567890?p=0"}""",
        """{"action":"audio","format":"original","url":"file:///local.mp4"}""",
        """{"action":"tiktok-sound","url":"https://example.org/video.mp4"}""",
        """{"action":"tiktok-sound","format":"original","url":"https://www.tiktok.com/@user/video/12345"}""",
        """{"action":"tiktok-sound","media":[],"url":"https://www.tiktok.com/@user/video/12345"}""",
        """{"action":"download","url":"https://www.tiktok.com/@user/video/12345","sound":{}}""",
        """{"action":"tiktok-sound","url":"https://www.tiktok.com/@user/video/12345","sound":{"postId":"12346","musicId":"778","duration":60,"playUrl":"https://v1.tiktokcdn.com/sound"}}"""
    })
        Check(!await SendAsync(bad), "invalid audio request rejected without creating a video job");
    Check(await SendAsync("""{"action":"select","url":"https://www.instagram.com/p/abc/?img_index=2","media":[{"url":"https://cdninstagram.com/image.jpg","type":"image"}]}"""),
        "selection opens the picker with the requested index");
    foreach (string bad in new[]
    {
        """{"action":"select","url":"https://instagram.com.attacker.invalid/p/abc/"}""",
        """{"action":"select","url":"file:///tmp/movie.mp4"}""",
        """{"action":"select","url":"https://x.com/person/status/123","format":"mp3"}""",
        """{"action":"download","url":"https://x.com/person/status/123","media":[]}""",
        """{"action":"audio","format":"mp3","url":"https://x.com/person/status/123","media":[]}"""
    }) Check(!await SendAsync(bad), "bad media request cannot change a video or audio job");
    Check(opened == 1 && queue.Snapshot().Count == 0, "picker never starts a download by itself");
    Check(await SendAsync("""{"action":"ping"}""") && queue.Snapshot().Count == 0,
        "listener healthy, queue unchanged");
}
finally
{
    directory.Delete();
}

async Task<bool> SendAsync(string? message)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await client.ConnectAsync(timeout.Token);
    if (message is null)
        await client.WriteAsync(new byte[sizeof(int)], timeout.Token);
    else
        await BridgeFrames.WriteAsync(client, Encoding.UTF8.GetBytes(message), timeout.Token);

    var response = await BridgeFrames.ReadAsync(client, timeout.Token);
    using var document = JsonDocument.Parse(response ?? throw new EndOfStreamException());
    return document.RootElement.GetProperty("ok").GetBoolean();
}
