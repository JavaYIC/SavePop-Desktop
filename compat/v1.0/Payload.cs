using System.IO.Compression;
using System.Security.Cryptography;

namespace SavePop.Migration;

// The outer archive uses the exact v1.0 updater contract. The inner archive is
// the byte-for-byte portable release, with its independently published digest.
internal sealed class Payload(string directory) : IDisposable
{
    private const string PortableHash = "860D69489DBDF539223810897B12DE548D3D198922B01742D48383AB20AC653F";
    private const string OriginalRegisterHash = "C27D114E95E49F15A05B852E33663E7DBD6826E9890BF6190E89A3DD44D9F448";
    private static readonly string[] Names =
    [
        "SavePop.Protocol.dll", "SavePop.Core.dll",
        "SavePop.Host.deps.json", "SavePop.Host.runtimeconfig.json", "SavePop.Host.dll", "SavePop.Host.exe",
        "SavePop.deps.json", "SavePop.runtimeconfig.json", "SavePop.dll",
        "apply-update.ps1", "register-edge.ps1", "SavePop.exe"
    ];
    private readonly List<(string File, string Hash)> created = [];
    private readonly string scratch = Path.Combine(directory, ".savepop-migrate-" + Guid.NewGuid().ToString("N"));
    private bool committed;
    private bool replaceRegister;

    private static string Digest(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    internal static string FileDigest(string file)
    {
        EnsureRegular(file);
        using var stream = File.OpenRead(file);
        return Digest(stream);
    }

    internal static void EnsureRegular(string path, bool isDirectory = false)
    {
        var attr = File.GetAttributes(path);
        if (attr.HasFlag(FileAttributes.ReparsePoint) || attr.HasFlag(FileAttributes.Directory) != isDirectory)
            throw new IOException("Unexpected link or file type.");
    }

    internal void Install()
    {
        EnsureRegular(directory, true);
        using var resource = typeof(Payload).Assembly.GetManifestResourceStream("SavePop-portable-windows-x64.zip")
            ?? throw new InvalidDataException("Missing portable release.");
        if (Digest(resource) != PortableHash) throw new InvalidDataException("Unexpected portable release.");
        resource.Position = 0;
        using var zip = new ZipArchive(resource, ZipArchiveMode.Read);
        if (zip.Entries.Count != Names.Length) throw new InvalidDataException("Unexpected file count.");
        Directory.CreateDirectory(scratch);
        EnsureRegular(scratch, true);
        var additions = new List<(string Name, string Hash)>();
        foreach (string name in Names)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Missing release file.");
            if (entry.Length is <= 0 or > 8_388_608) throw new InvalidDataException("Invalid release file size.");
            string staged = Path.Combine(scratch, name);
            using (var from = entry.Open())
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                from.CopyTo(output);
                output.Flush(true);
            }
            string hash = FileDigest(staged);
            string destination = Path.Combine(directory, name);
            if (!Path.Exists(destination))
            {
                additions.Add((name, hash));
                continue;
            }
            string existing = FileDigest(destination);
            if (existing == hash) continue;
            if (name == "register-edge.ps1")
            {
                // The previous updater leaves this optional helper in place.
                // Keep any locally modified helper. Replace the stock one only on success.
                replaceRegister = existing == OriginalRegisterHash;
                continue;
            }
            throw new IOException("A different installation already occupies the destination.");
        }
        // Publish the desktop executable last. Never overwrite an unrelated file.
        foreach (var item in additions)
        {
            string destination = Path.Combine(directory, item.Name);
            File.Move(Path.Combine(scratch, item.Name), destination, overwrite: false);
            created.Add((destination, item.Hash));
        }
    }

    internal void Commit()
    {
        committed = true;
        if (!replaceRegister) return;
        string target = Path.Combine(directory, "register-edge.ps1");
        try
        {
            if (FileDigest(target) == OriginalRegisterHash)
                File.Replace(Path.Combine(scratch, "register-edge.ps1"), target, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (!committed)
        {
            foreach (var file in created.AsEnumerable().Reverse())
            {
                try
                {
                    if (FileDigest(file.File) == file.Hash) File.Delete(file.File);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        if (!Directory.Exists(scratch)) return;
        try
        {
            EnsureRegular(scratch, true);
            foreach (string name in Names) File.Delete(Path.Combine(scratch, name));
            Directory.Delete(scratch, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
