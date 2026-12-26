using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SavePop.Core;

// All fixture state and traffic stay inside this process's own directory and loopback listener.
var root = Directory.CreateTempSubdirectory("SavePop-queue-");
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
HttpClient.DefaultProxy = new WebProxy();
var origin = $"http://{listener.LocalEndpoint}";
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
try
{
    await StorageChecks.Run(root, Check);
    await PluginChecks.Run(root, origin, Check);
    await RecoverHistory();
    await InvalidHistory();
    await VideoOnlyHistory();
    await CheckShutdown();
    await ConcurrentWork();
    await CheckPersistence();
    await RemoveHistory();
    await RemoveActive();
}
finally
{
    root.Delete(recursive: true);
}

DownloadQueue Open(string directory) => new(directory, Path.Combine(directory, "target"), directory);
DownloadState Row(string name, DownloadStatus status = DownloadStatus.Failed) =>
    new(Guid.NewGuid(), origin + "/" + name + ".mp4", name, status, null, null, null, DateTimeOffset.UtcNow);

async Task RecoverHistory()
{
    var directory = root.CreateSubdirectory("recover").FullName;
    string path = Path.Combine(directory, "downloads.json");
    var recent = Row("recent", DownloadStatus.Completed) with { CompletedAt = DateTimeOffset.UtcNow.AddMinutes(1) };
    var previous = Row("previous", DownloadStatus.Downloading);
    string truncated = "[" + JsonSerializer.Serialize(recent, json) + ",{";
    File.WriteAllText(path, truncated);
    File.WriteAllText(path + ".bak", JsonSerializer.Serialize(
        new[] { recent with { Status = DownloadStatus.Queued }, previous }, json));
    await using (var queue = Open(directory))
    {
        Check(queue.HistoryWarning is not null && queue.Snapshot() is
            [{ Status: DownloadStatus.Completed }, { Status: DownloadStatus.Failed, CanRetry: true }],
            "truncated prefix and backup recovered, newest status preferred");
        Check(File.ReadAllText(path) == truncated, "loading leaves the original untouched");
        Check((await queue.EnqueueAsync(new(origin + "/pending.mp4"))).Ok, "new work accepted after recovery");
        Check(File.ReadAllText(Directory.GetFiles(directory, "*.damaged-*").Single()) == truncated,
            "first save preserves a byte-for-byte copy of the damaged file");
    }
    await using var reopened = Open(directory);
    Check(reopened.HistoryWarning is null && reopened.Snapshot().Count == 3,
        "repair survives restart and preserves all recovered tasks");
}

