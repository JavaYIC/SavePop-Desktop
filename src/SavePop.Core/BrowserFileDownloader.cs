using System.Text;
using SavePop.Protocol;

namespace SavePop.Core;

internal static class BrowserFileDownloader
{
    public static async Task<string> DownloadAsync(Uri source, Guid id, DownloadPreferences preferences,
        BrowserFile file, Action<DownloadProgress> report, CancellationToken token)
    {
        if (id == Guid.Empty || !FileCaptureRules.ValidFile(file) || BridgeFrames.ReadSource(source.AbsoluteUri) is null)
            throw new DownloadException("浏览器提供的文件信息无效。");

        var directory = preferences.DownloadsDirectory;
        var scratch = SavePopStorage.ScratchDirectory(directory, id);
        var job = Path.Combine(scratch, id.ToString("N"));
        var work = Path.Combine(job, "direct");
        foreach (var path in new[] { scratch, job, work })
            VideoDownloader.CreateScratchDirectory(path);

        try
        {
            DirectMp4Downloader.CleanupWorkForRetry(work);
            string path = await DirectMp4Downloader.TransferFileAsync(source, file, work, report, token);
            long bytes = new FileInfo(path).Length;
            string extension = Path.GetExtension(file.Name);
            if (bytes <= 0 || (file.Bytes > 0 && bytes != file.Bytes) ||
                (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !IsExecutable(path)))
                throw new DownloadException("下载的文件不完整或格式不符。");

            // Preserve Windows' Internet-zone protections. Do not record a signed URL in the ADS.
            if (OperatingSystem.IsWindows())
                File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            return VideoDownloader.PublishNamedFile(directory, path, Path.GetFileNameWithoutExtension(file.Name),
                extension, token);
        }
        finally
        {
            DirectMp4Downloader.CleanupWorkForRetry(work);
            foreach (var path in new[] { work, job, scratch })
                VideoDownloader.TryDeleteDirectory(path, recursive: false);
        }
    }

    private static bool IsExecutable(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length < 64) return false;
        using var reader = new BinaryReader(input);
        input.Position = 0x3c;
        var offset = reader.ReadUInt32();
        if (offset < 64 || offset > input.Length - 24) return false;
        input.Position = offset;
        return reader.ReadUInt32() == 0x00004550; // PE\0\0
    }

    internal static bool MatchesHeader(string name, ReadOnlySpan<byte> header) =>
        Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".exe" => header.StartsWith("MZ"u8),
            ".msi" => header.StartsWith<byte>([0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]),
            ".zip" or ".apk" => header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8) ||
                header.StartsWith("PK\x07\x08"u8),
            ".7z" => header.StartsWith<byte>([0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c]),
            ".rar" => header.StartsWith("Rar!\x1a\x07"u8),
            ".pdf" => header.StartsWith("%PDF-"u8),
            ".gz" => header.StartsWith<byte>([0x1f, 0x8b]),
            _ => header.Length > 0 && !LooksLikeWebPage(header)
        };

    private static bool LooksLikeWebPage(ReadOnlySpan<byte> bytes)
    {
        string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return text.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase);
    }
}
