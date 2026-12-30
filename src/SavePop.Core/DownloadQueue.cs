using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static SavePop.Protocol.BridgeFrames;

namespace SavePop.Core;

public sealed record DownloadRequest(string Url, string? Title = null, string? AudioFormat = null)
{
    public bool VideoOnly { get; init; }
    public bool TikTokSound { get; init; }
    internal Protocol.TikTokSoundHint? SoundHint { get; init; }
}

public sealed record BridgeReply(bool Ok, string? Error = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileState { get; init; }
}

public sealed record DownloadPreferences(string DownloadsDirectory, int? MaximumVideoHeight = null,
    int MaximumConcurrentDownloads = 1)
{
    // A retry must keep its original destination even after a plugin is removed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginFolder { get; init; }
    // Per-task, never a global preference. Missing in all existing MP4 records.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioFormat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VideoOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TikTokSound { get; init; }
}

public enum DownloadStatus { Queued, Preparing, Downloading, Completed, Failed, Merging, Canceled, Canceling }

public sealed record DownloadState(
    Guid Id, string Url, string Title, DownloadStatus Status, double? Percent,
    string? Detail, string? FilePath, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null,
    [property: JsonIgnore] double? BytesPerSecond = null,
    [property: JsonIgnore] TimeSpan? EstimatedRemaining = null,
    [property: JsonIgnore] bool CanRetry = false,
    string? RetryUrl = null, DownloadPreferences? Preferences = null, bool RequiresYouTubeSignIn = false)
{
    // Only the desktop can select a completed row. Never accept a local path from the browser.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceVideoId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PostSelection? Media { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Protocol.BrowserFile? File { get; init; }
    // Present only until the desktop records a final outcome. Bind a crash
    // recovery to the original Edge transfer without storing its signed URL.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HandoffProof { get; init; }
}

internal sealed record DownloadProgress(DownloadStatus Status, double? Percent = null,
    double? BytesPerSecond = null, TimeSpan? EstimatedRemaining = null, string? Detail = null,
    long? TotalBytes = null);

public sealed class DownloadQueue : IAsyncDisposable
{
    private sealed class Job(Guid id, Uri source, string key, DownloadPreferences preferences)
    {
        public Guid Id { get; } = id;
        public Uri Source { get; } = source;
        public string Key { get; } = key;
        public DownloadPreferences Preferences { get; } = preferences;
        // Only the explicitly selected jobs share this in-memory snapshot. Never serialized.
        public YouTubeSession.Selection? YouTubeLogin { get; init; }
        public string? LocalVideo { get; init; }
        public PostSelection? Selection { get; init; }
        public PostMedia? Media { get; init; }
        public Protocol.BrowserFile? File { get; init; }
        public string? FileKey { get; init; }
        public bool CanRenew { get; init; }
        public bool RecoverCheckpoint { get; init; }
        public Uri? RenewedSource { get; set; }
        public FileRenewal? Renewal { get; set; }
        public TikTokSound? PageSound { get; init; }
        public CancellationTokenSource Stop { get; } = new();
        public LinkedListNode<Job>? PendingNode { get; set; }
        public Task? Execution { get; set; }
        public Task? Cancellation { get; set; }
        public bool UserCanceled { get; set; }
        public TaskCompletionSource<BridgeReply>? Removal { get; set; }
    }

    private sealed record FileRenewal(Uri Expired, TaskCompletionSource<Uri?> Result);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private readonly Dictionary<Guid, DownloadState> history;
    private readonly Dictionary<Guid, Job> active = new();
    private readonly Dictionary<Guid, Uri> retrySources = new();
    private readonly Queue<Guid> removedFiles = new();
    private readonly Queue<(long At, string Key)> recentHandoffs = new();
    private static readonly TimeSpan HandoffWindow = TimeSpan.FromSeconds(5);
    private readonly HashSet<string> activeSources = new(StringComparer.Ordinal);
    private readonly LinkedList<Job> pending = new();
    private readonly string historyPath;
    private readonly VideoDownloader downloader;
    private readonly PostReader posts;
    private DownloadPreferences preferences;
    private Guid[]? orderedIds;
    private string? recoveryWarning;
    private string? saveWarning;
    private bool historyUnreadable;
    private bool protectDamagedHistory;
    private int running;
    private bool updating;
    private bool closing;
    private Task? shutdown;

    public DownloadQueue(string workspaceDirectory, string downloadsDirectory, string toolsDirectory)
        : this(workspaceDirectory, downloadsDirectory, toolsDirectory, new PostNetwork()) { }

    internal DownloadQueue(string workspaceDirectory, string downloadsDirectory, string toolsDirectory, PostNetwork network)
    {
        Directory.CreateDirectory(workspaceDirectory);
        historyPath = Path.Combine(workspaceDirectory, "downloads.json");
        Plugins = new DownloadPlugins(workspaceDirectory);
        downloader = new VideoDownloader(toolsDirectory, network);
        posts = new PostReader(downloader, network);
        preferences = new DownloadPreferences(Path.GetFullPath(downloadsDirectory));
        history = LoadHistory();
    }

    public DownloadPlugins Plugins { get; }
    public event Action? Changed;

    public string? HistoryWarning
    {
        get { lock (gate) return saveWarning ?? recoveryWarning; }
    }

    private void NotifyChanged()
    {
        // A closed window or another observer must not interrupt a download or its persistence.
        foreach (var observer in Delegate.EnumerateInvocationList(Changed))
        {
            try { observer(); }
            catch (Exception error) { Debug.WriteLine($"SavePop queue observer: {error.GetType().Name}"); }
        }
    }

    public void UpdatePreferences(DownloadPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentException.ThrowIfNullOrWhiteSpace(preferences.DownloadsDirectory);
        if (preferences.MaximumVideoHeight is not (null or 720 or 1080))
            throw new ArgumentOutOfRangeException(nameof(preferences), "画质上限须为 720p、1080p 或无限制。");
        if (preferences.MaximumConcurrentDownloads is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(preferences), "同时下载数须介于 1 和 3。");

        var downloadsDirectory = Path.GetFullPath(preferences.DownloadsDirectory);
        lock (gate)
        {
            this.preferences = preferences with
            {
                DownloadsDirectory = downloadsDirectory,
                PluginFolder = null,
                AudioFormat = null,
                VideoOnly = false,
                TikTokSound = false
            };
            StartPendingJobs();
        }
    }