async Task InvalidHistory()
{
    var directory = root.CreateSubdirectory("invalid").FullName;
    var first = Row("first");
    var malformed = Row("invalid") with { Preferences = new("relative", 999, 4), RetryUrl = origin + "/invalid.mp4" };
    var unrelated = Row("unrelated") with { RetryUrl = origin + "/different.mp4" };
    var youtube = Row("mobile") with
    {
        Url = "https://m.youtube.com/watch",
        RetryUrl = "https://www.youtube.com/watch?v=abcdefghijk",
        RequiresYouTubeSignIn = true
    };
    var bilibili = Row("multipart") with
    {
        Url = "https://www.bilibili.com/video/BV1234567890",
        RetryUrl = "https://www.bilibili.com/video/BV1234567890?p=2&extra=test",
        RequiresYouTubeSignIn = true
    };
    var unsafeFile = Row("file", DownloadStatus.Completed) with { FilePath = "relative.mp4" };
    object?[] data = [first, first, null, new { id = "bad" }, Row("unknown", (DownloadStatus)99),
        malformed, unrelated, youtube, bilibili, unsafeFile];
    string serialized = JsonSerializer.Serialize(data, json).Insert(1, "{\"title\":\"\\uD800\"},");
    File.WriteAllText(Path.Combine(directory, "downloads.json"), serialized,
        System.Text.Encoding.UTF8);
    await using var queue = Open(directory);
    var rows = queue.Snapshot().ToDictionary(r => r.Id);
    Check(queue.HistoryWarning is not null && rows.Count == 6 && rows[first.Id].CanRetry,
        "bad entries and duplicate IDs do not hide valid rows");
    Check(!rows[malformed.Id].CanRetry && !rows[unrelated.Id].CanRetry && rows[unsafeFile.Id].FilePath is null,
        "damaged preferences, mismatched retry URL and relative file path rejected");
    Check(rows[youtube.Id].CanRetry && rows[bilibili.Id].RetryUrl == bilibili.Url + "?p=2",
        "canonical YouTube and multipart Bilibili retries preserved");
    Check(rows[youtube.Id].RequiresYouTubeSignIn && !rows[bilibili.Id].RequiresYouTubeSignIn &&
        !(await queue.RetryYouTubeAsync(bilibili.Id, Path.Combine(directory, "unused.txt"))).Ok &&
        !(await queue.RetryYouTubeAsync(youtube.Id, "")).Ok,
        "login retry restricted to flagged YouTube jobs with explicit file selection");
    var safe = rows[youtube.Id];
    Check(DownloadQueue.YouTubeVerificationUrl(safe)?.AbsoluteUri == youtube.RetryUrl &&
        DownloadQueue.YouTubeVerificationUrl(safe with { RetryUrl = youtube.RetryUrl + "&list=test" })?.AbsoluteUri == youtube.RetryUrl &&
        DownloadQueue.YouTubeVerificationUrl(safe with { RetryUrl = "https://www.youtube.com.evil.test/watch?v=abcdefghijk" }) is null &&
        DownloadQueue.YouTubeVerificationUrl(safe with { RetryUrl = "https://www.youtube.com/redirect?q=example" }) is null &&
        DownloadQueue.YouTubeVerificationUrl(safe with { SourceVideoId = first.Id }) is null,
        "verification opens only canonical YouTube videos and never local jobs");
    Check(!(await queue.RetryYouTubeSelectionAsync([], null)).Ok &&
        !(await queue.RetryYouTubeSelectionAsync([youtube.Id, bilibili.Id], null)).Ok &&
        queue.Snapshot().Single(x => x.Id == youtube.Id) == safe, "reject stale or mixed selections before scheduling");
    var missing = Path.Combine(directory, "not-selected.txt");
    var refusal = await queue.RetryYouTubeSelectionAsync([youtube.Id], missing);
    Check(!refusal.Ok && refusal.Error?.Contains("登录信息") == true &&
        !refusal.Error.Contains(missing) && queue.Snapshot().Single(x => x.Id == youtube.Id) == safe,
        "invalid file never requeues a task or discloses the selected path");
}

async Task VideoOnlyHistory()
{
    const string watch = "https://www.bilibili.com/video/BV1234567890";
    Check(DownloadQueue.BilibiliVideoOnlyUrl(watch + "?track=discard&p=3")?.AbsoluteUri == watch + "?p=3" &&
        DownloadQueue.BilibiliVideoOnlyUrl(watch + "?page=2")?.AbsoluteUri == watch + "?p=2" &&
        DownloadQueue.BilibiliVideoOnlyUrl("https://m.bilibili.com/video/av123")?.AbsoluteUri ==
            "https://www.bilibili.com/video/av123", "video-only validates Bilibili ID, part and canonical URL");
    foreach (var bad in new[] { watch + "?p=2&p=1", watch + "?p=-1", watch + "/other",
        "https://bilibili.com.example.org/video/BV1234567890", "https://www.bilibili.com/video/BVxyz" })
        Check(DownloadQueue.BilibiliVideoOnlyUrl(bad) is null, "bad video-only target rejected");
    string dir = root.CreateSubdirectory("bili-history").FullName;
    var selected = new DownloadPreferences(dir, 720) { VideoOnly = true };
    var interrupted = Row("silent", DownloadStatus.Downloading) with
    {
        Url = watch,
        RetryUrl = watch + "?p=3",
        Preferences = selected
    };
    var invalid = interrupted with { Id = Guid.NewGuid(), Preferences = selected with { AudioFormat = "original" } };
    var regular = interrupted with { Id = Guid.NewGuid(), Preferences = new(dir) };
    Check(!JsonSerializer.Serialize(regular, json).Contains("videoOnly"), "ordinary jobs retain legacy JSON");
    File.WriteAllText(Path.Combine(dir, "downloads.json"), JsonSerializer.Serialize(new[] { interrupted, regular, invalid }, json));
    await using var queue = Open(dir);
    var rows = queue.Snapshot().ToDictionary(x => x.Id);
    Check(rows[interrupted.Id].CanRetry && rows[interrupted.Id].Preferences == selected &&
        rows[interrupted.Id].RetryUrl == watch + "?p=3", "interrupted silent job retains mode, cap and part");
    Check(!rows[invalid.Id].CanRetry && rows[regular.Id].Preferences?.VideoOnly == false,
        "conflicting audio and silent retry rejected without altering regular video");
    Check(!(await queue.EnqueueAsync(new(watch, AudioFormat: "original") { VideoOnly = true })).Ok &&
        !(await queue.EnqueueAsync(new(watch) { VideoOnly = true, TikTokSound = true })).Ok &&
        queue.Snapshot().Count == 3, "silent mode cannot be combined with audio or soundtrack actions");
}

