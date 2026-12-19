using System.Text.Json;
using SavePop.Core;

internal static class PluginRules
{
    public static void Run(string root, Action<bool, string> check)
    {
        var state = Directory.CreateDirectory(Path.Combine(root, "routing")).FullName;
        var catalog = new DownloadPlugins(state);
        DownloadPreferences Apply(string host, int? height = null) =>
            catalog.Apply(new Uri($"https://{host}/clip?token=hidden"), new(root, height, 2));
        void Install(string id, string domain, string folder, int? height = null)
        {
            string filename = Path.Combine(state, id + ".json");
            File.WriteAllText(filename, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                id,
                name = id,
                version = "1.0",
                hosts = new[] { domain },
                folder,
                maximumVideoHeight = height
            }));
            catalog.SetEnabled(catalog.Import(filename).Id, true);
        }

        catalog.SetEnabled(catalog.Snapshot()[0].Plugin.Id, true);
        check(Apply("www.bilibili.com").PluginFolder == "B站" && Apply("b23.tv").PluginFolder == "B站" &&
            Apply("m.youtube.com").PluginFolder == "YouTube" && Apply("youtu.be").PluginFolder == "YouTube" &&
            Apply("www.zhihu.com").PluginFolder == "知乎", "site organizer recognizes video domains and aliases");
        check(Apply("www.other.example").PluginFolder == "other.example" && Apply("con").PluginFolder == "其他网站" &&
            Apply("bilibili.com.other.example").PluginFolder == "bilibili.com.other.example",
            "organizer rejects reserved names and misleading site suffixes");
        Install("learning", "bilibili.com", "学习", 1080);
        check(Apply("M.BILIBILI.COM.") is { PluginFolder: "学习", MaximumVideoHeight: 1080, MaximumConcurrentDownloads: 2 } &&
            Apply("notbilibili.com").MaximumVideoHeight is null && Apply("bilibili.com", 720).MaximumVideoHeight == 720,
            "plugin scope respects host boundaries and the lower global quality ceiling");
        Install("more-specific", "m.bilibili.com", "手机");
        Install("fallback", "*", "其他");
        check(Apply("m.bilibili.com") is { PluginFolder: "手机", MaximumVideoHeight: 1080 } &&
            Apply("bilibili.com").PluginFolder == "学习" && Apply("elsewhere.example").PluginFolder == "其他",
            "specific domain wins over later wildcard and built-in organizer");
        Install("tie", "bilibili.com", "新规则", 720);
        check(Apply("bilibili.com") is { PluginFolder: "新规则", MaximumVideoHeight: 720 },
            "newer plugins have priority on identical matches");
        catalog.SetEnabled("tie", false);
        check(Apply("bilibili.com") is { PluginFolder: "学习", MaximumVideoHeight: 1080 } &&
            !File.ReadAllText(Path.Combine(state, "plugins.json")).Contains("token="),
            "disabling a plugin restores previous rules without storing URL parameters");
        var site = new Uri("https://m.bilibili.com/video/demo");
        var normal = Apply(site.Host);
        const string sample = """
            {"schemaVersion":2,"id":"custom.audio","name":"听力","version":"1.0","hosts":["bilibili.com"],
             "folder":"听力","audioFormats":["mp3","original"]}
            """;
        string file = Path.Combine(state, "action.json");
        catalog.SetEnabled(DownloadPlugin.AudioId, false);
        File.WriteAllText(file, sample);
        var action = catalog.Import(file);
        check(catalog.AudioFormatsFor(site).Count == 0 &&
            catalog.Resolve(site, new(root), "mp3") is null, "manual actions require explicit activation");
        catalog.SetEnabled(action.Id, true);
        check(catalog.AudioFormatsFor(site) is ["mp3", "original"] &&
            catalog.Resolve(site, new(root), "mp3") is { AudioFormat: "mp3", PluginFolder: "听力", MaximumVideoHeight: null } &&
            catalog.Resolve(site, new(root), "m4a") is null &&
            catalog.AudioFormatsFor(new Uri("https://notbilibili.com")).Count == 0 &&
            Apply(site.Host) == normal, "v2 actions respect hosts and never override v1 video settings");
        check(DownloadPlugins.ReadAudioFormats(state, site) is ["mp3", "original"],
            "read-only host query sees saved plugin selections");
        int count = catalog.Snapshot().Count;
        foreach (string invalid in new[]
        {
            sample.Replace("mp3", "mp4"), sample.Replace("mp3", "original"),
            sample.Replace("mp3", "--exec"), sample.Replace("[\"mp3\",\"original\"]", "[]"),
            sample.Replace("\"schemaVersion\":2", "\"schemaVersion\":1"),
            sample.Replace("\"audioFormats\":", "\"maximumVideoHeight\":720,\"audioFormats\":")
        })
        {
            File.WriteAllText(file, invalid.Replace("custom.audio", "other.audio").Replace("听力", "其他"));
            try { catalog.Import(file); throw new InvalidOperationException("Invalid action accepted"); }
            catch (InvalidDataException) { }
        }
        check(catalog.Snapshot().Count == count, "v2 rejects untrusted, duplicate and mixed automatic operations");
    }
}
