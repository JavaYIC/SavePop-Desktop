namespace SavePop.Migration;

// During the 1.0 restart the old updater keeps a handle to the released desktop
// mutex. Start 1.0.1 with an explicit profile only for this handoff. Copy, do
// not move, the old records so its rollback can still start the original app.
internal sealed class Profile : IDisposable
{
    private static readonly string[] Names = ["settings.json", "downloads.json.bak", "downloads.json"];
    private readonly List<(string Path, string Hash)> copied = [];
    private string? newDirectory;
    private bool committed;

    internal static string? Override()
    {
        foreach (string name in new[] { "SAVEPOP_DATA_DIR", "LUODIAN_DATA_DIR" })
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return Path.GetFullPath(value);
        }
        return null;
    }

    internal string CopyFrom(string local)
    {
        if (!Path.IsPathFullyQualified(local)) throw new IOException("Missing LocalAppData.");
        string old = Path.Combine(local, "LuoDian");
        string target = Path.Combine(local, "SavePop");
        if (Directory.Exists(target)) Payload.EnsureRegular(target, true);
        if (!Directory.Exists(old)) return target;
        Payload.EnsureRegular(old, true);
        var files = new List<(string Name, string Source, string Hash)>();
        foreach (string name in Names)
        {
            string source = Path.Combine(old, name);
            if (!File.Exists(source)) continue;
            string hash = Payload.FileDigest(source);
            string destination = Path.Combine(target, name);
            if (!Path.Exists(destination))
            {
                files.Add((name, source, hash));
                continue;
            }
            // Refuse to merge two independent profiles or replace newer preferences.
            if (Payload.FileDigest(destination) != hash && name != "downloads.json.bak")
                throw new IOException("There are two different SavePop profiles.");
        }
        if (files.Count == 0) return target;
        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(target);
            newDirectory = target;
        }
        Payload.EnsureRegular(target, true);
        foreach (var entry in files)
        {
            string destination = Path.Combine(target, entry.Name);
            string tmp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(entry.Source, tmp, overwrite: false);
            try
            {
                if (Payload.FileDigest(tmp) != entry.Hash) throw new IOException("Profile copy verification failed.");
                File.Move(tmp, destination, overwrite: false);
                copied.Add((destination, entry.Hash));
            }
            finally { File.Delete(tmp); }
        }
        return target;
    }

    internal void Commit() => committed = true;

    public void Dispose()
    {
        if (committed) return;
        foreach (var file in copied.AsEnumerable().Reverse())
        {
            try
            {
                if (Payload.FileDigest(file.Path) == file.Hash) File.Delete(file.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (newDirectory is null) return;
        try { Directory.Delete(newDirectory, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