async Task CheckShutdown()
{
    var directory = root.CreateSubdirectory("shutdown").FullName;
    var path = Path.Combine(directory, "downloads.json");
    await using var queue = Open(directory);
    int notifications = 0;
    queue.Changed += () => throw new InvalidOperationException("Fixture: observer has closed.");
    queue.Changed += () => Interlocked.Increment(ref notifications);
    Check(queue.TryBeginClose(false) && !queue.TryBeginUpdate() &&
          !(await queue.EnqueueAsync(new(origin + "/blocked.mp4"))).Ok, "idle close blocks new downloads and updates");
    queue.EndClose();
    string signed = origin + "/first.mp4?private_parameter=" + new string('a', 5000);
    Check((await queue.EnqueueAsync(new(signed, signed))).Ok && !(await queue.EnqueueAsync(new(signed))).Ok &&
        !queue.TryBeginClose(false) && !queue.TryBeginUpdate(), "long URL, deduplication and active-work guards");
    Check((await queue.EnqueueAsync(new(origin + "/second.mp4"))).Ok && notifications >= 2,
        "failure of one observer does not break other observers");
    var second = queue.Snapshot().Single(r => r.Url.EndsWith("/second.mp4"));
    Check(second.Status == DownloadStatus.Queued && queue.Cancel(second.Id).Ok &&
        queue.Snapshot().Single(r => r.Id == second.Id).CanRetry && (await queue.RetryAsync(second.Id)).Ok,
        "pending cancellation and retry retain task ID");
    Check(queue.TryBeginClose(true) && !(await queue.EnqueueAsync(new(origin + "/blocked.mp4"))).Ok,
        "confirmed close also blocks admission");
    await queue.DisposeAsync();
    Check(queue.Snapshot().All(r => r.Status == DownloadStatus.Failed) &&
        !File.ReadAllText(path).Contains("private_parameter") && !File.ReadAllText(path + ".bak").Contains("private_parameter"),
        "signed titles and query data kept out of both history files");
    await using var reopened = Open(directory);
    Check(reopened.Snapshot().Single(r => r.CanRetry).Id == second.Id, "signed link stays nonretryable after restart");
}

async Task CheckPersistence()
{
    var directory = root.CreateSubdirectory("locked").FullName;
    string path = Path.Combine(directory, "downloads.json");
    File.WriteAllText(path, "[]");
    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        await using var blocked = Open(directory);
        Check(blocked.HistoryWarning is not null && !(await blocked.EnqueueAsync(new(origin + "/x.mp4"))).Ok,
            "unreadable history blocks writes to protect existing data");
    }
    await using (var queue = Open(directory))
    {
        Check((await queue.EnqueueAsync(new(origin + "/active.mp4"))).Ok &&
            (await queue.EnqueueAsync(new(origin + "/pending.mp4"))).Ok, "fixture queued");
        var id = queue.Snapshot().Single(r => r.Url.EndsWith("/pending.mp4")).Id;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check(queue.Cancel(id).Ok && queue.HistoryWarning is not null,
                "terminal persistence failure surfaces as a visible warning");
            Check(!(await queue.RetryAsync(id)).Ok && queue.Snapshot().Single(r => r.Id == id).CanRetry,
                "failed writes roll back retry admission");
        }
        await queue.DisposeAsync();
        Check(queue.HistoryWarning is null && Directory.GetFiles(directory, "*.tmp").Length == 0,
            "shutdown retries outstanding history and leaves no temp files");
    }
    await using var restored = Open(directory);
    Check(restored.Snapshot().Any(r => r.Status == DownloadStatus.Canceled),
        "previously blocked cancellation persisted");
}

