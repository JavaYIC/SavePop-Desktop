using System.IO;
using System.Text.Json;
using SavePop.Core;

namespace SavePop.App;

public sealed record SavePopSettings(
    string DownloadsDirectory, int? MaximumVideoHeight = null, bool CheckUpdatesAutomatically = true,
    int MaximumConcurrentDownloads = 1)
{
    public FileCaptureRules FileCapture { get; init; } = new();
}

public sealed class SavePopSettingsStore
{
    private sealed record Preferences(
        string? DownloadsDirectory = null, int? MaximumVideoHeight = null, bool CheckUpdatesAutomatically = true,
        int MaximumConcurrentDownloads = 1)
    {
        public FileCaptureRules FileCapture { get; init; } = new();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string settingsPath;
    private readonly string? directoryOverride;
    private Preferences saved;
    private bool protectOriginal;

    public string DefaultDownloadsDirectory { get; }
    public string? LoadWarning { get; private set; }
    public bool IsDownloadsDirectoryOverridden => directoryOverride is not null;
    public SavePopSettings Current { get; private set; }

    public SavePopSettingsStore(string workspaceDirectory, string defaultDownloadsDirectory, string? overrideDirectory = null)
    {
        Directory.CreateDirectory(workspaceDirectory);
        settingsPath = Path.Combine(workspaceDirectory, "settings.json");
        DefaultDownloadsDirectory = NormalizeDirectory(defaultDownloadsDirectory);
        directoryOverride = string.IsNullOrWhiteSpace(overrideDirectory)
            ? null : NormalizeDirectory(Path.GetFullPath(overrideDirectory));
        saved = Load();
        Current = EffectiveSettings(saved);
    }

    public void Save(SavePopSettings settings)
    {
        if (settings.MaximumVideoHeight is not (null or 720 or 1080))
            throw new ArgumentOutOfRangeException(nameof(settings));
        if (settings.MaximumConcurrentDownloads is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(settings));
        if (NormalizeCapture(settings.FileCapture) is not { } capture)
            throw new ArgumentException("文件接管设置无效。", nameof(settings));

        var directory = IsDownloadsDirectoryOverridden
            ? Current.DownloadsDirectory : NormalizeDirectory(settings.DownloadsDirectory);
        if (!string.Equals(directory, Current.DownloadsDirectory, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(directory);
            var testFile = Path.Combine(directory, ".savepop-write-" + Guid.NewGuid().ToString("N"));
            using var probe = new FileStream(testFile, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose);
        }

        var next = new Preferences(
            IsDownloadsDirectoryOverridden ? saved.DownloadsDirectory
                : string.Equals(directory, DefaultDownloadsDirectory, StringComparison.OrdinalIgnoreCase) ? null : directory,
            settings.MaximumVideoHeight, settings.CheckUpdatesAutomatically, settings.MaximumConcurrentDownloads)
        { FileCapture = capture };
        if (next == saved && !protectOriginal)
            return;

        string temporary = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next, Json));
            if (protectOriginal && File.Exists(settingsPath))
            {
                // A failed read must never silently replace the user's only copy.
                File.Replace(temporary, settingsPath, settingsPath + "." + Guid.NewGuid().ToString("N") + ".bak");
            }
            else
            {
                File.Move(temporary, settingsPath, overwrite: !protectOriginal);
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        saved = next;
        Current = EffectiveSettings(next);
        protectOriginal = false;
        LoadWarning = null;
    }

    private Preferences Load()
    {
        try
        {
            var preferences = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(settingsPath), Json)
                ?? throw new JsonException();
            string? directory = null;
            if (preferences.DownloadsDirectory is { } stored && Path.IsPathFullyQualified(stored))
            {
                try { directory = NormalizeDirectory(stored); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
            var capture = NormalizeCapture(preferences.FileCapture);
            var valid = preferences with
            {
                FileCapture = capture ?? new(false),
                DownloadsDirectory = directory,
                MaximumVideoHeight = preferences.MaximumVideoHeight is 720 or 1080
                    ? preferences.MaximumVideoHeight : null,
                MaximumConcurrentDownloads = preferences.MaximumConcurrentDownloads is >= 1 and <= 3
                    ? preferences.MaximumConcurrentDownloads : 1
            };
            if (capture is null || valid.MaximumConcurrentDownloads != preferences.MaximumConcurrentDownloads ||
                valid.MaximumVideoHeight != preferences.MaximumVideoHeight ||
                directory is null && preferences.DownloadsDirectory is not null)
            {
                protectOriginal = true;
                LoadWarning = capture is null ? "文件接管规则无效，已暂停接管。请检查设置。" :
                    "部分设置无效，已暂用默认值。请核对下载位置和画质。";
            }
            return valid;
        }
        catch (FileNotFoundException) { return new Preferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            protectOriginal = true;
            LoadWarning = "无法读取原设置，已暂停自动检查更新。请核对下载位置，保存时会备份原文件。";
            return new Preferences(CheckUpdatesAutomatically: false) { FileCapture = new(false) };
        }
    }

    private SavePopSettings EffectiveSettings(Preferences preferences) => new(
        directoryOverride ?? preferences.DownloadsDirectory ?? DefaultDownloadsDirectory,
        preferences.MaximumVideoHeight, preferences.CheckUpdatesAutomatically, preferences.MaximumConcurrentDownloads)
    { FileCapture = preferences.FileCapture };

    private static FileCaptureRules? NormalizeCapture(FileCaptureRules? capture) => capture is null ? null :
        FileCaptureRules.Parse(capture.Enabled, capture.Extensions, capture.Sites, out _);

    private static string NormalizeDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("请选择完整的下载文件夹路径。", nameof(directory));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }
}
