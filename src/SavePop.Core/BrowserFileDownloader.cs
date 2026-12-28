using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SavePop.Protocol;

namespace SavePop.Core;

internal static class BrowserFileDownloader
{
    public static async Task<string> DownloadAsync(Uri source, Guid id, DownloadPreferences preferences,
        BrowserFile file, Action<DownloadProgress> report, CancellationToken token,
        Func<Uri, CancellationToken, Task<Uri?>>? renew = null, Guid? previousId = null,
        bool recoverCheckpoint = false)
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
            File.Delete(Path.Combine(work, "payload.tmp"));
            var earlier = previousId is { } prior && prior != id
                ? SavePopStorage.ExistingDirectWork(preferences, prior) : null;
            string path = await TransferAsync(source, file, work, report, token, renew, earlier, recoverCheckpoint);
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
            // Do not sweep other files in this folder. The journal and its part survive interruptions.
            try { File.Delete(Path.Combine(work, "payload.tmp")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            foreach (var path in new[] { work, job, scratch })
                VideoDownloader.TryDeleteDirectory(path, recursive: false);
        }
    }

    internal static bool SameResource(Uri expired, Uri fresh) =>
        expired.Query.Length > 0 && fresh.Query.Length > 0 && expired.Query != fresh.Query &&
        expired.GetLeftPart(UriPartial.Path) == fresh.GetLeftPart(UriPartial.Path) &&
        BridgeFrames.ReadSource(fresh.AbsoluteUri) is not null;

    // Only this vendor's versioned installer is known to rotate its query.
    // On ordinary download endpoints the query can identify a different file.
    internal static string TransferKey(Uri source, BrowserFile file)
    {
        static string OriginalName(string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            int suffix = stem.LastIndexOf(" (", StringComparison.Ordinal);
            return suffix > 0 && stem.EndsWith(')') && stem.Length > suffix + 3 &&
                stem[(suffix + 2)..^1].All(char.IsAsciiDigit)
                ? stem[..suffix] + Path.GetExtension(name) : name;
        }
        string name = file.Bytes > 0 ? OriginalName(file.Name) : file.Name;
        bool ticket = file.Bytes > 0 && source.Query.Length > 0 &&
            source is { Scheme: "https", IsDefaultPort: true, IdnHost: "installer.marvelousdesigner.com" } &&
            name.StartsWith("MarvelousDesigner_Personal_", StringComparison.Ordinal) &&
            name.EndsWith("_Installer.exe", StringComparison.Ordinal);
        // Keep only a digest in the recent-admission cache. A signed URL is
        // distinct from an unsigned one, even on the approved installer host.
        string address = ticket ? source.GetLeftPart(UriPartial.Path) + "?*" : source.AbsoluteUri;
        string identity = FormattableString.Invariant($"{file.Site}\n{name}\n{file.Bytes}\n{address}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static async Task<string> TransferAsync(Uri source, BrowserFile file, string work,
        Action<DownloadProgress> report, CancellationToken token, Func<Uri, CancellationToken, Task<Uri?>>? renew,
        string? earlier, bool recoverCheckpoint)
    {
        long initial = Mp4ResumeCheckpoint.SavedBytes(work);
        if (recoverCheckpoint && initial == 0)
            throw new DownloadException("原下载断点已不可用。");
        long previous = recoverCheckpoint ? 0 : initial;
        long? offlineSince = recoverCheckpoint ? Stopwatch.GetTimestamp() : null;
        long atOutage = recoverCheckpoint ? initial : 0;
        int failures = 0, renewals = 0;
        while (true)
        {
            try
            {
                return await DirectMp4Downloader.TransferFileAsync(source, file, work, report, token,
                    requireResume: renewals > 0, earlier: earlier, reconnecting: offlineSince.HasValue && atOutage > 0);
            }
            catch (DownloadException error) when (error.TransientNetwork && !error.RetryLater)
            {
                token.ThrowIfCancellationRequested();
                // All writers have stopped and flushed. Use one probe per job during an
                // outage, not eight retry loops. Never retry permissions, HTTP denials,
                // rate limits, validation failures or a write error as a network failure.
                long saved = Mp4ResumeCheckpoint.SavedBytes(work);
                if (offlineSince is null || saved > atOutage)
                {
                    offlineSince = Stopwatch.GetTimestamp();
                    failures = 0;
                }
                if (Stopwatch.GetElapsedTime(offlineSince.Value) >= TimeSpan.FromMinutes(5))
                    throw new DownloadException(saved > 0 ? "网络仍未恢复，已保留可用断点。" : "网络仍未恢复，请稍后重试。");
                atOutage = saved;
                int seconds = failures++ switch { 0 => 2, 1 => 4, 2 => 8, 3 => 15, _ => 30 };
                report(new(DownloadStatus.Preparing, saved > 0 && file.Bytes > 0
                    ? Math.Min(99, 100d * saved / file.Bytes) : null,
                    Detail: $"网络中断，{seconds} 秒后自动重连", TotalBytes: file.Bytes));
                // A non-range response has no trustworthy position to append to.
                if (saved == 0) File.Delete(Path.Combine(work, "payload.tmp"));
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            catch (DirectMp4Downloader.FileLinkRejectedException error)
            {
                token.ThrowIfCancellationRequested();
                long saved = Mp4ResumeCheckpoint.SavedBytes(work);
                // Only an admitted, progressing transfer can request a new link. Refuse
                // authentication challenges, repeated failures, and cross-resource changes.
                DownloadException Rejected() =>
                    new($"文件服务器拒绝了分段请求（HTTP {(int)error.Code}），请从原网页重新下载。");
                if (renew is null || error.Code == System.Net.HttpStatusCode.Unauthorized ||
                    renewals >= 32 || source.Query.Length == 0 || saved <= previous ||
                    (offlineSince is null && saved <= error.Restored) ||
                    file.Bytes <= saved)
                    throw Rejected();

                // A short response may have ended before the first throttled progress report.
                // Show only the bytes that really made it into the resume journal.
                report(new(DownloadStatus.Preparing, Math.Min(99, 100.0 * saved / file.Bytes),
                    Detail: "正在通过 Edge 更新下载链接", TotalBytes: file.Bytes));
                if (await renew(source, token) is not { } next || !SameResource(source, next))
                    throw Rejected();
                previous = saved;
                source = next;
                renewals++;
                offlineSince = null;
            }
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
