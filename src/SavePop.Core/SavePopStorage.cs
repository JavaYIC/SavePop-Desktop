using System.Text.Json;
using System.Text.Json.Nodes;

namespace SavePop.Core;

// The old name is only used to locate pre-rename installations and interrupted jobs.
public sealed record SavePopStorage(string Data, string Downloads, string? DownloadsOverride)
{
    private const string PreviousName = "LuoDian";
    private const string CurrentName = "SavePop";
    private const string Pending = ".savepop-migration-pending";
    private static readonly string[] Documents = ["downloads.json", "downloads.json.bak", "settings.json"];

    public static bool PreviousAppRunning()
    {
        if (!Mutex.TryOpenExisting($@"Local\{PreviousName}.Desktop.v1", out var previous)) return false;
        previous.Dispose();
        return true;
    }

    public static string? DirectoryOverride(string key)
    {
        string? value = Environment.GetEnvironmentVariable("SAVEPOP_" + key);
        if (string.IsNullOrWhiteSpace(value))
            value = Environment.GetEnvironmentVariable(PreviousName.ToUpperInvariant() + "_" + key);
        return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
    }

    public static string DataDirectory(string localRoot) =>
        DirectoryOverride("DATA_DIR") ?? Path.Combine(localRoot, CurrentName);

    public static SavePopStorage Open(string localRoot, string downloadsRoot)
    {
        string? dataOverride = DirectoryOverride("DATA_DIR");
        string? downloadsOverride = DirectoryOverride("DOWNLOADS_DIR");
        string downloads = Path.Combine(downloadsRoot, CurrentName);
        // In particular, a test instance must never migrate the interactive user's data.
        if (dataOverride is not null)
            return new(dataOverride, downloads, downloadsOverride);

        string data = DataDirectory(localRoot);
        string previous = Path.Combine(localRoot, PreviousName);
        string pending = Path.Combine(data, Pending);
        if (IsOrdinaryDirectory(previous) && Documents.Any(name => File.Exists(Path.Combine(previous, name))))
        {
            if (!Path.Exists(data))
            {
                // The marker travels with the profile. A restart between the two directory
                // renames or between two JSON replacements can safely finish the migration.
                try
                {
                    MarkPending(previous);
                    Directory.Move(previous, data);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A locked profile must not be replaced with a new empty history.
                    return new(previous, Path.Combine(downloadsRoot, PreviousName), downloadsOverride);
                }
            }
            else if (IsOrdinaryDirectory(data) && !File.Exists(Path.Combine(data, "downloads.json")) &&
                File.Exists(Path.Combine(previous, "downloads.json")))
            {
                // A new settings-only profile may already exist. Never merge two histories
                // or overwrite newer settings. Copy the primary history last.
                MarkPending(data);
                foreach (string name in Documents.Reverse())
                {
                    string source = Path.Combine(previous, name), target = Path.Combine(data, name);
                    if (File.Exists(source) && !Path.Exists(target) && !IsRedirected(source))
                    {
                        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.Copy(source, temp);
                        File.Move(temp, target);
                    }
                }
            }
        }

        if (File.Exists(pending) && IsOrdinaryDirectory(data) && !IsRedirected(pending))
        {
            string oldDownloads = Path.Combine(downloadsRoot, PreviousName);
            if (!MoveDownloads(data, oldDownloads, downloads))
                return new(data, oldDownloads, downloadsOverride);
            File.Delete(pending);
        }
        return new(data, downloads, downloadsOverride);
    }

    private static void MarkPending(string directory)
    {
        string marker = Path.Combine(directory, Pending);
        if (!Path.Exists(marker))
            File.Create(marker).Dispose();
    }

