using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SavePop.Core;

// A per-download journal kept beside the part file. It contains only digests and byte counts.
internal sealed class Mp4ResumeCheckpoint
{
    private const string PartName = ".savepop-resume.part";
    private const string StateName = ".savepop-resume.json";
    private const string TemporaryName = ".savepop-resume.tmp";
    private const int CurrentSchema = 1;
    private const int MaximumStateBytes = 16 * 1024;
    private readonly string directory;
    private readonly State state;
    private readonly object gate = new();
    private long lastFlush = Stopwatch.GetTimestamp();
    private bool dirty;

    private sealed record Prefix(long Bytes, string Sha256);
    private sealed record State(int Schema, string Fingerprint, long Length, Prefix?[] Prefixes);

    public string PartPath => Path.Combine(directory, PartName);
    public bool Resuming { get; }

    private Mp4ResumeCheckpoint(string directory, State state, bool resuming)
    {
        this.directory = directory;
        this.state = state;
        Resuming = resuming;
    }

    public static long SavedBytes(string directory) =>
        ReadState(directory)?.Prefixes.Sum(prefix => prefix?.Bytes ?? 0) ?? 0;

    // When the browser issues a new download id, only a freshly probed, identical
    // resource can claim an earlier failed job's journal. Never move unrelated files.
    public static void TryAdopt(string directory, string earlier, string fingerprint)
    {
        if (ReadState(earlier)?.Fingerprint != fingerprint || Path.Exists(Path.Combine(directory, PartName)) ||
            Path.Exists(Path.Combine(directory, StateName))) return;
        var journal = Path.Combine(directory, StateName);
        try
        {
            File.Copy(Path.Combine(earlier, StateName), journal);
            try
            {
                File.Move(Path.Combine(earlier, PartName), Path.Combine(directory, PartName));
            }
            catch
            {
                TryDelete(journal);
                throw;
            }
            TryDelete(Path.Combine(earlier, StateName));
            VideoDownloader.TryDeleteDirectory(earlier, recursive: false);
            VideoDownloader.TryDeleteDirectory(Path.GetDirectoryName(earlier)!, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"SavePop could not transfer the cache: {error.GetType().Name}");
        }
    }

    public static Mp4ResumeCheckpoint Open(string directory, string fingerprint, long length, int count,
        bool requireMatch = false)
    {
        var saved = ReadState(directory);
        if (saved is not null && saved.Fingerprint == fingerprint && saved.Length == length &&
            saved.Prefixes.Length == count)
        {
            return new(directory, saved, resuming: true);
        }

        if (requireMatch)
            throw new DownloadException("文件版本或断点已变更，已停止续传。");
        Discard(directory);
        return new(directory, new State(CurrentSchema, fingerprint, length, new Prefix?[count]), resuming: false);
    }

    public async Task<long> RestoreAsync(SafeFileHandle file, int index, long start, IncrementalHash hash,
        CancellationToken token)
    {
        var prefix = state.Prefixes[index];
        if (prefix is null)
            return 0;

        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long read = 0;
            while (read < prefix.Bytes)
            {
                int count = await RandomAccess.ReadAsync(file,
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, prefix.Bytes - read)), start + read, token);
                if (count == 0)
                    break;
                hash.AppendData(buffer.AsSpan(0, count));
                read += count;
            }

            if (read == prefix.Bytes && Convert.ToHexString(hash.GetCurrentHash()) == prefix.Sha256)
                return read;

            hash.GetHashAndReset();
            state.Prefixes[index] = null;
            dirty = true;
            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Capture(SafeFileHandle file, int index, long bytes, IncrementalHash hash)
    {
        if (bytes <= 0)
            return;
        var prefix = new Prefix(bytes, Convert.ToHexString(hash.GetCurrentHash()));
        lock (gate)
        {
            state.Prefixes[index] = prefix;
            dirty = true;
            if (Stopwatch.GetElapsedTime(lastFlush) >= TimeSpan.FromSeconds(2))
                Flush(file);
        }
    }

    // Called once the segment writers have stopped. Previously durable checkpoints survive a failed write.
    public void Flush(SafeFileHandle file)
    {
        if (!dirty)
            return;

        lastFlush = Stopwatch.GetTimestamp();
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            RandomAccess.FlushToDisk(file);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path.Combine(directory, StateName), overwrite: true);
            dirty = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
        }
    }

    public static void Discard(string directory)
    {
        File.Delete(Path.Combine(directory, StateName));
        File.Delete(Path.Combine(directory, TemporaryName));
        File.Delete(Path.Combine(directory, PartName));
    }

    public void Invalidate()
    {
        dirty = false;
        TryDelete(Path.Combine(directory, StateName));
        TryDelete(Path.Combine(directory, TemporaryName));
    }

    public static void RemoveForDeletedJob(DownloadPreferences saved, Guid id)
    {
        try
        {
            var directory = SavePopStorage.ExistingDirectWork(saved, id);
            if (directory is null || ReadState(directory) is null) return;
            // Do not sweep unrelated files, even inside the private cache. Only remove empty directories.
            File.Delete(Path.Combine(directory, PartName));
            File.Delete(Path.Combine(directory, StateName));
            Directory.Delete(directory, recursive: false);
            Directory.Delete(Path.GetDirectoryName(directory)!, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Debug.WriteLine($"SavePop retained inaccessible resume data: {error.GetType().Name}");
        }
    }

    public static void CleanupWorkForRetry(string directory)
    {
        try
        {
            if (!Directory.Exists(directory) || IsRedirected(directory))
                return;
            bool retain = ReadState(directory) is not null;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!retain || Path.GetFileName(file) is not (PartName or StateName))
                    TryDelete(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static State? ReadState(string directory)
    {
        try
        {
            var part = new FileInfo(Path.Combine(directory, PartName));
            var journal = new FileInfo(Path.Combine(directory, StateName));
            if (!part.Exists || !journal.Exists || IsRedirected(part.FullName) || IsRedirected(journal.FullName) ||
                journal.Length is <= 0 or > MaximumStateBytes)
                return null;

            using var stream = journal.OpenRead();
            if (stream.Length is <= 0 or > MaximumStateBytes)
                return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var saved = JsonSerializer.Deserialize<State>(bytes);
            if (saved is null || saved.Schema != CurrentSchema || !IsSha256(saved.Fingerprint) ||
                saved.Prefixes is not { Length: >= 1 and <= 8 } ranges ||
                saved.Length <= 0 || part.Length <= 0 || part.Length > saved.Length)
                return null;

            long span = saved.Length / ranges.Length;
            if (ranges.Length > 1 && span < 256 * 1024)
                return null;
            bool any = false;
            for (int index = 0; index < ranges.Length; index++)
            {
                if (ranges[index] is not { } prefix)
                    continue;

                long start = index * span;
                long capacity = index == ranges.Length - 1 ? saved.Length - start : span;
                if (prefix.Bytes <= 0 || prefix.Bytes > capacity || prefix.Bytes > part.Length - start ||
                    !IsSha256(prefix.Sha256))
                    return null;
                any = true;
            }
            return any ? saved : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool IsRedirected(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
