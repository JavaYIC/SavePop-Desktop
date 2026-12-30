using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace SavePop.App;

// Ship the same extension files inside the already verified SavePop.dll.
// The existing 1.0.1/1.0.2 updater accepts only its fixed desktop file list.
internal static class EdgeBundle
{
    private const string Prefix = "SavePop.Edge/";
    private const string Manifest = "manifest.json";
    private const string KeyHash = "3A74ADCD103933036285F1F3FBA2F218434D18AE7DD8BFD11102459035B3BD72";
    private const int MaxFileBytes = 2 * 1024 * 1024;

    internal static string DirectoryFor(string appDirectory)
    {
        var app = new DirectoryInfo(appDirectory);
        // Setup: <root>/app, dev: <repo>/.local/app, loose ZIP: <folder>/SavePop.exe.
        var root = app.Name.Equals("app", StringComparison.OrdinalIgnoreCase) && app.Parent != null
            ? app.Parent : app;
        if (Path.Exists(Path.Combine(root.FullName, ".git")))
            throw new InvalidDataException("不能将扩展自动更新到源码目录。");
        return Path.Combine(root.FullName, "extension");
    }

    private static Version ReadVersion(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.GetProperty("manifest_version").GetInt32() != 3 ||
            root.GetProperty("name").GetString() != "SavePop" ||
            root.GetProperty("key").GetString() is not { } key ||
            Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(key))) != KeyHash ||
            !Version.TryParse(root.GetProperty("version").GetString(), out var version))
            throw new InvalidDataException("扩展标识或版本不正确。");
        return version;
    }

    private static Dictionary<string, byte[]> ReadBundle()
    {
        var assembly = typeof(EdgeBundle).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            string relative = name[Prefix.Length..];
            using var stream = assembly.GetManifestResourceStream(name)!;
            if (stream.Length is < 1 or > MaxFileBytes ||
                relative.Split('/').Any(p => p is "" or "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("扩展资源无效。");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            files.Add(relative, bytes);
        }
        var expected = assembly.GetName().Version!;
        if (files.Count != 18 || !files.ContainsKey("file-handoff.js") || !files.ContainsKey("youtube-edge.js") ||
            !files.ContainsKey("youtube-player.js") || !files.ContainsKey("youtube-stream.js") ||
            !files.TryGetValue(Manifest, out var manifest) ||
            ReadVersion(manifest) != new Version(expected.Major, expected.Minor, expected.Build))
            throw new InvalidDataException("桌面端与内置扩展版本不一致。");
        return files;
    }

    private static void RejectLink(string path)
    {
        if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("不能更新链接目录或链接文件。");
    }

    // The startup acknowledgement is part of the transaction. On failure the
    // previous desktop updater also restores its files and restarts the old app.
    internal static void Apply(string appDirectory, Action acknowledge)
    {
        string target = DirectoryFor(appDirectory);
        var files = ReadBundle();
        RejectLink(target);
        RejectLink(Path.Combine(target, "icons"));
        if (Path.Exists(Path.Combine(target, ".git"))) throw new IOException("不能覆盖 Git 仓库。");
        var manifest = Path.Combine(target, Manifest);
        RejectLink(manifest);
        if (File.Exists(manifest))
        {
            if (new FileInfo(manifest).Length > MaxFileBytes) throw new InvalidDataException();
            var current = ReadVersion(File.ReadAllBytes(manifest));
            var next = ReadVersion(files[Manifest]);
            if (current > next) throw new InvalidDataException("不能降级已有的 Edge 扩展。");
        }
        else if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("目标目录不属于 SavePop。");

        var changed = new Stack<(string Target, string? Backup)>();
        string icons = Path.Combine(target, "icons");
        bool newIcons = !Directory.Exists(icons);
        bool newTarget = !Directory.Exists(target);
        var scratch = Directory.CreateTempSubdirectory("SavePop-edge-").FullName;
        bool preserve = false;
        try
        {
            Directory.CreateDirectory(icons);
            foreach (var (name, bytes) in files.OrderBy(pair => pair.Key == Manifest))
            {
                var path = Path.Combine(target, name);
                RejectLink(path);
                if (File.Exists(path) && new FileInfo(path).Length == bytes.Length &&
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) continue;
                string? backup = null;
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException();
                    backup = Path.Combine(scratch, changed.Count.ToString());
                    File.Copy(path, backup);
                }
                Replace(path, bytes);
                changed.Push((path, backup));
            }
            acknowledge();
        }
        catch
        {
            while (changed.TryPop(out var file))
            {
                try
                {
                    if (file.Backup is null) File.Delete(file.Target);
                    else Replace(file.Target, File.ReadAllBytes(file.Backup));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    preserve = true;
                }
            }
            // A stray icons folder would block a retry as a foreign installation.
            if (newIcons) RemoveEmptyDirectory(icons);
            if (newTarget) RemoveEmptyDirectory(target);
            if (preserve) throw new IOException("扩展恢复未完成，备份保留在 " + scratch);
            throw;
        }
        finally
        {
            if (!preserve)
            {
                try { Directory.Delete(scratch, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void RemoveEmptyDirectory(string path)
    {
        try { Directory.Delete(path, recursive: false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Replace(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