async Task ConcurrentWork()
{
    var directory = root.CreateSubdirectory("concurrency").FullName;
    await using var queue = Open(directory);
    var requests = Enumerable.Range(0, 8).Select(_ => queue.EnqueueAsync(new(origin + "/same.mp4")));
    Check((await Task.WhenAll(requests)).Count(r => r.Ok) == 1 && queue.Snapshot().Count == 1,
        "concurrent duplicate requests admit exactly one task");
    Check((await queue.EnqueueAsync(new(origin + "/next.mp4"))).Ok &&
        (await queue.EnqueueAsync(new(origin + "/last.mp4"))).Ok, "two distinct tasks admitted");
    var first = queue.Snapshot().Single(r => r.Url.EndsWith("/same.mp4"));
    var next = queue.Snapshot().Single(r => r.Url.EndsWith("/next.mp4"));
    var last = queue.Snapshot().Single(r => r.Url.EndsWith("/last.mp4"));
    queue.UpdatePreferences(new(directory, MaximumConcurrentDownloads: 2));
    await Until(first.Id, DownloadStatus.Preparing);
    await Until(next.Id, DownloadStatus.Preparing);
    Check(Find(last.Id).Status == DownloadStatus.Queued, "slot increase starts the oldest waiting task");
    queue.UpdatePreferences(new(directory, MaximumConcurrentDownloads: 1));
    Check(queue.Cancel(first.Id).Ok, "active cancellation accepted");
    await Until(first.Id, DownloadStatus.Canceled);
    Check(Find(last.Id).Status == DownloadStatus.Queued, "slot decrease respected after cancellation");
    Check(queue.Cancel(next.Id).Ok, "second active cancellation accepted");
    await Until(last.Id, DownloadStatus.Preparing);
    Check(Find(next.Id).Status == DownloadStatus.Canceled,
        "pending task starts once the prior transfer releases the last slot");

    DownloadState Find(Guid id) => queue.Snapshot().Single(r => r.Id == id);
    async Task Until(Guid id, DownloadStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (Find(id).Status != status)
            await Task.Delay(10, timeout.Token);
    }
}

async Task RemoveHistory()
{
    var directory = root.CreateSubdirectory("history-removal").FullName;
    var path = Path.Combine(directory, "downloads.json");
    var file = Path.Combine(directory, "saved.mp4");
    File.WriteAllText(file, "original media");
    var video = Row("saved", DownloadStatus.Completed) with { FilePath = file };
    var failed = Row("failed");
    var canceled = Row("canceled", DownloadStatus.Canceled);
    var audio = Row("audio") with
    {
        Url = video.Url,
        SourceVideoId = video.Id,
        Preferences = new DownloadPreferences(directory) { AudioFormat = "mp3" }
    };
    File.WriteAllText(path, JsonSerializer.Serialize(new[] { failed, video, canceled, audio }, json));
    await using (var queue = Open(directory))
    {
        var before = queue.Snapshot();
        Check(before.Single(r => r.Id == audio.Id).CanRetry, "local audio initially retains retry action");
        Check(queue.TryBeginUpdate() && !(await queue.RemoveAsync(failed.Id)).Ok, "no removal during update");
        queue.EndUpdate();
        Check(queue.TryBeginClose(false) && !(await queue.RemoveAsync(video.Id)).Ok, "no removal during shutdown");
        queue.EndClose();
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check(!(await queue.RemoveAsync(failed.Id)).Ok && before.SequenceEqual(queue.Snapshot()),
                "failed deletion restores record, retry and sort order");
        }
        int changes = 0;
        queue.Changed += () => Interlocked.Increment(ref changes);
        var repeats = await Task.WhenAll(queue.RemoveAsync(failed.Id), queue.RemoveAsync(failed.Id));
        Check(repeats.Count(r => r.Ok) == 1 && changes == 1 && !(await queue.RetryAsync(failed.Id)).Ok,
            "repeated deletion commits once and prevents retry");
        Check((await queue.RemoveAsync(video.Id)).Ok && File.ReadAllText(file) == "original media" &&
            queue.Snapshot().Single(r => r.Id == audio.Id) is { CanRetry: false, Status: DownloadStatus.Failed },
            "deleting source keeps local files and independent audio history");
        Check((await queue.RemoveAsync(canceled.Id)).Ok, "canceled entry removable");
    }
    await using var reopened = Open(directory);
    Check(reopened.Snapshot() is [{ CanRetry: false } remaining] && remaining.Id == audio.Id &&
        reopened.HistoryWarning is null, "removed rows stay deleted and orphaned audio cannot retry after restart");
    Check((await reopened.RemoveAsync(audio.Id)).Ok && reopened.Snapshot().Count == 0 &&
        File.ReadAllText(path) == "[]" && File.Exists(file), "last row removed without deleting media");
}

