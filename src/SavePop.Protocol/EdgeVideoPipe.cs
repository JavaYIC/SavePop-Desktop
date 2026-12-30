using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SavePop.Protocol;

// Separate, one-way vocabulary for Edge-assisted YouTube lookups. The normal
// page-facing download pipe cannot submit a player response or request a URL.
public sealed record EdgeVideoQuery(string Id, bool Audio, int Height, int Key)
{
    public bool IsValid => Key > 0 && Height is >= 0 and <= 16384 && ValidId(Id);
    public bool AcceptsPlayback => true;
    public static bool ValidId(string? value) => value is { Length: 11 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

public static class EdgeVideoPipe
{
    public const string Name = "SavePop.YouTube.Edge.v1";
    public const string Extension = "chrome-extension://dkheknmnbadjddadgcifpbpdplkcpcbi/";
    // Only the verified player connection accepts larger, sequential media packets.
    private const int MaxPacket = 256 * 1024;
    public static ValueTask<byte[]?> ReadPacketAsync(Stream stream, CancellationToken token) =>
        BridgeFrames.ReadFrameAsync(stream, MaxPacket, token);
    public static ValueTask WritePacketAsync(Stream stream, byte[] packet, CancellationToken token) =>
        BridgeFrames.WriteFrameAsync(stream, packet, MaxPacket, token);

    // CurrentUserOnly alone would let any app running as the user read the
    // video links. Verify the peer executable, including when installed via a junction.
    public static bool IsPartner(PipeStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            bool server = pipe is NamedPipeServerStream;
            uint pid;
            if (!(server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) :
                GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid))) return false;
            using var process = Process.GetProcessById((int)pid);
            var expected = Path.Combine(AppContext.BaseDirectory, server ? "SavePop.exe" : "SavePop.Host.exe");
            if (process.MainModule?.FileName is not { } actual) return false;
            return FinalPath(expected) is { } file &&
                file.Equals(FinalPath(actual), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? FinalPath(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var name = new StringBuilder(32768);
        return GetFinalPathNameByHandle(file, name, (uint)name.Capacity, 0) is > 0 and < 32768 ? name.ToString() : null;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}
