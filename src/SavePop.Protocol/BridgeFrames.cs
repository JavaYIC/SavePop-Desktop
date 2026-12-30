using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace SavePop.Protocol;

public sealed record BridgeRequest(string? Action, string? Url, string? Title, string? Format = null)
{
    // Hints are only considered when the user asks to open the picker. Never queue them directly.
    public PostHint[]? Media { get; init; }
    // Only for tiktok-sound. The expiring media URL must not become a retry URL.
    public TikTokSoundHint? Sound { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TransferId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserFile? File { get; init; }
    // A live extension may supply a replacement URL when the originating page is still available.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanRenew { get; init; }
}

// Filename is a leaf supplied by the browser. No target directory, cookies or arbitrary headers.
public sealed record BrowserFile(string Name, long Bytes, string Site);

public sealed record TikTokSoundHint(string? PostId, string? MusicId, string? PlayUrl, double Duration,
    string? Title = null, string? Author = null)
{
    public override string ToString() => nameof(TikTokSoundHint);
}

public sealed record PostHint(string? Url, string? Type, int Width = 0, int Height = 0, int Index = 0);

// Audio is an explicit action. A legacy download request never acquires an output preference.
public static class AudioFormats
{
    public const string Mp3 = "mp3";
    public const string M4a = "m4a";
    public const string Original = "original";
    public static bool IsSupported(string? format) => format is Mp3 or M4a or Original;
}

public static class BridgeFrames
{
    public const string PipeName = "SavePop.Downloads.v1";
    public const string VideoOnly = "video-only";
    public const int MaxMessageBytes = 16 * 1024;
    public const int MaxSourceLength = 8192;

    public static Uri? ReadSource(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxSourceLength || url.Any(char.IsControl)
            || !Uri.TryCreate(url, UriKind.Absolute, out var source)
            || source.Scheme is not ("http" or "https") || source.UserInfo.Length != 0
            || source.Host.Length == 0)
            return null;

        if (source.Fragment.Length != 0)
            source = new Uri(source.GetLeftPart(UriPartial.Query));
        return source.AbsoluteUri.Length <= MaxSourceLength ? source : null;
    }

    public static ValueTask<byte[]?> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default) => ReadFrameAsync(stream, MaxMessageBytes, cancellationToken);

    internal static async ValueTask<byte[]?> ReadFrameAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        int received = await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken);
        if (received == 0)
        {
            return null;
        }

        if (received != header.Length)
        {
            throw new EndOfStreamException("Incomplete message header.");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        CheckLength(length, limit);
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken);
        return message;
    }

    public static ValueTask WriteAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) => WriteFrameAsync(stream, payload, MaxMessageBytes, cancellationToken);

    internal static async ValueTask WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, int limit, CancellationToken cancellationToken)
    {
        CheckLength(payload.Length, limit);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static void CheckLength(int length, int limit)
    {
        if (length < 1 || length > limit)
        {
            throw new InvalidDataException("Message size is out of range.");
        }
    }
}