    public IReadOnlyList<DownloadState> Snapshot()
    {
        lock (gate)
        {
            // Progress notifications change the row data, but not the ordering.
            orderedIds ??= history.Values
                .OrderByDescending(item => item.CompletedAt ?? item.CreatedAt)
                .Select(row => row.Id)
                .ToArray();
            var snapshot = new DownloadState[orderedIds.Length];
            for (int i = 0; i < orderedIds.Length; i++)
            {
                var row = history[orderedIds[i]];
                // A local extraction cannot be retried from its URL once the source row is gone.
                snapshot[i] = row.CanRetry && row.SourceVideoId is { } source && !history.ContainsKey(source)
                    ? row with { CanRetry = false, Detail = "原视频记录已删除，无法重试提取音频。" }
                    : row;
            }
            return snapshot;
        }
    }

    public bool TryBeginClose(bool interruptActiveDownloads)
    {
        lock (gate)
        {
            if (active.Count != 0 && !interruptActiveDownloads)
                return false;
            closing = true;
            return true;
        }
    }

    public void EndClose()
    {
        lock (gate)
        {
            closing = false;
            StartPendingJobs();
        }
    }

    public bool TryBeginUpdate()
    {
        lock (gate)
        {
            if (updating || closing || shutdown is not null || active.Count != 0)
                return false;
            updating = true;
            return true;
        }
    }

    public void EndUpdate()
    {
        lock (gate)
            updating = false;
    }

