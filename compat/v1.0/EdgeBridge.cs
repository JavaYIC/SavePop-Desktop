using Microsoft.Win32;
using System.Security;
using System.Text.Json;

namespace SavePop.Migration;

internal static class EdgeBridge
{
    internal const string Root = @"Software\Microsoft\Edge\NativeMessagingHosts";
    private const string Previous = "com.luodian.download";
    private const string Current = "com.savepop.download";
    private const string Origin = "chrome-extension://dkheknmnbadjddadgcifpbpdplkcpcbi/";

    // Existing extension versions keep their original manifest and launcher.
    // Add the new name only when this installation already owns the old one.
    internal static void RegisterIfOwned(string install, RegistryKey user, string root)
    {
        try
        {
            using var previousKey = user.OpenSubKey($@"{root}\{Previous}");
            string old = Path.Combine(install, Previous + ".json");
            if (previousKey?.GetValue(null) is not string pointer ||
                !string.Equals(pointer, old, StringComparison.OrdinalIgnoreCase)) return;
            using var currentKey = user.OpenSubKey($@"{root}\{Current}");
            if (currentKey is not null) return;
            Payload.EnsureRegular(old);
            if (new FileInfo(old).Length > 16_384) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(old));
            var manifest = doc.RootElement;
            var origins = manifest.GetProperty("allowed_origins");
            if (manifest.GetProperty("name").GetString() != Previous ||
                manifest.GetProperty("type").GetString() != "stdio" ||
                !string.Equals(manifest.GetProperty("path").GetString(), Path.Combine(install, "LuoDian.Host.exe"),
                    StringComparison.OrdinalIgnoreCase) ||
                origins.GetArrayLength() != 1 || origins[0].GetString() != Origin) return;

            string file = Path.Combine(install, Current + ".json");
            string host = Path.Combine(install, "SavePop.Host.exe");
            Payload.EnsureRegular(host);
            var json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = Current,
                description = "SavePop desktop download bridge",
                path = host,
                type = "stdio",
                allowed_origins = new[] { Origin }
            });
            if (!Path.Exists(file))
            {
                string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(json);
                try { File.Move(temp, file, overwrite: false); }
                finally { File.Delete(temp); }
            }
            Payload.EnsureRegular(file);
            if (new FileInfo(file).Length != json.Length || !File.ReadAllBytes(file).AsSpan().SequenceEqual(json)) return;
            using var key = user.CreateSubKey($@"{root}\{Current}");
            if (key.ValueCount == 0 && key.SubKeyCount == 0)
                key.SetValue("", file, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            // The legacy host remains usable, including when new registrations are disabled.
        }
    }
}
