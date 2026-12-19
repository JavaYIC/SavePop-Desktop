using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using LuoDian.App;
using Microsoft.Win32;
using SavePop.Migration;
using SavePop.Core;
using SavePop.App;

static void Require(bool condition, string assertion)
{
    if (!condition) throw new InvalidDataException("FAIL " + assertion);
    Console.WriteLine("PASS " + assertion);
}

var version = new Version(1, 0, 1);
var previous = new Version(1, 0);
var repo = Feed.Name;
var installer = args[1];
var service = new SavePopUpdateService(repo, installer);
if (args[0] == "live")
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
    var latest = await service.CheckAsync(previous, timeout.Token);
    Require(latest?.Version == version && latest.Sha256.Equals(args[2], StringComparison.OrdinalIgnoreCase),
        "v1.0 recognized the v1.0.1 public download and its exact digest");
    using var prepared = await service.PrepareAsync(latest!, timeout.Token);
    Require(prepared is not null, "unchanged v1.0 API, digest verification, extraction and helper staging");
    return;
}
var zipPath = args[2];
var portable = args[3];
string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
var digest = Digest(zipPath);
string TestMetadata() => JsonSerializer.Serialize(new
{
    tag_name = "v1.0.1",
    draft = false,
    prerelease = false,
    assets = new[] { "SavePop-portable-windows-x64.zip", "SavePop-windows-x64.zip" }.Select(name => new
    {
        name, state = "uploaded", size = new FileInfo(name.Contains("portable") ? portable : zipPath).Length,
        browser_download_url = $"https://github.com/{repo}/releases/download/v1.0.1/{name}",
        digest = "sha256:" + (name.Contains("portable") ? Digest(portable) : digest).ToLowerInvariant()
    })
});
using var json = JsonDocument.Parse(TestMetadata());
// FindUpdate was private in the first release. Test both unmodified sources.
var find = typeof(SavePopUpdateService).GetMethod("FindUpdate", BindingFlags.NonPublic | BindingFlags.Instance)!;
SavePopUpdate? Find(Version installed) => (SavePopUpdate?)find.Invoke(service, [json.RootElement, installed]);
var update = Find(previous);
Require(update?.Version == version && update.Sha256.Equals(digest, StringComparison.OrdinalIgnoreCase)
    && update.Size == new FileInfo(zipPath).Length, "v1.0 chooses only its expected filename");