    private static bool MoveDownloads(string data, string previous, string current)
    {
        // No merging, even if both locations contain files with identical names.
        if (Path.Exists(previous) && (Path.Exists(current) || !IsOrdinaryDirectory(previous)))
            return true;
        if (!Directory.Exists(previous) && !IsOrdinaryDirectory(current))
            return true;

        var updates = new List<(string Path, JsonNode Value)>();
        foreach (string name in Documents)
        {
            string path = Path.Combine(data, name);
            if (!File.Exists(path)) continue;
            if (IsRedirected(path)) return false;
            try
            {
                using var file = File.OpenRead(path);
                var document = JsonNode.Parse(file, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
                bool changed = false;
                if (name == "settings.json" && document is JsonObject settings)
                    changed = Relocate(settings, "downloadsDirectory", previous, current);
                else if (document is JsonArray entries)
                {
                    foreach (var row in entries.OfType<JsonObject>())
                    {
                        changed |= Relocate(row, "filePath", previous, current);
                        if (row["preferences"] is JsonObject options)
                            changed |= Relocate(options, "downloadsDirectory", previous, current);
                    }
                }
                if (changed && document is not null) updates.Add((path, document));
            }
            catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Let normal history recovery read the original prefix and its backup.
                // Keep the files where those records expect them until the next clean save.
                return false;
            }
        }

        if (Directory.Exists(previous))
        {
            try { Directory.Move(previous, current); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false; // A player may still have a video open. Retry on next startup.
            }
        }
        RenameScratch(current);
        foreach (var (path, document) in updates)
        {
            string suffix = Guid.NewGuid().ToString("N");
            string temp = path + "." + suffix + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, document);
                file.Flush(flushToDisk: true);
            }
            File.Replace(temp, path, path + ".pre-savepop-" + suffix);
        }
        return true;
    }

    private static bool Relocate(JsonObject item, string field, string previous, string current)
    {
        if (item[field] is not JsonValue value || !value.TryGetValue<string>(out var path) ||
            !path.StartsWith(previous, StringComparison.OrdinalIgnoreCase) ||
            (path.Length > previous.Length && path[previous.Length] is not ('\\' or '/')))
            return false;
        item[field] = current + path[previous.Length..];
        return true;
    }

    private static bool IsRedirected(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static bool IsOrdinaryDirectory(string path) => Directory.Exists(path) && !IsRedirected(path);

    private static string OldScratch(string directory) => Path.Combine(directory, "." + PreviousName.ToLowerInvariant() + "-work");
    private static string CurrentScratch(string directory) => Path.Combine(directory, ".savepop-work");

    private static string RenameScratch(string directory)
    {
        string old = OldScratch(directory);
        string scratch = CurrentScratch(directory);
        if (!Path.Exists(scratch) && IsOrdinaryDirectory(old))
        {
            try { Directory.Move(old, scratch); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return scratch;
    }

    internal static string ScratchDirectory(string directory, Guid id)
    {
        string scratch = RenameScratch(directory);
        string job = id.ToString("N");
        // A custom download location can contain both cache layouts. Only resume the
        // specific old job if no new cache exists for that id.
        string old = OldScratch(directory);
        return !Path.Exists(Path.Combine(scratch, job)) && IsOrdinaryDirectory(old) &&
            IsOrdinaryDirectory(Path.Combine(old, job)) ? old : scratch;
    }

    // Deleting a record must not create, migrate or follow links into any download directory.
    internal static string? ExistingDirectWork(DownloadPreferences saved, Guid id)
    {
        if (id == Guid.Empty || !Path.IsPathFullyQualified(saved.DownloadsDirectory)) return null;
        var directory = Path.GetFullPath(saved.DownloadsDirectory);
        if (directory.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (saved.PluginFolder is { } folder)
        {
            if (!DownloadPlugin.IsSafeFolder(folder)) return null;
            directory = Path.Combine(directory, folder);
        }
        var ancestors = new Stack<string>();
        for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
            ancestors.Push(parent.FullName);
        if (!ancestors.All(IsOrdinaryDirectory)) return null;

        foreach (var scratch in new[] { CurrentScratch(directory), OldScratch(directory) })
        {
            if (!Path.Exists(scratch)) continue;
            if (!IsOrdinaryDirectory(scratch)) return null;
            var job = Path.Combine(scratch, id.ToString("N"));
            if (!Path.Exists(job)) continue;
            var direct = Path.Combine(job, "direct");
            return IsOrdinaryDirectory(job) && IsOrdinaryDirectory(direct) ? direct : null;
        }
        return null;
    }
}
