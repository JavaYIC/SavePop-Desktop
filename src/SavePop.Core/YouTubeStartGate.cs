using System.Diagnostics;

namespace SavePop.Core;

// One gate per downloader. Space out initial player requests, never the media transfers.
internal sealed class YouTubeStartGate
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim turn = new(1, 1);
    private long? lastStart;

    public Task WaitAsync(Action<DownloadProgress> report, CancellationToken token) =>
        StartAsync(() => Task.FromResult(true), report, token);

    // Hold the turn only until the lookup completes. A slow Edge lookup must
    // not allow other waiting jobs to use up their spacing behind the pipe.
    public async Task<T> StartAsync<T>(Func<Task<T>> lookup, Action<DownloadProgress> report, CancellationToken token)
    {
        var waiting = !turn.Wait(0, token);
        if (waiting)
        {
            ReportWait();
            await turn.WaitAsync(token).ConfigureAwait(false);
        }
        try
        {
            while (lastStart is { } previous)
            {
                var remaining = Interval - Stopwatch.GetElapsedTime(previous);
                if (remaining <= TimeSpan.Zero) break;
                if (!waiting) ReportWait();
                waiting = true;
                await Task.Delay((int)Math.Ceiling(remaining.TotalMilliseconds), token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            lastStart = Stopwatch.GetTimestamp();
            if (waiting) report(new(DownloadStatus.Preparing));
            return await lookup().ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
        void ReportWait() => report(new(DownloadStatus.Preparing, Detail: "正在等待 YouTube 请求间隔"));
    }
}