Require(Find(version) is null, "1.0.1 is never offered a downgrade");
var extract = typeof(SavePopUpdateService).GetMethod("ExtractAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
Task Unpack(string archive, string destination) =>
    (Task)extract.Invoke(null, [archive, destination, version, CancellationToken.None])!;
if (args[0] == "staging")
{
    var stage = Directory.CreateTempSubdirectory("SavePop-update-").FullName;
    var payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
    await Unpack(zipPath, payload);
    File.Copy(Path.Combine(installer, "apply-update.ps1"), Path.Combine(stage, "apply-update.ps1"));
    File.WriteAllText(args[4], stage);
    Require(Directory.GetFiles(payload).Length == 11, "staged authentic update with the v1.0 installer script");
    return;
}
var root = Directory.CreateTempSubdirectory("SavePop-compat-test-").FullName;
string Dir(string folder) => Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
var original = Dir("old-reject");
try
{
    await Unpack(portable, original);
    throw new InvalidOperationException("Old allowlist no longer reproduced");
}
catch (InvalidDataException)
{
    Require(!Directory.EnumerateFiles(original).Any(), "v1.0 rejects the original renamed package before changing files");
}
string extracted = Dir("legacy-updater");
await Unpack(zipPath, extracted);
Require(Directory.GetFiles(extracted).Length == 11 &&
    AssemblyName.GetAssemblyName(Path.Combine(extracted, "LuoDian.App.dll")).Version == new Version(1, 0, 1, 0),
    "v1.0 accepts the compatibility archive and launcher version");
string reference = Dir("portable");
ZipFile.ExtractToDirectory(portable, reference);
var target = Dir("migrated");
File.Copy(Path.Combine(installer, "register-edge.ps1"), Path.Combine(target, "register-edge.ps1"));
File.Copy(Path.Combine(reference, "apply-update.ps1"), Path.Combine(target, "apply-update.ps1"));
File.WriteAllText(Path.Combine(target, "user.txt"), "user data");
using (var first = new Payload(target))
{
    first.Install();
    first.Commit();
}
var expected = Directory.GetFiles(reference);
bool MatchPortable() => expected.All(f => Digest(f) == Digest(Path.Combine(target, Path.GetFileName(f))));
Require(expected.Length == 12 && MatchPortable(), "all 12 installed files match the original portable package byte-for-byte");
using (var second = new Payload(target))
{
    second.Install();
    second.Commit();
}
Require(MatchPortable() && File.ReadAllText(Path.Combine(target, "user.txt")) == "user data", "repeat migration leaves existing files intact");
var rollback = Dir("aborted");
using (var interrupted = new Payload(rollback)) interrupted.Install();
Require(!Directory.EnumerateFileSystemEntries(rollback).Any(), "failure discards only this attempt's additions");
var collision = Dir("occupied");
var keep = Path.Combine(collision, "SavePop.dll");
File.WriteAllText(keep, "custom file");
try
{
    using var conflict = new Payload(collision);
    conflict.Install();
    throw new Exception("collision accepted");
}
catch (IOException)
{
    Require(Directory.GetFiles(collision).Length == 1 && File.ReadAllText(keep) == "custom file", "a different installation is not overwritten");
}
var oldData = Dir("profiles/LuoDian");
var local = Directory.GetParent(oldData)!.FullName;
var media = Path.Combine(Dir("video"), "test.mp4");
File.WriteAllText(media, "sample");
var archiveFiles = new Dictionary<string, string>
{
    ["downloads.json"] = JsonSerializer.Serialize(new[] { new { title = "示例", filePath = media, completedAt = "2026-11-01" } }),
    ["downloads.json.bak"] = "[]",
    ["settings.json"] = JsonSerializer.Serialize(new { downloadsDirectory = Path.GetDirectoryName(media), maximumConcurrentDownloads = 2, maximumVideoHeight = 1080, checkUpdatesAutomatically = false })
};
foreach (var v in archiveFiles) File.WriteAllText(Path.Combine(oldData, v.Key), v.Value);
bool ProfilePresent(string location) => archiveFiles.All(f => File.ReadAllText(Path.Combine(location, f.Key)) == f.Value);
string next;
using (var failed = new Profile()) next = failed.CopyFrom(local);
Require(!Directory.Exists(next) && ProfilePresent(oldData), "failed restart leaves original profile intact");
using (var nextProfile = new Profile())
{
    next = nextProfile.CopyFrom(local);
    nextProfile.Commit();
}
Require(ProfilePresent(next) && ProfilePresent(oldData) && File.ReadAllText(media) == "sample",
    "migration preserves history, preferences, backup and video location");
// The first automatic start has a data override. The following start from a
// Windows shortcut does not. Load the actual 1.0.1 storage and settings in both.
foreach (var prefix in new[] { "LUODIAN_", "SAVEPOP_" })
{
    Environment.SetEnvironmentVariable(prefix + "DATA_DIR", null);
    Environment.SetEnvironmentVariable(prefix + "DOWNLOADS_DIR", null);
}
var downloadsRoot = Dir("user-downloads");
foreach (var firstStart in new[] { true, false })
{
    Environment.SetEnvironmentVariable("SAVEPOP_DATA_DIR", firstStart ? next : null);
    var paths = SavePopStorage.Open(local, downloadsRoot);
    var store = new SavePopSettingsStore(paths.Data, paths.Downloads, paths.DownloadsOverride);
    Require(paths.Data == next && ProfilePresent(next) && ProfilePresent(oldData)
            && store.Current.DownloadsDirectory == Path.GetDirectoryName(media)
            && store.Current.MaximumConcurrentDownloads == 2
            && store.Current.MaximumVideoHeight == 1080
            && !store.Current.CheckUpdatesAutomatically && store.LoadWarning is null,
        firstStart ? "1.0.1 reads original preferences during handoff" : "1.0.1 reads the same profile on cold start");
}
var bare = Dir("early-profile");
var bareData = Directory.CreateDirectory(Path.Combine(bare, "LuoDian")).FullName;
File.WriteAllText(Path.Combine(bareData, "downloads.json"), archiveFiles["downloads.json"]);
using (var early = new Profile())
{
    string upgraded = early.CopyFrom(bare);
    early.Commit();
    var paths = SavePopStorage.Open(bare, downloadsRoot);
    var store = new SavePopSettingsStore(paths.Data, paths.Downloads, paths.DownloadsOverride);
    Require(paths.Data == upgraded && store.LoadWarning is null &&
            store.Current.DownloadsDirectory == Path.Combine(downloadsRoot, "SavePop") &&
            File.ReadAllText(Path.Combine(upgraded, "downloads.json")) == archiveFiles["downloads.json"] &&
            File.Exists(media) && !File.Exists(Path.Combine(upgraded, "settings.json")),
        "early 1.0 history without settings uses 1.0.1 defaults, old media stays in place");
}
using (var repeat = new Profile())
{
    repeat.CopyFrom(local);
    repeat.Commit();
}
File.WriteAllText(Path.Combine(next,"downloads.json"), "[{}]");
try
{
    using var conflict = new Profile();
    conflict.CopyFrom(local);
    throw new Exception("different histories merged");
}
catch (IOException)
{
    Require(ProfilePresent(oldData) && File.ReadAllText(Path.Combine(next,"downloads.json")) == "[{}]", "conflicting histories left untouched");
}
string registry = @"Software\SavePopMigrationTest-" + Guid.NewGuid().ToString("N");
string oldKey = registry + @"\com.luodian.download";
string newKey = registry + @"\com.savepop.download";
using var user = Registry.CurrentUser;
try
{
    string oldManifest = Path.Combine(target, "com.luodian.download.json");
    string newManifest = Path.Combine(target, "com.savepop.download.json");
    File.WriteAllText(oldManifest, JsonSerializer.Serialize(new {
        name = "com.luodian.download", type = "stdio", path = Path.Combine(target,"LuoDian.Host.exe"),
        allowed_origins = new[]{"chrome-extension://dkheknmnbadjddadgcifpbpdplkcpcbi/"}
    }));
    using (var key = user.CreateSubKey(oldKey)) key.SetValue("", "another installation");
    EdgeBridge.RegisterIfOwned(target, user, registry);
    Require(!File.Exists(newManifest), "does not register against another installation");
    using (var key = user.CreateSubKey(oldKey)) key.SetValue("", oldManifest);
    EdgeBridge.RegisterIfOwned(target, user, registry);
    using var legacy = user.OpenSubKey(oldKey);
    using var current = user.OpenSubKey(newKey);
    Require((string?)legacy?.GetValue("") == oldManifest && (string?)current?.GetValue("") == newManifest,
        "original extension registration remains alongside the new bridge");
    var manifest = JsonDocument.Parse(File.ReadAllBytes(newManifest)).RootElement;
    Require(manifest.GetProperty("path").GetString() == Path.Combine(target,"SavePop.Host.exe") &&
        manifest.GetProperty("allowed_origins").GetArrayLength() == 1 &&
        manifest.GetProperty("allowed_origins")[0].GetString() == "chrome-extension://dkheknmnbadjddadgcifpbpdplkcpcbi/",
        "extension ID and native host are scoped to SavePop");
}
finally
{
    user.DeleteSubKey(newKey, false);
    user.DeleteSubKey(oldKey, false);
    user.DeleteSubKey(registry, false);
}
Console.WriteLine("All compatibility checks passed.");