async Task RemoveActive()
{
    var directory = root.CreateSubdirectory("active-removal").FullName;
    var path = Path.Combine(directory, "downloads.json");
    await using var queue = Open(directory);
    foreach (var name in new[] { "running", "queued", "last" })
        Check((await queue.EnqueueAsync(new(origin + "/" + name + ".mp4"))).Ok, "admit " + name);
    DownloadState Find(string name) => queue.Snapshot().Single(r => r.Url.EndsWith("/" + name + ".mp4"));
    var running = Find("running");
    var queued = Find("queued");
    Check(!(await queue.RemoveAsync(running.Id)).Ok && !(await queue.RemoveAsync(queued.Id)).Ok,
        "ordinary record deletion cannot silently cancel active jobs");
    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        Check(!(await queue.RemoveAsync(queued.Id, cancelActive: true)).Ok && Find("queued").Status == DownloadStatus.Queued,
            "locked history leaves pending task in queue");
    }
    Check((await queue.RemoveAsync(queued.Id, cancelActive: true)).Ok &&
        (await queue.EnqueueAsync(new(queued.Url))).Ok, "remove a pending job and allow the same URL again");
    Check((await queue.RemoveAsync(running.Id, cancelActive: true).WaitAsync(TimeSpan.FromSeconds(5))).Ok &&
        queue.Snapshot().All(r => r.Id != running.Id && r.Id != queued.Id), "remove running task after worker stops");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    while (Find("last").Status == DownloadStatus.Queued) await Task.Delay(10, timeout.Token);
    Check(Find("queued").Status == DownloadStatus.Queued &&
        (await queue.EnqueueAsync(new(running.Url))).Ok, "running removal releases slot in FIFO order and permits resubmission");
    var retryId = Find("running").Id;
    Check(queue.Cancel(retryId).Ok, "canceled task for concurrent retry");
    var retry = queue.RetryAsync(retryId);
    var remove = queue.RemoveAsync(retryId);
    await Task.WhenAll(retry, remove);
    Check(retry.Result.Ok != remove.Result.Ok && queue.Snapshot().Any(row => row.Id == retryId) == retry.Result.Ok,
        "a stale delete never cancels a concurrent retry");
    var last = Find("last");
    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var blocked = await queue.RemoveAsync(last.Id, cancelActive: true).WaitAsync(TimeSpan.FromSeconds(5));
        Check(!blocked.Ok && Find("last") is { Status: DownloadStatus.Canceled, CanRetry: true },
            "worker stopped but record retained if deletion cannot be saved");
    }
    await queue.DisposeAsync();
    await using var reopened = Open(directory);
    Check(reopened.Snapshot().All(r => r.Id != running.Id && r.Id != queued.Id) &&
        reopened.Snapshot().Single(r => r.Id == last.Id).Status == DownloadStatus.Canceled,
        "shutdown and recovery do not recreate removed downloads");
}

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}
