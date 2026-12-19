using System.Text;

namespace SavePop.Core;

// yt-dlp writes its cookie jar back on exit. Never let it modify the user-selected file.
internal sealed class YouTubeSession : IDisposable
{
    private readonly DirectoryInfo directory;
    public string FileName { get; }

    private YouTubeSession(List<string> rows)
    {
        directory = Directory.CreateTempSubdirectory("SavePop-session-");
        FileName = Path.Combine(directory.FullName, "session.txt");
        try
        {
            using var stream = new FileStream(FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine("# Netscape HTTP Cookie File");
            foreach (string row in rows) writer.WriteLine(row);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Snapshot the selection once, before jobs enter the queue. Parallel yt-dlp processes
    // need separate writable jars, and a queued job must not reopen a changed file.
    internal sealed class Selection(List<string> rows)
    {
        public YouTubeSession Open() => new(rows);
    }

    public static Selection Read(string selectedFile)
    {
        try
        {
            if (!Path.IsPathFullyQualified(selectedFile) || selectedFile.StartsWith(@"\\", StringComparison.Ordinal)
                || selectedFile.StartsWith("//", StringComparison.Ordinal)
                || File.GetAttributes(selectedFile).HasFlag(FileAttributes.ReparsePoint))
                throw Invalid();
            using var stream = File.OpenRead(selectedFile);
            if (stream.Length is 0 or > 2_097_152) throw Invalid();
            using var reader = new StreamReader(stream);
            if (reader.ReadLine()?.TrimEnd() is not ("# Netscape HTTP Cookie File" or "# HTTP Cookie File"))
                throw Invalid();

            List<string> rows = [];
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line[10..];
                if (line.Length is 0 or > 16384 || line[0] == '#') continue;
                var fields = line.Split('\t');
                if (fields.Length != 7 || string.IsNullOrEmpty(fields[5]) || fields[6].Length == 0) continue;
                string domain = fields[0].ToLowerInvariant();
                if (domain is not (".youtube.com" or "youtube.com" or "www.youtube.com")) continue;
                if (!fields[2].StartsWith('/') || fields.Any(f => f.Any(char.IsControl))) continue;
                if (fields[4] != "" && fields[4] != "0" &&
                    (!long.TryParse(fields[4], out var expiry) || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    continue;
                fields[1] = domain.StartsWith('.') ? "TRUE" : "FALSE";
                fields[3] = "TRUE";
                if (fields[4] == "0") fields[4] = "";
                rows.Add(string.Join('\t', fields));
            }
            if (rows.Count == 0) throw Invalid();
            return new Selection(rows);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            throw Invalid();
        }
    }

    private static DownloadException Invalid() =>
        new("未找到有效的 YouTube 登录信息，请检查文件格式和有效期。", requiresYouTubeSignIn: true);

    public void Dispose()
    {
        try { File.Delete(FileName); directory.Delete(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
