using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SavePop.App;

internal static partial class DesktopChecks
{
    private static void CheckEdgeUpdates(string run)
    {
        string root = Directory.CreateDirectory(Path.Combine(run, "paired")).FullName;
        string app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        string edge = Path.Combine(root, "extension");
        string manifest = Path.Combine(edge, "manifest.json");
        string script = Path.Combine(edge, "background.js");
        string settings = Path.Combine(root, "settings.json");
        string history = Path.Combine(root, "downloads.json");
        File.WriteAllText(settings, "original settings");
        File.WriteAllText(history, "original history");
        bool ready = false;
        Check(Failed(() => throw new IOException("startup failed")) && !Directory.Exists(edge),
            "interrupted first install leaves no partial Edge directory blocking the next update");
        EdgeBundle.Apply(app, () => ready = true);
        var expected = typeof(EdgeBundle).Assembly.GetName().Version!.ToString(3);
        var data = JsonNode.Parse(File.ReadAllText(manifest))!;
        var next = File.ReadAllText(script);
        Check(ready && data["version"]!.GetValue<string>() == expected &&
            Directory.GetFiles(edge, "*", SearchOption.AllDirectories).Length == 18 &&
            File.Exists(Path.Combine(edge, "youtube-player.js")) && File.Exists(Path.Combine(edge, "youtube-stream.js")) &&
            File.Exists(Path.Combine(edge, "file-handoff.js")) &&
            File.Exists(Path.Combine(edge, "youtube-edge.js")) &&
            data["optional_host_permissions"]!.AsArray().Single()!.GetValue<string>() == "https://www.youtube.com/*" &&
            data["optional_permissions"]!.AsArray().Any(p => p!.GetValue<string>() == "downloads") &&
            data["permissions"]!.AsArray().Any(p => p!.GetValue<string>() == "alarms") &&
            next.Contains("chrome.runtime.reload()"), "desktop carries matching reload-capable Edge extension");
        Check(EdgeBundle.DirectoryFor(root) == edge &&
            EdgeBundle.DirectoryFor(Path.Combine(root, ".local", "app")) == Path.Combine(root, ".local", "extension"),
            "portable, installed and developer extension locations");
        string extra = Path.Combine(edge, "keep.user");
        File.WriteAllText(extra, "custom");
        data["version"] = "1.0";
        string old = data.ToJsonString();
        File.WriteAllText(manifest, old);
        File.WriteAllText(script, "previous");
        File.Delete(Path.Combine(edge, "post-page.js"));
        bool Failed(Action confirm)
        {
            try { EdgeBundle.Apply(app, confirm); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
            return false;
        }
        bool Reverted() => File.ReadAllText(manifest) == old && File.ReadAllText(script) == "previous" &&
            !File.Exists(Path.Combine(edge, "post-page.js"));
        bool reached = false;
        Check(Failed(() =>
        {
            reached = File.ReadAllText(script) == next && File.ReadAllText(manifest) != old;
            throw new IOException("simulated desktop acknowledgement failure");
        }) && reached && Reverted(), "failed desktop acknowledgement rolls Edge back including new files");
        using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(Failed(() => throw new Exception("unexpected ready")) && Reverted(),
                "locked final manifest blocks acknowledgement and restores earlier scripts");
        }
        data["key"] = "AAAA";
        File.WriteAllText(manifest, data.ToJsonString());
        Check(Failed(() => throw new Exception("unexpected ready")) && File.ReadAllText(script) == "previous",
            "foreign extension cannot be overwritten");
        File.WriteAllText(manifest, old.Replace("\"1.0\"", "\"65535.0\""));
        Check(Failed(() => throw new Exception("unexpected ready")) && File.ReadAllText(script) == "previous",
            "newer extension cannot be silently downgraded");
        File.WriteAllText(manifest, old);
        EdgeBundle.Apply(app, () => { });
        Check(File.ReadAllText(script) == next && File.ReadAllText(extra) == "custom" &&
            File.ReadAllText(settings) == "original settings" && File.ReadAllText(history) == "original history",
            "paired upgrade preserves settings, history and unrelated files");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Check(Failed(() => throw new Exception("unexpected ready")), "never replace a source checkout");
    }
}
