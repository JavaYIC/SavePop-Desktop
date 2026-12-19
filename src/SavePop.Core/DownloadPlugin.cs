using System.Collections.Immutable;
using System.Net;
using System.Text.Json.Serialization;

namespace SavePop.Core;

// v1 applies automatically. v2 offers opt-in actions and never changes the default download.
// Neither version receives a URL, cookies, a local path or an executable callback.
public sealed record DownloadPlugin(int SchemaVersion, string Id, string Name, string Version,
    ImmutableArray<string> Hosts, string? Folder = null, int? MaximumVideoHeight = null,
    ImmutableArray<string>? AudioFormats = null)
{
    internal const string OrganizerId = "savepop.by-site";
    internal const string AudioId = "savepop.audio";
    internal static readonly DownloadPlugin Organizer = new(1, OrganizerId, "按网站归档", "1.0", ["*"]);
    internal static readonly DownloadPlugin Audio = new(2, AudioId, "音频提取", "1.0", ["*"],
        AudioFormats: [Protocol.AudioFormats.Mp3, Protocol.AudioFormats.M4a, Protocol.AudioFormats.Original]);

    internal void Validate()
    {
        if (SchemaVersion is not (1 or 2))
            throw new InvalidDataException("插件格式暂不支持，请使用版本 1 或 2。");
        if (string.IsNullOrEmpty(Id) || Id.Length > 64 || !char.IsAsciiLetterLower(Id[0]) ||
            Id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('.' or '-')) ||
            Id.StartsWith("savepop.", StringComparison.Ordinal))
            throw new InvalidDataException("插件 ID 无效或使用了 SavePop 保留的名称。");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 36 || Name.Trim() != Name ||
            Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
                System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator))
            throw new InvalidDataException("插件名称应为 1 至 36 个可见字符。");
        if (string.IsNullOrEmpty(Version) || Version.Length > 20 || !System.Version.TryParse(Version, out _) ||
            Version.Any(c => !char.IsAsciiDigit(c) && c != '.'))
            throw new InvalidDataException("版本号格式无效，例如 1.0。");
        if (Hosts.IsDefaultOrEmpty || Hosts.Length > 16 ||
            Hosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Hosts.Length ||
            Hosts.Any(host => host == "*" ? Hosts.Length != 1 : !IsHost(host)))
            throw new InvalidDataException("请指定 1 至 16 个不同的域名，或单独使用 * 匹配所有网站。");
        if (SchemaVersion == 1 && AudioFormats is not null)
            throw new InvalidDataException("提供音频操作需要使用版本 2 的插件。");
        if (SchemaVersion == 2 && (MaximumVideoHeight is not null || AudioFormats is not { Length: >= 1 and <= 3 } formats ||
            formats.Any(format => !Protocol.AudioFormats.IsSupported(format)) || formats.Distinct().Count() != formats.Length))
            throw new InvalidDataException("版本 2 仅支持音频操作。请从 mp3、m4a 和 original 中选择不重复的格式。");
        if (SchemaVersion == 1 && Folder is null && MaximumVideoHeight is null)
            throw new InvalidDataException("插件需要指定子文件夹或画质上限。");
        if (Folder is not null && !IsSafeFolder(Folder))
            throw new InvalidDataException("插件只能使用下载目录内的单层文件夹，请检查文件夹名称。");
        if (MaximumVideoHeight is not (null or 720 or 1080))
            throw new InvalidDataException("画质上限仅支持 720 或 1080。");
    }

    internal int Specificity(string host)
    {
        int score = -1;
        foreach (var domain in Hosts)
        {
            if (domain == "*") return 0;
            if (MatchesHost(host, domain)) score = Math.Max(score, domain.Length);
        }
        return score;
    }

    private static bool IsHost(string? host) =>
        host is { Length: > 0 and <= 253 } && host.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    internal static bool IsSafeFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name != name.Trim() ||
            name.StartsWith('.') || name.EndsWith('.') ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_' or '.' or '(' or ')' or '（' or '）')))
            return false;

        // Windows reserves device names even when followed by a filename extension.
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "AUX" or "PRN" or "NUL") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[3]));
    }

    internal static bool MatchesHost(string host, string domain) =>
        string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
        (host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase) &&
            !IPAddress.TryParse(host, out _) && !IPAddress.TryParse(domain, out _));

    internal static string SiteFolder(string host)
    {
        if (MatchesHost(host, "bilibili.com") || MatchesHost(host, "b23.tv")) return "B站";
        if (MatchesHost(host, "youtube.com") || MatchesHost(host, "youtu.be") ||
            MatchesHost(host, "youtube-nocookie.com")) return "YouTube";
        if (MatchesHost(host, "zhihu.com")) return "知乎";
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        return IsSafeFolder(host) ? host : "其他网站";
    }
}

public sealed record InstalledPlugin(DownloadPlugin Plugin, bool Enabled)
{
    [JsonIgnore]
    public bool IsBuiltIn => Plugin.Id is DownloadPlugin.OrganizerId or DownloadPlugin.AudioId;
}