    // Reuse the queue's strict BV/av and part validation. No tracking parameters reach the extractor.
    public static Uri? BilibiliVideoOnlyUrl(string? address)
    {
        if (ReadSource(address) is not { IsDefaultPort: true } source ||
            source.Host is not ("bilibili.com" or "www.bilibili.com" or "m.bilibili.com") ||
            !source.AbsolutePath.StartsWith("/video/", StringComparison.OrdinalIgnoreCase) ||
            GetSafeRetryUrl(source) is not { } safe)
            return null;
        var video = new UriBuilder(safe) { Scheme = "https", Host = "www.bilibili.com", Port = -1 };
        if (video.Query.Length == 0 && ReadQueryValue(source, "page") is { } part)
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var page) || page < 1) return null;
            video.Query = FormattableString.Invariant($"p={page}");
        }
        return video.Uri;
    }

    public Task<BridgeReply> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadSource(request.Url) is not { } source)
            return Task.FromResult(new BridgeReply(false, "视频地址无效。"));
        if (request.VideoOnly)
        {
            if (request.AudioFormat is not null || request.TikTokSound || request.SoundHint is not null ||
                BilibiliVideoOnlyUrl(request.Url) is not { } watch)
                return Task.FromResult(new BridgeReply(false, "仅视频下载需要 B 站 BV 或 av 视频详情页链接。"));
            source = watch;
        }
        TikTokSound? pageSound = null;
        if (request.TikTokSound)
        {
            if (request.AudioFormat != Protocol.AudioFormats.Original ||
                PostAddress.Parse(request.Url) is not { SupportsTikTokSound: true } post)
                return Task.FromResult(new BridgeReply(false, "请粘贴 TikTok 帖子链接下载配乐。"));
            source = post.Url;
            if (request.SoundHint is { } hint)
            {
                try { pageSound = PostParser.ValidateSound(post, hint); }
                catch (DownloadException error) { return Task.FromResult(new BridgeReply(false, error.Message)); }
            }
        }

        var id = Guid.NewGuid();
        var title = CleanTitle(request.Title, source.Host);
        var retryUrl = GetSafeRetryUrl(source);
        return ScheduleAsync(() =>
        {
            var selected = Plugins.Resolve(source, preferences, request.AudioFormat);
            if (selected is null) return AudioUnavailable();
            if (request.TikTokSound) selected = selected with { TikTokSound = true };
            if (request.VideoOnly) selected = selected with { VideoOnly = true };
            var row = new DownloadState(id, source.GetLeftPart(UriPartial.Path), title, DownloadStatus.Queued,
                null, null, null, DateTimeOffset.UtcNow, RetryUrl: retryUrl, Preferences: selected);
            return QueueJob(source, row, selected, pageSound: pageSound);
        }, cancellationToken);
    }

    internal Task<BridgeReply> EnqueueFileAsync(Guid id, string url, Protocol.BrowserFile file, CancellationToken token,
        bool canRenew = false, bool restore = false) =>
        ScheduleAsync(() =>
        {
            var prior = history.GetValueOrDefault(id);
            if (restore && (prior is null || prior.Status != DownloadStatus.Failed || active.ContainsKey(id)))
                return FileStatus(id);
            if (id == Guid.Empty || ReadSource(url) is not { } source ||
                !FileCaptureRules.Read(Path.GetDirectoryName(historyPath)!).Accepts(file))
                return new(false, "此文件不在接管范围内。") { FileState = "declined" };
            if (!restore && (prior is not null || removedFiles.Contains(id)))
                return new(false, "此接管请求已处理。");
            string proof = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id:N}|{source.AbsoluteUri}")));
            if (restore && (prior!.File != file || prior.HandoffProof != proof || !HasFileCheckpoint(prior)))
                return new(false, "无法确认原下载或断点。") { FileState = "declined" };

            string key = BrowserFileDownloader.TransferKey(source, file);
            foreach (var current in active.Values)
            {
                if (current.UserCanceled || current.FileKey != key) continue;
                // A real click can arrive just as the worker is recovering.
                // Deliver it to the waiting job, never create a second writer.
                if (current.Renewal is { } renewal && BrowserFileDownloader.SameResource(renewal.Expired, source))
                    renewal.Result.TrySetResult(source);
                RememberStoppedFile(id);
                return new(true) { FileState = "duplicate" };
            }

            // Edge can create another ID after the original has already stopped.
            // Check after live renewals and never extend the window on a duplicate.
            while (recentHandoffs.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.At) >= HandoffWindow)
                recentHandoffs.Dequeue();
            if (!restore && recentHandoffs.Any(entry => entry.Key == key))
            {
                RememberStoppedFile(id);
                return new(true) { FileState = "duplicate" };
            }

            // Expiring parameters and opaque download endpoints belong only to this process.
            string? retry = FileRetryUrl(source, file);
            var selected = prior?.Preferences ?? new DownloadPreferences(preferences.DownloadsDirectory,
                MaximumConcurrentDownloads: preferences.MaximumConcurrentDownloads);
            var row = new DownloadState(id, retry ?? source.GetLeftPart(UriPartial.Authority) + "/",
                file.Name, DownloadStatus.Queued, null, null, null, prior?.CreatedAt ?? DateTimeOffset.UtcNow,
                RetryUrl: retry, Preferences: selected)
            { File = file, HandoffProof = proof };
            var reply = QueueJob(source, row, selected, canRenew: canRenew, recoverCheckpoint: restore);
            if (reply.Ok && !restore)
            {
                recentHandoffs.Enqueue((Stopwatch.GetTimestamp(), key));
                if (recentHandoffs.Count > 128) recentHandoffs.Dequeue();
            }
            return reply with { FileState = reply.Ok ? "running" : "declined" };
        }, token);

    private static bool HasFileCheckpoint(DownloadState row)
    {
        if (row.HandoffProof is not { Length: 64 } || row.Preferences is not { } saved || row.File is null) return false;
        try
        {
            return SavePopStorage.ExistingDirectWork(saved, row.Id) is { } work && Mp4ResumeCheckpoint.SavedBytes(work) > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static string? FileRetryUrl(Uri source, Protocol.BrowserFile file) =>
        source.Query.Length == 0 && FileCaptureRules.ValidFile(file) &&
            source.AbsolutePath.EndsWith(Path.GetExtension(file.Name), StringComparison.OrdinalIgnoreCase)
            ? source.AbsoluteUri : null;

    internal BridgeReply FileStatus(Guid id)
    {
        DownloadState? row;
        lock (gate)
        {
            if (historyUnreadable) return new(false, "暂时无法确认下载记录。");
            if (!history.TryGetValue(id, out row) || row.File is null)
                return new(true) { FileState = removedFiles.Contains(id) ? "canceled" : "missing" };
            if (active.TryGetValue(id, out var job) && !job.UserCanceled &&
                job.Renewal is { Result.Task.IsCompleted: false })
                return new(true) { FileState = "renew" };
        }
        // Only acknowledge an actual published file. Never expose a local path to the extension.
        var state = row.Status switch
        {
            DownloadStatus.Completed => HasPublishedFile(row.FilePath, row.File.Bytes) ? "completed" : "failed",
            DownloadStatus.Failed => HasFileCheckpoint(row) ? "restore" : "failed",
            DownloadStatus.Canceled or DownloadStatus.Canceling => "canceled",
            _ => "running"
        };
        return new(true) { FileState = state };
    }

    private async Task<Uri?> WaitForFileLinkAsync(Job job, Uri expired, CancellationToken token)
    {
        var pendingLink = new FileRenewal(expired, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (gate) job.Renewal = pendingLink;
        try
        {
            // The page can acknowledge a click even when Edge never creates a new download.
            // Don't prompt for a second click during a normal, quick automatic renewal.
            var response = pendingLink.Result.Task.WaitAsync(TimeSpan.FromSeconds(90), token);
            await Task.WhenAny(response, Task.Delay(TimeSpan.FromSeconds(8), token)).ConfigureAwait(false);
            if (!response.IsCompleted)
                Update(job, row => row with { Detail = "请回原页再点同一下载按钮" });
            var next = await response.ConfigureAwait(false);
            if (next is not null) job.RenewedSource = next;
            return next;
        }
        catch (TimeoutException) { return null; }
        finally { lock (gate) job.Renewal = null; }
    }

    internal BridgeReply RenewFile(Guid id, string? url, Protocol.BrowserFile? file)
    {
        Uri? fresh = ReadSource(url);
        if (url is not null && (fresh is null || file is null ||
            !FileCaptureRules.Read(Path.GetDirectoryName(historyPath)!).Accepts(file)))
            return new(false, "此文件已不在接管范围内。");
        lock (gate)
        {
            if (!active.TryGetValue(id, out var job) || job.UserCanceled || job.Stop.IsCancellationRequested ||
                job.Renewal is not { } pendingLink || (fresh is not null &&
                    (file != job.File || !BrowserFileDownloader.SameResource(pendingLink.Expired, fresh))) ||
                !pendingLink.Result.TrySetResult(fresh))
                return new(false, "此任务不接受该续传链接。");
            return new(true) { FileState = "running" };
        }
    }

    private static bool HasPublishedFile(string? path, long size)
    {
        try
        {
            return path is not null && new FileInfo(path) is { Exists: true, Length: > 0 } info &&
                (size == 0 || size == info.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static BridgeReply AudioUnavailable() =>
        new(false, "此音频格式未启用，请在 SavePop 的「插件」中开启「音频提取」。");

    public Task<PostCatalog> InspectPostAsync(PostAddress post, IReadOnlyList<Protocol.PostHint>? hints = null,
        CancellationToken cancellationToken = default) => posts.InspectAsync(post, hints, cancellationToken);

    public Task<byte[]?> PostPreviewAsync(PostMedia item, CancellationToken cancellationToken = default) =>
        posts.PreviewAsync(item, cancellationToken);

    // A selection is admitted in one durable write. No job starts on a partial or rejected batch.
    public Task<BridgeReply> EnqueuePostAsync(IReadOnlyList<PostMedia> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count is 0 or > PostAddress.Limit)
            return Task.FromResult(new BridgeReply(false, "请先选择要下载的媒体。"));
        var selection = items.ToArray();
        return ScheduleAsync(() =>
        {
            if (CheckReady() is { } error) return error;
            var source = selection[0].Post.Url;
            var selected = Plugins.Apply(source, preferences);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in selection)
            {
                string key = PostKey(item.Selection);
                if (!item.Selection.Valid || item.Post.Url != source || !keys.Add(key))
                    return new(false, "所选媒体重复或不属于同一帖子。");
                if (activeSources.Contains(key))
                    return new(false, $"第 {item.Number} 项已在队列中，请取消勾选该项再试。");
            }
            var rows = selection.Select(item => new DownloadState(Guid.NewGuid(), source.GetLeftPart(UriPartial.Path),
                item.Title, DownloadStatus.Queued, null, null, null, DateTimeOffset.UtcNow,
                RetryUrl: GetSafeRetryUrl(source), Preferences: selected)
            { Media = item.Selection }).ToArray();
            foreach (var row in rows) history.Add(row.Id, row);
            try { SaveHistory(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var row in rows) history.Remove(row.Id);
                return new(false, "无法保存下载记录，所选项目均未添加。请检查权限和磁盘空间。");
            }
            for (int i = 0; i < rows.Length; i++)
            {
                var item = selection[i];
                AddJob(new Job(rows[i].Id, source, PostKey(item.Selection), selected)
                { Media = item, Selection = item.Selection });
            }
            StartPendingJobs();
            return new(true);
        }, cancellationToken);
    }

    private static string PostKey(PostSelection item) => $"post:{item.Key}";

    public Task<BridgeReply> ExtractAudioAsync(Guid videoId, string format, CancellationToken cancellationToken = default) =>
        ScheduleAsync(() =>
        {
            if (!Protocol.AudioFormats.IsSupported(format)) return AudioUnavailable();
            if (!history.TryGetValue(videoId, out var video) || !IsCompletedVideo(video) ||
                ReadSource(video.Url) is not { } source)
                return new BridgeReply(false, "请选择一条已完成的 MP4 视频。");
            var selected = Plugins.Resolve(source, preferences, format);
            if (selected is null) return AudioUnavailable();
            var row = new DownloadState(Guid.NewGuid(), video.Url, video.Title, DownloadStatus.Queued,
                null, null, null, DateTimeOffset.UtcNow, Preferences: selected)
            { SourceVideoId = videoId };
            return QueueJob(source, row, selected);
        }, cancellationToken);

    private static bool IsCompletedVideo(DownloadState video) =>
        video.Status == DownloadStatus.Completed && video.Preferences?.AudioFormat is null && video.Preferences?.VideoOnly != true &&
        video.SourceVideoId is null && video.File is null && video.FilePath is { } path &&
        path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    public Task<BridgeReply> RetryAsync(Guid id, CancellationToken cancellationToken = default) =>
        RetryCoreAsync(id, null, false, cancellationToken);

    public Task<BridgeReply> RetryYouTubeAsync(Guid id, string selectedFile, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(selectedFile)
            ? Task.FromResult(new BridgeReply(false, "请先选择 YouTube 登录文件。"))
            : RetryYouTubeSelectionAsync([id], selectedFile, cancellationToken);

    public static Uri? YouTubeVerificationUrl(DownloadState row) =>
        row is
        {
            CanRetry: true, RequiresYouTubeSignIn: true, Status: DownloadStatus.Failed,
            Media: null, SourceVideoId: null, File: null
        } && row.Preferences?.TikTokSound != true &&
        ReadSource(row.RetryUrl) is { } retry && IsYouTube(retry) &&
        GetSafeRetryUrl(retry) is { } watch && MatchesOriginalSource(ReadSource(row.Url), watch)
            ? new Uri(watch) : null;

    // Null explicitly means retry as a guest, even if another selection is currently signed in.
    public async Task<BridgeReply> RetryYouTubeSelectionAsync(IReadOnlyList<Guid> selection, string? selectedFile,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = selection.Distinct().ToArray();
        if (ids.Length == 0) return new(false, "请先勾选要重试的任务。");
        lock (gate)
        {
            if (ids.Any(id => !history.TryGetValue(id, out var row) || YouTubeVerificationUrl(row) is null))
                return new(false, "任务状态已变化，请重新选择需要验证的 YouTube 任务。");
        }
        YouTubeSession.Selection? login = null;
        if (selectedFile is not null)
        {
            try
            {
                login = await Task.Run(() => YouTubeSession.Read(selectedFile), cancellationToken).ConfigureAwait(false);
            }
            catch (DownloadException error) { return new(false, error.Message); }
        }
        int accepted = 0;
        string? firstError = null;
        foreach (var id in ids)
        {
            var result = await RetryCoreAsync(id, login, true, cancellationToken).ConfigureAwait(false);
            if (result.Ok) accepted++;
            else firstError ??= result.Error;
        }
        if (accepted == ids.Length) return new(true);
        return new(false, accepted == 0 ? firstError : $"已重试 {accepted}/{ids.Length} 项。{firstError}");
    }

    private Task<BridgeReply> RetryCoreAsync(Guid id, YouTubeSession.Selection? login, bool youtubeOnly,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ScheduleAsync(() =>
        {
            if (!history.TryGetValue(id, out var row) || !row.CanRetry ||
                (row.SourceVideoId is not null ? ReadSource(row.Url) :
                    retrySources.GetValueOrDefault(id) ?? ReadSource(row.RetryUrl)) is not { } source)
            {
                return new BridgeReply(false, "此任务无法重试，请从网页重新发起下载。");
            }

            if (youtubeOnly)
            {
                // Recheck under the queue lock. Never attach a session to the raw launch URL.
                if (YouTubeVerificationUrl(row) is not { } watch || GetSafeRetryUrl(source) != watch.AbsoluteUri)
                    return new BridgeReply(false, "此任务不支持 YouTube 登录重试。");
                source = watch;
            }
            var retryPreferences = row.Preferences ?? preferences;
            return QueueJob(source, row with
            {
                Status = DownloadStatus.Queued,
                Percent = null,
                Detail = null,
                FilePath = null,
                HandoffProof = null,
                CanRetry = false,
                RequiresYouTubeSignIn = false,
                CompletedAt = null,
                Preferences = retryPreferences
            }, retryPreferences, login);
        }, cancellationToken);
    }

    // Keep the durable write and the admission decision atomic, and off the WPF dispatcher.
    private Task<BridgeReply> ScheduleAsync(Func<BridgeReply> submit, CancellationToken token) =>
        Task.Run(() =>
        {
            BridgeReply reply;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                reply = submit();
            }
            if (reply.Ok)
                NotifyChanged();
            return reply;
        }, token);

    public BridgeReply Cancel(Guid id) => Cancel(id, fileOnly: false);

    internal BridgeReply Cancel(Guid id, bool fileOnly)
    {
        lock (gate)
        {
            if (!active.TryGetValue(id, out var job) || (fileOnly && job.File is null) ||
                job.UserCanceled || closing || shutdown is not null)
                return new(false, "此任务目前无法取消。");

            if (job.PendingNode is { } node)
            {
                DropPending(node);
                SetTerminalState(job, DownloadStatus.Canceled, "已取消下载。");
                PersistTerminalStates();
            }
            else
                CancelRunning(job);
        }
        NotifyChanged();
        return new(true);
    }

    private void DropPending(LinkedListNode<Job> node)
    {
        pending.Remove(node);
        RemoveActiveJob(node.Value);
        node.Value.Stop.Dispose();
    }

    private void CancelRunning(Job job)
    {
        job.UserCanceled = true;
        history[job.Id] = history[job.Id] with
        {
            Status = DownloadStatus.Canceling,
            Detail = "正在取消",
            HandoffProof = null,
            BytesPerSecond = null,
            EstimatedRemaining = null
        };
        job.Cancellation = job.Stop.CancelAsync();
        // A crash while the worker is unwinding must not revive an explicit cancellation.
        if (job.File is not null) PersistTerminalStates();
    }

    // Only the desktop can request removal. Never pass a downloaded file path to the delete operation.
    public async Task<BridgeReply> RemoveAsync(Guid id, bool cancelActive = false, CancellationToken cancellationToken = default)
    {
        Task<BridgeReply>? completion = null;
        DownloadState? removed = null;
        var result = await ScheduleAsync(() =>
        {
            if (CheckReady() is { } blocked) return blocked;
            active.TryGetValue(id, out var job);
            if (job?.Removal is null) removed = history.GetValueOrDefault(id);
            if (job is null) return RemoveRecord(id);
            if (!cancelActive) return new(false, "任务仍在进行，请先确认取消下载。");
            if (job.PendingNode is { } node)
            {
                var saved = RemoveRecord(id);
                if (saved.Ok) DropPending(node);
                return saved;
            }

            // Leave the row and slot in place while the worker can still report progress.
            job.Removal ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = job.Removal.Task;
            if (!job.UserCanceled) CancelRunning(job);
            return new(true);
        }, cancellationToken).ConfigureAwait(false);
        if (completion is not null) result = await completion.ConfigureAwait(false);
        // Only after the worker has stopped and the removal is durable. Never do disk cleanup under gate.
        if (result.Ok && removed is
            {
                Status: not DownloadStatus.Completed, FilePath: null,
                SourceVideoId: null, Media: null, Preferences: { } saved
            } &&
            (removed.File is not null || ReadSource(removed.Url) is { } source && DirectMp4Downloader.IsDirectLink(source)))
            await Task.Run(() => Mp4ResumeCheckpoint.RemoveForDeletedJob(saved, id)).ConfigureAwait(false);
        return result;
    }

    private BridgeReply RemoveRecord(Guid id)
    {
        if (!history.Remove(id, out var row)) return new(false, "此下载记录已不存在。");
        try
        {
            SaveHistory();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            history.Add(id, row);
            return new(false, "删除未保存，记录已保留。请检查目录权限和磁盘空间。");
        }
        orderedIds = null;
        retrySources.Remove(id);
        if (row.File is not null) RememberStoppedFile(id);
        return new(true);
    }

    // A lost acknowledgement after a duplicate or deletion must not restart Edge.
    private void RememberStoppedFile(Guid id)
    {
        removedFiles.Enqueue(id);
        if (removedFiles.Count > 128) removedFiles.Dequeue();
    }

    private BridgeReply? CheckReady()
    {
        if (closing || shutdown is not null)
            return new(false, "SavePop 正在关闭，请稍后重试。");
        if (historyUnreadable)
            return new(false, recoveryWarning);
        if (updating)
            return new(false, "SavePop 正在升级，请重启后重试。");
        return null;
    }

    // The caller holds gate until both the durable queue record and the live job are in place.
    private BridgeReply QueueJob(Uri source, DownloadState row, DownloadPreferences jobPreferences,
        YouTubeSession.Selection? youTubeLogin = null, TikTokSound? pageSound = null, bool canRenew = false,
        bool recoverCheckpoint = false)
    {
        if (CheckReady() is { } blocked) return blocked;
        string? localVideo = null;
        if (row.SourceVideoId is { } videoId)
        {
            if (jobPreferences.AudioFormat is null || !history.TryGetValue(videoId, out var video) ||
                !IsCompletedVideo(video) || video.Url != row.Url)
                return new(false, "找不到原视频的下载记录，请重新选择视频。");
            localVideo = video.FilePath;
        }
        if (row.Media is null && row.File is null && downloader.MissingTools(source, jobPreferences.AudioFormat,
            localVideo is not null, jobPreferences.TikTokSound, jobPreferences.VideoOnly) is { } error)
            return new(false, error);

        var key = row.SourceVideoId is { } localId ? $"local:{localId:N}" : row.RetryUrl ?? source.AbsoluteUri;
        if (row.Media is not null) key = PostKey(row.Media);
        if (row.File is not null) key = "file|" + source.AbsoluteUri;
        if (jobPreferences.AudioFormat is { } format) key = $"{format}|{key}";
        if (jobPreferences.VideoOnly) key = $"video-only|{key}";
        if (jobPreferences.TikTokSound) key = $"tiktok-sound|{key}";
        if (activeSources.Contains(key))
            return new(false, row.File is not null ? "此文件已在下载队列中。" :
                jobPreferences.VideoOnly ? "这条仅视频任务已在队列中。" :
                jobPreferences.AudioFormat is null ? "这条视频已在下载队列中。" : "此音频格式已在队列中。");

        var previous = history.GetValueOrDefault(row.Id);
        history[row.Id] = row;
        try
        {
            SaveHistory();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (previous is null)
                history.Remove(row.Id);
            else
                history[row.Id] = previous;
            return new(false, "下载记录写入失败，请检查权限和可用磁盘空间。");
        }

        var job = new Job(row.Id, source, key, jobPreferences)
        {
            YouTubeLogin = youTubeLogin,
            PageSound = pageSound,
            LocalVideo = localVideo,
            Selection = row.Media,
            File = row.File,
            FileKey = row.File is null ? null : BrowserFileDownloader.TransferKey(source, row.File),
            CanRenew = canRenew,
            RecoverCheckpoint = recoverCheckpoint
        };
        AddJob(job);
        StartPendingJobs();
        return new(true);
    }

    private void AddJob(Job job)
    {
        orderedIds = null;
        active.Add(job.Id, job);
        activeSources.Add(job.Key);
        job.PendingNode = pending.AddLast(job);
    }

    private void StartPendingJobs()
    {
        while (!closing && shutdown is null && running < preferences.MaximumConcurrentDownloads &&
            pending.First is { } next)
        {
            var job = next.Value;
            pending.RemoveFirst();
            job.PendingNode = null;
            running++;
            job.Execution = Task.Run(() => RunAsync(job));
        }
    }

    private Guid? PreviousFile(Job job)
    {
        if (job.File is not { Bytes: > 0 } file || job.Source.Query.Length == 0) return null;
        var origin = job.Source.GetLeftPart(UriPartial.Authority) + "/";
        lock (gate)
        {
            return history.Values.Where(row => row.Status == DownloadStatus.Failed && row.File == file &&
                row.Url == origin && row.RetryUrl is null && row.Preferences?.DownloadsDirectory == job.Preferences.DownloadsDirectory &&
                !active.ContainsKey(row.Id)).MaxBy(row => row.CreatedAt)?.Id;
        }
    }

    private async Task RunAsync(Job job)
    {
        string? result = null;
        string? error = null;
        bool requiresYouTubeSignIn = false;
        try
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            string preparing = job.File is not null ? "正在连接文件服务器" :
                job.YouTubeLogin is not null ? "正在使用本次 YouTube 登录信息" :
                job.Selection is not null ? "正在读取所选媒体" :
                job.Preferences.VideoOnly ? "正在查找 B 站视频轨" :
                job.PageSound is not null ? "正在读取 Edge 页面配乐" :
                job.Preferences.TikTokSound ? "正在查找 TikTok 配乐" :
                job.Preferences.AudioFormat is null && PostAddress.Reddit(job.Source) is not null ? "正在读取 Reddit 媒体" :
                job.Preferences.AudioFormat is null ? "正在解析视频" :
                job.LocalVideo is null ? "正在查找音轨" : "正在读取本地音轨";
            Update(job, item => item with { Status = DownloadStatus.Preparing, Detail = preparing });
            var media = job.Media;
            if (media is null && job.Selection is { } selected)
                media = await posts.ResolveAsync(job.Source, selected, job.Stop.Token).ConfigureAwait(false);
            void Report(DownloadProgress progress) => Update(job, item => item with
            {
                Status = progress.Status,
                Percent = progress.Percent is { } percent && double.IsFinite(percent)
                        ? Math.Clamp(percent, 0, 100) : null,
                Detail = progress.Detail ?? progress.Status switch
                {
                    DownloadStatus.Preparing => preparing,
                    DownloadStatus.Merging => "正在合并音视频",
                    _ => "正在下载"
                },
                BytesPerSecond = progress.BytesPerSecond,
                EstimatedRemaining = progress.EstimatedRemaining
            });
            result = job.File is { } file
                ? await BrowserFileDownloader.DownloadAsync(job.Source, job.Id, job.Preferences,
                    file, Report, job.Stop.Token,
                    job.CanRenew ? (expired, token) => WaitForFileLinkAsync(job, expired, token) : null,
                    job.RecoverCheckpoint ? null : PreviousFile(job), job.RecoverCheckpoint).ConfigureAwait(false)
                : await downloader.DownloadAsync(job.Source, job.Id, job.Preferences,
                    title => Update(job, item => item with { Title = CleanTitle(title, job.Source.Host) }),
                    Report, job.Stop.Token, job.YouTubeLogin, job.LocalVideo, media, job.PageSound).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Stop.IsCancellationRequested)
        {
            error = "应用已关闭，下载已中断。";
        }
        catch (DownloadException exception)
        {
            error = exception.Message;
            requiresYouTubeSignIn = exception.RequiresYouTubeSignIn && IsYouTube(job.Source);
        }
        catch (UnauthorizedAccessException)
        {
            error = "无法写入下载目录，请检查目录权限。";
        }
        catch (IOException)
        {
            error = "文件保存失败，请检查下载目录和磁盘空间。";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            error = "视频工具无法启动，请检查 yt-dlp 和 FFmpeg。";
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"SavePop download failed: {exception.GetType().Name}");
            error = "下载遇到意外错误，请重试。";
        }

        Task? cancellation;
        lock (gate)
        {
            cancellation = job.Cancellation;
            if (result is not null)
                SetTerminalState(job, DownloadStatus.Completed, filePath: result);
            else if (job.UserCanceled)
                SetTerminalState(job, DownloadStatus.Canceled, "已取消下载。");
            else
                SetTerminalState(job, DownloadStatus.Failed, error ?? "下载失败，请重试。",
                    requiresYouTubeSignIn: requiresYouTubeSignIn);

            var removal = job.Removal is null ? null : RemoveRecord(job.Id);
            if (removal is not { Ok: true }) PersistTerminalStates();
            RemoveActiveJob(job);
            running--;
            StartPendingJobs();
            if (removal is not null) job.Removal!.SetResult(removal);
        }

        try
        {
            if (cancellation is not null)
                await cancellation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"SavePop cancellation callback failed: {exception.GetType().Name}");
        }
        finally
        {
            job.Stop.Dispose();
            NotifyChanged();
        }
    }

    private void RemoveActiveJob(Job job)
    {
        active.Remove(job.Id);
        activeSources.Remove(job.Key);
    }

    private void SetTerminalState(Job job, DownloadStatus status, string? detail = null, string? filePath = null,
        bool requiresYouTubeSignIn = false)
    {
        bool completed = status == DownloadStatus.Completed;
        if (completed)
        {
            orderedIds = null;
            retrySources.Remove(job.Id);
        }
        else
            retrySources[job.Id] = job.RenewedSource ?? job.Source;

        history[job.Id] = history[job.Id] with
        {
            Status = status,
            Detail = detail,
            FilePath = filePath,
            HandoffProof = null,
            RequiresYouTubeSignIn = requiresYouTubeSignIn,
            Percent = completed ? 100 : null,
            CompletedAt = completed ? DateTimeOffset.UtcNow : null,
            BytesPerSecond = null,
            EstimatedRemaining = null,
            CanRetry = !completed
        };
    }

    private void Update(Job job, Func<DownloadState, DownloadState> update)
    {
        lock (gate)
        {
            if (job.Stop.IsCancellationRequested)
                return;
            var previous = history[job.Id];
            var next = update(previous);
            if (next == previous)
                return;
            history[job.Id] = next;
        }
        NotifyChanged();
    }

    private void PersistTerminalStates()
    {
        try { SaveHistory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            saveWarning = "最近的下载状态未能保存，请检查磁盘空间和写入权限。";
        }
    }

    private Dictionary<Guid, DownloadState> LoadHistory()
    {
        var rows = new Dictionary<Guid, DownloadState>();
        try
        {
            if (ReadHistory(historyPath, rows))
                return rows;
        }
        catch (FileNotFoundException) { return rows; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            historyUnreadable = true;
            recoveryWarning = "暂时无法读取下载记录。请检查文件权限，关闭占用记录的程序后重启 SavePop。";
            return new();
        }

        // Keep the original untouched until the next successful atomic write. Prefer newer rows.
        protectDamagedHistory = true;
        try { ReadHistory(historyPath + ".bak", rows); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        recoveryWarning = rows.Count == 0
            ? "下载记录已损坏，原件已保留。已下载的文件不受影响。"
            : "下载记录有损坏，已恢复可读取的记录并保留原件。";
        return rows;
    }

    private bool ReadHistory(string path, Dictionary<Guid, DownloadState> rows)
    {
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        var reader = new Utf8JsonReader(bytes.StartsWith(System.Text.Encoding.UTF8.Preamble) ? bytes[3..] : bytes);
        bool healthy = true;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    return !reader.Read() && healthy;
                // Parse the whole entry before deserializing it so one invalid field does not
                // prevent recovery of later entries. A truncated file still yields its prefix.
                using var entry = JsonDocument.ParseValue(ref reader);
                try
                {
                    if (entry.Deserialize<DownloadState>(Json) is not { } row ||
                        row.Id == Guid.Empty || !Enum.IsDefined(row.Status) ||
                        !rows.TryAdd(row.Id, RestoreRow(row, ref healthy)))
                    {
                        healthy = false;
                    }
                }
                catch (JsonException) { healthy = false; }
            }
        }
        catch (JsonException) { return false; }
        return false;
    }

    private DownloadState RestoreRow(DownloadState row, ref bool healthy)
    {
        var source = ReadSource(row.Url);
        var retry = ReadSource(row.RetryUrl);
        var retryUrl = row.File is { } captured ? (retry is not null ? FileRetryUrl(retry, captured) : null)
            : retry is not null ? GetSafeRetryUrl(retry)
            : row.Preferences is null && source is not null ? GetSafeRetryUrl(source, legacy: true) : null;
        if (row.RetryUrl is not null && (retryUrl is null || !MatchesOriginalSource(source, retryUrl)))
        {
            // Missing metadata identifies legacy records. Never infer a retry from a damaged new record.
            row = row with { Preferences = row.Preferences ?? preferences };
            retryUrl = null;
            healthy = false;
        }
        bool local = row.SourceVideoId.HasValue;
        bool validLocal = local && row.SourceVideoId != Guid.Empty && row.SourceVideoId != row.Id &&
            row.Preferences?.AudioFormat is not null && source is not null && row.RetryUrl is null;
        if (row.File is { } file && (!FileCaptureRules.ValidFile(file) || source is null || local ||
            row.Media is not null || row.Preferences is not { AudioFormat: null, PluginFolder: null, VideoOnly: false, TikTokSound: false }) ||
            row.Media is { } media && (!media.Valid || local || row.Preferences is not { AudioFormat: null } ||
            PostAddress.Parse(row.Url) is null) || (local && !validLocal) || row.Preferences is { } saved &&
            (saved.MaximumVideoHeight is not (null or 720 or 1080) ||
             saved.MaximumConcurrentDownloads is < 1 or > 3 ||
             (saved.AudioFormat is not null && !Protocol.AudioFormats.IsSupported(saved.AudioFormat)) ||
             (saved.VideoOnly && (local || row.Media is not null || saved.AudioFormat is not null || saved.TikTokSound ||
                BilibiliVideoOnlyUrl(retryUrl) is null)) ||
             (saved.TikTokSound && (local || saved.AudioFormat != Protocol.AudioFormats.Original ||
                PostAddress.Parse(row.Url) is not { SupportsTikTokSound: true })) ||
             (saved.PluginFolder is not null && !DownloadPlugin.IsSafeFolder(saved.PluginFolder)) ||
             !ValidPath(saved.DownloadsDirectory)))
        {
            // Do not silently redirect a retry to another folder when the original path is damaged.
            row = row with { Preferences = preferences, SourceVideoId = null, Media = null, File = null };
            validLocal = false;
            retryUrl = null;
            healthy = false;
        }
        bool completed = row.Status == DownloadStatus.Completed;
        bool redditGif = row.Media is null && row.Preferences is { AudioFormat: null } && !local &&
            row.FilePath?.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) == true && PostAddress.Reddit(source) is not null;
        if (row.FilePath is not null && (!ValidPath(row.FilePath) || (row.File is not null
            ? !row.FilePath.EndsWith(Path.GetExtension(row.File.Name), StringComparison.OrdinalIgnoreCase)
            : !redditGif && !(row.Media?.Matches(row.FilePath) ?? AudioExtractor.MatchesOutput(row.FilePath, row.Preferences?.AudioFormat)))))
        {
            healthy = false;
            row = row with { FilePath = null };
        }
        if (row.Status == DownloadStatus.Canceling && row.File is not null)
            row = row with { Status = DownloadStatus.Canceled, HandoffProof = null, Detail = "已取消下载。" };
        else if (row.Status is DownloadStatus.Queued or DownloadStatus.Preparing or DownloadStatus.Downloading
            or DownloadStatus.Merging or DownloadStatus.Canceling)
        {
            row = row with
            {
                Status = DownloadStatus.Failed,
                Percent = null,
                Detail = HasFileCheckpoint(row) ? "已保留断点，请打开 Edge 以恢复原下载。" :
                    retryUrl is not null || validLocal ? "上次任务中断，可以重试。" : "上次下载中断，请从网页重新发起。"
            };
        }
        return row with
        {
            Url = source?.GetLeftPart(UriPartial.Path) ?? "",
            Title = row.File?.Name ?? CleanTitle(row.Title, source?.Host ?? "视频"),
            Percent = completed ? 100 : null,
            CompletedAt = completed ? row.CompletedAt : null,
            FilePath = completed ? row.FilePath : null,
            RetryUrl = retryUrl,
            RequiresYouTubeSignIn = row.RequiresYouTubeSignIn && source is not null && IsYouTube(source) && retryUrl is not null,
            CanRetry = (retryUrl is not null || validLocal) && row.Status is DownloadStatus.Failed or DownloadStatus.Canceled
        };
    }

    private static bool MatchesOriginalSource(Uri? source, string retryUrl)
    {
        if (source is null || ReadSource(retryUrl) is not { } retry)
            return false;
        if (source.GetLeftPart(UriPartial.Path) == retry.GetLeftPart(UriPartial.Path))
            return true;
        // YouTube retry links are canonicalized; stored display paths intentionally omit ?v=.
        return IsYouTube(source) && IsYouTube(retry) &&
            (source.AbsolutePath.TrimEnd('/') == "/watch" || GetSafeRetryUrl(source) == retryUrl);
    }

    private static bool IsYouTube(Uri source) => source.IsDefaultPort &&
        source.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com"
            or "youtube-nocookie.com" or "www.youtube-nocookie.com" or "youtu.be";

    private static bool ValidPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return false;
        try
        {
            _ = Path.GetFullPath(path);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? GetSafeRetryUrl(Uri source, bool legacy = false)
    {
        // Keeping the pathname for display is separate from deciding whether it identifies a retryable video.
        string path = source.AbsolutePath.TrimEnd('/');
        string baseUrl = source.GetLeftPart(UriPartial.Path);
        if (source.IsDefaultPort)
        {
            if (PostAddress.Reddit(source) is { IsDirect: false }) return baseUrl;
            if (IsYouTube(source))
            {
                return YouTubeId(source) is { } id ? $"https://www.youtube.com/watch?v={id}" : null;
            }

            if (source.Host is "bilibili.com" or "www.bilibili.com" or "m.bilibili.com" &&
                path.StartsWith("/video/", StringComparison.OrdinalIgnoreCase))
            {
                string id = path["/video/".Length..];
                if (!(id.StartsWith("BV", StringComparison.Ordinal) && id.Length == 12 && id.All(char.IsAsciiLetterOrDigit)
                    || id.StartsWith("av", StringComparison.OrdinalIgnoreCase) && id.Length > 2 && id[2..].All(char.IsAsciiDigit)))
                {
                    return null;
                }

                var part = ReadQueryValue(source, "p");
                if (part is null)
                    return baseUrl;
                return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page > 0
                    ? FormattableString.Invariant($"{baseUrl}?p={page}") : null;
            }
        }

        return source.Query.Length == 0 && path.Length != 0 &&
            (!legacy || DirectMp4Downloader.IsDirectLink(source)) ? baseUrl : null;
    }

    internal static string? YouTubeId(Uri source)
    {
        if (!IsYouTube(source) || source.UserInfo.Length != 0 || source.Scheme is not ("https" or "http")) return null;
        var id = ReadYouTubeVideoId(source, source.AbsolutePath.TrimEnd('/'));
        return Protocol.EdgeVideoQuery.ValidId(id) ? id : null;
    }

    public static Task PauseEdgeForUpdateAsync() => EdgeYouTube.PauseForUpdateAsync();

    private static string? ReadYouTubeVideoId(Uri source, string path)
    {
        if (source.Host == "youtu.be")
            return path.TrimStart('/');
        if (path == "/watch")
            return ReadQueryValue(source, "v");

        var segments = path.Split('/');
        return segments is ["", "shorts" or "live" or "embed", var id] ? id : null;
    }

    private static string? ReadQueryValue(Uri source, string name)
    {
        string? found = null;
        foreach (var field in source.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = field.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0]) != name)
                continue;
            if (found is not null)
                return "";
            found = pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
        }
        return found;
    }

    private void SaveHistory()
    {
        var temporary = $"{historyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, history.Values, Json);
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(historyPath))
            {
                string backup = protectDamagedHistory
                    ? $"{historyPath}.damaged-{Guid.NewGuid():N}" : historyPath + ".bak";
                File.Replace(temporary, historyPath, backup);
            }
            else
                File.Move(temporary, historyPath);
            protectDamagedHistory = false;
            saveWarning = null;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string CleanTitle(string? title, string fallback)
    {
        // A browser can supply the complete signed media URL as its document title.
        if (string.IsNullOrWhiteSpace(title))
            return fallback;
        title = title.Trim();
        if (title.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return fallback;
        var clean = new string(title.Where(c => !char.IsControl(c)).Take(200).ToArray());
        if (clean.Length != 0 && char.IsHighSurrogate(clean[^1]))
            clean = clean[..^1];
        return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
    }

    public ValueTask DisposeAsync()
    {
        Task completion;
        lock (gate)
        {
            if (shutdown is not null)
                return new(shutdown);

            var executions = new List<Task>(running);
            foreach (var job in active.Values)
            {
                if (job.Execution is not { } execution)
                    continue;
                job.Cancellation ??= job.Stop.CancelAsync();
                executions.Add(execution);
            }
            shutdown = completion = Task.WhenAll(executions);
            bool needsSave = pending.Count > 0 || saveWarning is not null;
            while (pending.First is { } node)
            {
                var job = node.Value;
                DropPending(node);
                SetTerminalState(job, DownloadStatus.Failed, "应用已关闭，下载已中断。");
            }
            if (needsSave)
                PersistTerminalStates();
        }
        NotifyChanged();
        return new(completion);
    }
}
