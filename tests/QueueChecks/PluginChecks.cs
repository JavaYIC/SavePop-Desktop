using System.Text.Json;
using SavePop.Core;

internal static class PluginChecks
{
    private const string Sample = """
        {"schemaVersion":1,"id":"study.test","name":"学习视频","version":"1.0",
         "hosts":["127.0.0.1"],"folder":"课程","maximumVideoHeight":1080}
        """;

    public static async Task Run(DirectoryInfo root, string origin, Action<bool, string> check)
    {
        string workspace = root.CreateSubdirectory("plugins").FullName;
        string downloads = Path.Combine(workspace, "downloads");
        string config = Path.Combine(workspace, "plugins.json");
        string source = Path.Combine(workspace, "user-example.savepop.json");
        string history = Path.Combine(workspace, "downloads.json");
        DownloadQueue Open() => new(workspace, downloads, workspace);
        File.WriteAllText(source, Sample);
        await using (var queue = Open())
        {
            var plugins = queue.Plugins;
            check(plugins.Snapshot() is [{ Enabled: false, IsBuiltIn: true }, { Enabled: true, IsBuiltIn: true }] &&
                !File.Exists(config), "manual actions available without enabling automatic rules or writing settings");
            var builtIn = plugins.Snapshot()[0].Plugin.Id;
            string audioId = plugins.Snapshot()[1].Plugin.Id;
            check(Reject(() => plugins.Remove(audioId)) &&
                !(await queue.EnqueueAsync(new(origin + "/unmodified.mp4", AudioFormat: "mp4"))).Ok,
                "built-in audio action rejects removal and unknown formats");
            var plugin = plugins.Import(source);
            check(plugins.Snapshot() is [_, _, { Enabled: false }] && File.ReadAllText(source) == Sample,
                "import leaves the original file untouched and starts disabled");
            check(Reject(() => plugins.Import(source)) && Reject(() => plugins.Remove(builtIn)),
                "duplicate IDs and removal of the built-in plugin rejected");
            var bytes = File.ReadAllBytes(config);
            foreach (string invalid in new[]
            {
                "{", "null", new string('0', 16 * 1024 + 1), Sample.Replace("study.test", "savepop.fake"),
                Sample.Replace("1080", "480"), Sample.Replace("1080", "\"720\""),
                Sample.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"),
                Sample.Replace("[\"127.0.0.1\"]", "[null]"),
                Sample.Replace("[\"127.0.0.1\"]", "null"),
                Sample.Replace("[\"127.0.0.1\"]", "[]"),
                Sample.Replace("127.0.0.1", "https://example.com/path"),
                Sample.Replace("\"folder\":\"课程\"", "\"folder\":\"a\",\"folder\":\"b\""),
                Sample.Replace("\"folder\":\"课程\"", "\"command\":\"ignored\""),
                Sample.Replace("\"name\":\"学习视频\"", "\"name\":null")
            }.Concat(new[] { "..", "../outside", "C:\\data", "nested/child", ".savepop-work", "x:y",
                "CON", "COM1.mp4", "prn .bak", "lpt9", "bad ", "bad.", "bad\u202e" }
                .Select(folder => Sample.Replace("\"课程\"", JsonSerializer.Serialize(folder)))))
            {
                // Each invalid fixture must fail on its own merits, never on a duplicate ID.
                string bad = Path.Combine(workspace, "invalid.json");
                File.WriteAllText(bad, invalid.Replace("study.test", "different"));
                if (!Reject(() => plugins.Import(bad)))
                    throw new InvalidOperationException("Invalid plugin accepted");
            }
            check(File.ReadAllBytes(config).SequenceEqual(bytes) && plugins.Snapshot().Count == 3,
                "malformed, oversized, executable and unsafe plugin definitions leave state intact");
            using (File.Open(config, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                bool blocked = false;
                try { plugins.SetEnabled(plugin.Id, true); }
                catch (IOException) { blocked = true; }
                catch (UnauthorizedAccessException) { blocked = true; }
                check(blocked && !plugins.Snapshot()[2].Enabled, "failed plugin write does not activate a rule");
            }

            plugins.SetEnabled(audioId, false);
            check(!(await queue.EnqueueAsync(new(origin + "/unmodified.mp4", AudioFormat: "mp3"))).Ok &&
                queue.Snapshot().Count == 0, "disabled audio action refuses a request without falling back to MP4");
            var first = await queue.EnqueueAsync(new(origin + "/unmodified.mp4"));
            plugins.SetEnabled(builtIn, true);
            plugins.SetEnabled(plugin.Id, true);
            var second = await queue.EnqueueAsync(new(origin + "/routed.mp4"));
            var row = queue.Snapshot().Single(r => r.Url.EndsWith("/routed.mp4"));
            check(first.Ok && second.Ok && row.Status == DownloadStatus.Queued &&
                row.Preferences is { PluginFolder: "课程", MaximumVideoHeight: 1080 } &&
                queue.Snapshot().Single(r => r.Id != row.Id).Preferences?.PluginFolder is null,
                "only new jobs take a snapshot of plugin rules");
            check(queue.Cancel(row.Id).Ok, "plugin-routed pending job can be canceled");
        }
        await using (var reopened = Open())
        {
            var plugins = reopened.Plugins;
            check(plugins.Snapshot() is [{ Enabled: true }, { Enabled: false }, { Enabled: true }] &&
                plugins.LoadWarning is null, "plugin registrations and switches survive restart");
            var before = File.ReadAllBytes(history);
            plugins.Remove("study.test");
            check(File.ReadAllBytes(history).SequenceEqual(before) && File.ReadAllText(source) == Sample,
                "removing a plugin never edits history or deletes its source");
            var row = reopened.Snapshot().Single(r => r.Url.EndsWith("/routed.mp4"));
            check((await reopened.RetryAsync(row.Id)).Ok &&
                reopened.Snapshot().Single(r => r.Id == row.Id).Preferences?.PluginFolder == "课程",
                "retry after removal uses the original job directory");
            check((await reopened.EnqueueAsync(new(origin + "/builtin.mp4"))).Ok &&
                reopened.Snapshot().Single(r => r.Url.EndsWith("/builtin.mp4")).Preferences?.PluginFolder == "127.0.0.1",
                "built-in organizer applies after custom rule removal");
        }

        File.WriteAllText(config, "{broken");
        await using (var broken = Open())
        {
            check(broken.Plugins.LoadWarning is not null && broken.Plugins.AudioFormatsFor(null).Count == 0 &&
                Reject(() => broken.Plugins.Import(source)) &&
                File.ReadAllText(config) == "{broken" && (await broken.EnqueueAsync(new(origin + "/safe.mp4"))).Ok,
                "unreadable plugin settings fail closed while ordinary downloads still work");
            broken.Plugins.ResetDamagedStore();
            check(broken.Plugins.LoadWarning is null && broken.Plugins.Snapshot() is [{ Enabled: false }, { Enabled: true }] &&
                File.ReadAllText(Directory.GetFiles(workspace, "plugins.json.*.bak").Single()) == "{broken",
                "explicit plugin recovery preserves the damaged original");
        }
        string manipulated = JsonSerializer.Serialize(new DownloadState(Guid.NewGuid(), origin + "/rejected.mp4",
            "broken", DownloadStatus.Failed, 0, null, null, DateTimeOffset.UtcNow,
            RetryUrl: origin + "/rejected.mp4", Preferences: new(downloads) { PluginFolder = "../escaped" }));
        File.WriteAllText(history, "[" + manipulated + "]");
        await using var guarded = Open();
        var damaged = guarded.Snapshot().Single(item => item.Url == origin + "/rejected.mp4");
        check(guarded.HistoryWarning is not null && !damaged.CanRetry &&
            !(await guarded.RetryAsync(damaged.Id)).Ok && guarded.Snapshot().Any(item => item.Id != damaged.Id),
            "damaged history cannot redirect plugin retries outside the downloads directory");
    }

    private static bool Reject(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }
}
