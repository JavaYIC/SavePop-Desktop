using System.Text.Json;
using SavePop.Protocol;

namespace SavePop.Core;

public sealed record FileCaptureRules(bool Enabled = true, string Extensions = "exe zip rar 7z pdf", string Sites = "")
{
    private static readonly char[] Separators = [' ', '\t', '\n', '\r', ',', '，', ';', '；', '、'];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static FileCaptureRules? Parse(bool enabled, string? extensions, string? sites, out string? error)
    {
        error = "文件格式或网站列表太长。";
        if (extensions is null || sites is null || extensions.Length > 1024 || sites.Length > 4096) return null;
        var types = extensions.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.TrimStart('.').ToLowerInvariant()).Distinct().ToArray();
        error = "请输入有效的文件后缀，例如 EXE、ZIP 或 7Z。";
        if (types.Length > 80 || types.Any(x => x.Length is 0 or > 16 || !x.All(char.IsAsciiLetterOrDigit))) return null;
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        error = "请输入网站域名，例如 example.com，不要带路径或端口。";
        foreach (string field in sites.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            string host = field.TrimEnd('.');
            if (!ValidHost(host)) return null;
            hosts.Add(new Uri("https://" + host).IdnHost);
        }
        error = null;
        return new(enabled, string.Join(' ', types), string.Join(' ', hosts));
    }

    private static bool ValidHost(string? host) => host is { Length: > 0 and <= 253 } &&
        Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 &&
        Uri.TryCreate("https://" + host, UriKind.Absolute, out var parsed) && parsed.IsDefaultPort &&
        parsed.UserInfo.Length == 0 && parsed.PathAndQuery == "/" && parsed.Fragment.Length == 0;

    public static bool ValidFile(BrowserFile file)
    {
        if (file.Bytes is < 0 or > 9_007_199_254_740_991 || !ValidHost(file.Site) ||
            file.Name is not { Length: > 0 and <= 200 } name || name != name.Trim() || name.StartsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('\\') || name.Contains(':') ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return false;
        string ext = Path.GetExtension(name);
        if (ext.Length is < 2 or > 17 || !ext[1..].All(char.IsAsciiLetterOrDigit)) return false;
        string stem = Path.GetFileNameWithoutExtension(name);
        string device = stem.Split('.')[0].TrimEnd();
        return stem.Length > 0 && stem == stem.Trim(' ', '.') &&
            (device.Length > 7 || DirectMp4Downloader.SafeFileStem(device) == device);
    }

    public bool Accepts(BrowserFile file) => Enabled && ValidFile(file) &&
        Extensions.Split(' ').Contains(Path.GetExtension(file.Name)[1..], StringComparer.OrdinalIgnoreCase) &&
        (Sites.Length == 0 || Sites.Split(' ').Any(host => DownloadPlugin.MatchesHost(file.Site, host)));

    public static bool ValidRequest(BridgeRequest request) =>
        request is { TransferId: { } id, Media: null, Sound: null, Format: null, Title: null } && id != Guid.Empty &&
        request switch
        {
            { Action: "file" or "file-restore", File: { } file } =>
                ValidFile(file) && BridgeFrames.ReadSource(request.Url) is not null,
            { Action: "file-renew", CanRenew: false, File: { } file } =>
                ValidFile(file) && BridgeFrames.ReadSource(request.Url) is not null,
            { Action: "file-status" or "file-abort" or "file-renew", CanRenew: false, Url: null, File: null } => true,
            _ => false
        };

    // The native host reads only this part of the settings without launching the desktop.
    // Cannot read the rules? Leave downloads in the browser.
    public static FileCaptureRules Read(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "settings.json");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 1024 * 1024) return new(false);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return new(false);
            if (!json.RootElement.TryGetProperty("fileCapture", out var item)) return new();
            var rules = item.Deserialize<FileCaptureRules>(Json);
            if (rules is not null && Parse(rules.Enabled, rules.Extensions, rules.Sites, out _) is { } parsed)
                return parsed;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or UriFormatException) { }
        return new(false);
    }
}
