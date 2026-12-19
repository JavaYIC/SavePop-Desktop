using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SavePop.Core;

/// <summary>Manages local, declarative download plugins. No third-party code is loaded.</summary>
public sealed class DownloadPlugins
{
    private const int MaxPlugins = 32;
    private const int MaxPluginBytes = 16 * 1024;
    private const int MaxStoreBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8
    };

    private sealed record State(int SchemaVersion, bool OrganizeBySite, ImmutableArray<InstalledPlugin> Installed,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AudioDisabled = false);
    private static readonly State Empty = new(1, false, []);
    private readonly object writeLock = new();
    private readonly string path;
    // Reads on the download queue never block on a settings write.
    private volatile State state = Empty;
    public string? LoadWarning { get; private set; }

    internal DownloadPlugins(string workspace)
    {
        path = Path.Combine(workspace, "plugins.json");
        try
        {
            var saved = Read<State>(path, MaxStoreBytes);
            if (saved.SchemaVersion != 1 || saved.Installed.IsDefault || saved.Installed.Length > MaxPlugins)
                throw new InvalidDataException();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in saved.Installed)
            {
                if (entry?.Plugin is null || !ids.Add(entry.Plugin.Id)) throw new InvalidDataException();
                entry.Plugin.Validate();
            }
            state = saved;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { } // Read-only capability query before first launch.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            state = Empty with { AudioDisabled = true };
            LoadWarning = "无法读取插件配置，已暂停所有插件。原文件已保留，常规下载仍可使用。";
        }
    }

    public IReadOnlyList<InstalledPlugin> Snapshot()
    {
        var current = state;
        return [new(DownloadPlugin.Organizer, current.OrganizeBySite), new(DownloadPlugin.Audio, !current.AudioDisabled),
            .. current.Installed];
    }

    public DownloadPlugin Import(string filename)
    {
        if (!string.Equals(Path.GetExtension(filename), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 JSON 格式的 SavePop 插件。");
        var plugin = Read<DownloadPlugin>(filename, MaxPluginBytes);
        plugin.Validate();
        Change(current =>
        {
            if (current.Installed.Any(item => item.Plugin.Id == plugin.Id))
                throw new InvalidDataException("已安装此 ID 的插件。如需更换版本，请先移除原插件。");
            if (current.Installed.Length >= MaxPlugins)
                throw new InvalidDataException($"最多可导入 {MaxPlugins} 个插件。");
            if (current.Installed.Any(item => item.Plugin.Name == plugin.Name) ||
                plugin.Name == DownloadPlugin.Organizer.Name || plugin.Name == DownloadPlugin.Audio.Name)
                throw new InvalidDataException("已有同名插件，请为插件选择不同的名称。");
            return current with { Installed = current.Installed.Insert(0, new(plugin, false)) };
        });
        return plugin;
    }

    public void SetEnabled(string id, bool enabled) => Change(current =>
    {
        if (id == DownloadPlugin.OrganizerId) return current with { OrganizeBySite = enabled };
        if (id == DownloadPlugin.AudioId) return current with { AudioDisabled = !enabled };
        int index = Find(current, id);
        var updated = current.Installed[index] with { Enabled = enabled };
        return current with { Installed = current.Installed.SetItem(index, updated) };
    });

    public void Remove(string id) => Change(current =>
    {
        if (id is DownloadPlugin.OrganizerId or DownloadPlugin.AudioId)
            throw new InvalidDataException("内置插件可以关闭，无需移除。");
        return current with { Installed = current.Installed.RemoveAt(Find(current, id)) };
    });

    private static int Find(State current, string id)
    {
        for (int i = 0; i < current.Installed.Length; i++)
            if (current.Installed[i].Plugin.Id == id) return i;
        throw new InvalidDataException("此插件已不存在。");
    }

    private static T Read<T>(string file, int limit) where T : class
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!stream.CanSeek || stream.Length > limit)
            throw new InvalidDataException($"文件过大，最大支持 {limit / 1024} KB。");
        try
        {
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("插件内容为空。");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("插件格式无效，请参照示例检查字段和 JSON 语法。", error);
        }
    }

    private void Change(Func<State, State> change)
    {
        lock (writeLock)
        {
            if (LoadWarning is not null) throw new InvalidDataException(LoadWarning);
            State next = change(state);
            Write(next, preserveOriginal: false);
        }
    }

    public void ResetDamagedStore()
    {
        lock (writeLock)
        {
            if (LoadWarning is null) return;
            Write(Empty, preserveOriginal: true);
            LoadWarning = null;
        }
    }

    private void Write(State next, bool preserveOriginal)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (payload.Length > MaxStoreBytes) throw new InvalidDataException("插件配置过大，请移除不用的插件。");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(payload);
                file.Flush(flushToDisk: true);
            }
            if (preserveOriginal && File.Exists(path))
                File.Replace(temp, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else
                File.Move(temp, path, overwrite: !preserveOriginal);
            state = next;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // The native host queries this without launching the desktop, touching history or creating files.
    public static IReadOnlyList<string> ReadAudioFormats(string workspace, Uri source) =>
        new DownloadPlugins(workspace).AudioFormatsFor(source);

    public IReadOnlyList<string> AudioFormatsFor(Uri? source)
    {
        var current = state;
        string? host = source is null ? null : Host(source);
        if (source is not null && host is null) return [];
        var supported = DownloadPlugin.Audio.AudioFormats!.Value;
        if (!current.AudioDisabled) return supported;
        return supported.Where(format => current.Installed.Any(entry => entry.Enabled &&
            entry.Plugin.AudioFormats is { } formats && formats.Contains(format) &&
            (host is null || entry.Plugin.Specificity(host) >= 0))).ToArray();
    }

    private static string? Host(Uri source)
    {
        try { return source.IdnHost.TrimEnd('.').ToLowerInvariant(); }
        catch (UriFormatException) { return null; }
    }

    internal DownloadPreferences Apply(Uri source, DownloadPreferences defaults) =>
        Resolve(source, defaults, null)!;

    internal DownloadPreferences? Resolve(Uri source, DownloadPreferences defaults, string? audioFormat)
    {
        var current = state;
        if (audioFormat is null && !current.OrganizeBySite && current.Installed.IsEmpty) return defaults;
        if (Host(source) is not { } host) return audioFormat is null ? defaults : null;
        if (audioFormat is not null && !Protocol.AudioFormats.IsSupported(audioFormat)) return null;
        bool permitted = audioFormat is null || !current.AudioDisabled;
        string? folder = null;
        int priority = -1;
        string? audioFolder = null;
        int audioPriority = -1;
        int? height = defaults.MaximumVideoHeight;
        foreach (var entry in current.Installed)
        {
            if (!entry.Enabled) continue;
            var plugin = entry.Plugin;
            int score = plugin.Specificity(host);
            if (score < 0) continue;
            if (plugin.AudioFormats is { } formats)
            {
                if (audioFormat is not null && formats.Contains(audioFormat))
                {
                    permitted = true;
                    if (plugin.Folder is not null && score > audioPriority)
                    {
                        audioFolder = plugin.Folder;
                        audioPriority = score;
                    }
                }
                continue;
            }
            // A more specific domain takes precedence. Newest import wins equal matches.
            if (plugin.Folder is not null && score > priority)
            {
                folder = plugin.Folder;
                priority = score;
            }
            if (plugin.MaximumVideoHeight is { } cap) height = Math.Min(height ?? cap, cap);
        }
        if (!permitted) return null;
        if (folder is null && current.OrganizeBySite) folder = DownloadPlugin.SiteFolder(host);
        return defaults with
        {
            PluginFolder = audioFolder ?? folder,
            MaximumVideoHeight = audioFormat is null ? height : null,
            AudioFormat = audioFormat
        };
    }
}
