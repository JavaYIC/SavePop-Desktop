using System.Security.Cryptography;
using System.Text.Json;
using SavePop.Core;

internal static class ResumeRemovalChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "resume-removal")).FullName;
        var saved = new DownloadPreferences(directory) { PluginFolder = "Videos" };
        var path = Path.Combine(directory, "downloads.json");
        DownloadState Row() => new(Guid.NewGuid(), "https://example.org/movie.mp4", "movie", DownloadStatus.Canceled,
            null, null, null, DateTimeOffset.UtcNow, Preferences: saved);
        var first = Row();
        var second = Row();
        var damaged = Row();
        var firstPart = CreateCheckpoint(saved, first.Id);
        var secondPart = CreateCheckpoint(saved, second.Id);
        var damagedPart = CreateCheckpoint(saved, damaged.Id);
        var extra = Path.Combine(Path.GetDirectoryName(firstPart)!, "keep.txt");
        File.WriteAllText(extra, "keep");
        File.WriteAllText(Path.ChangeExtension(damagedPart, ".json"), "{}");
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { first, second, damaged }, JsonSerializerOptions.Web));

        await using var queue = new DownloadQueue(directory, Path.Combine(directory, "new-target"), directory);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            check(!(await queue.RemoveAsync(first.Id)).Ok && File.Exists(firstPart) &&
                File.Exists(Path.ChangeExtension(firstPart, ".json")), "failed history save retains the resumable checkpoint");
        }
        check((await queue.RemoveAsync(first.Id)).Ok && !File.Exists(firstPart) &&
            !File.Exists(Path.ChangeExtension(firstPart, ".json")), "removed task releases its validated MP4 cache in original plugin folder");
        check(File.ReadAllText(extra) == "keep" && File.Exists(secondPart), "unrelated files and other tasks with the same URL survive");
        check((await queue.RemoveAsync(damaged.Id)).Ok && File.Exists(damagedPart), "unrecognized partial data is left intact");
        check((await queue.RemoveAsync(second.Id)).Ok && !Directory.Exists(Path.GetDirectoryName(secondPart)),
            "empty direct work directory is removed");
    }

    private static string CreateCheckpoint(DownloadPreferences saved, Guid id)
    {
        var target = Path.Combine(saved.DownloadsDirectory, saved.PluginFolder!);
        var work = Directory.CreateDirectory(Path.Combine(SavePopStorage.ScratchDirectory(target, id), id.ToString("N"), "direct"));
        var checkpoint = Mp4ResumeCheckpoint.Open(work.FullName, new string('A', 64), 128, 1);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var handle = File.OpenHandle(checkpoint.PartPath, FileMode.CreateNew, FileAccess.ReadWrite);
        RandomAccess.Write(handle, "video"u8, 0);
        hash.AppendData("video"u8);
        checkpoint.Capture(handle, 0, 5, hash);
        checkpoint.Flush(handle);
        return checkpoint.PartPath;
    }
}
