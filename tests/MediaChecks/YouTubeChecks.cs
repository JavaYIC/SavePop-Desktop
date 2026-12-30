using SavePop.Core;

internal static class YouTubeChecks
{
    public static async Task CheckStartsAsync(Action<bool, string> check)
    {
        var gate = new YouTubeStartGate();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var first = gate.WaitAsync(_ => throw new Exception("First download delayed"), timeout.Token);
        check(first.IsCompletedSuccessfully, "first YouTube request starts immediately");
        using var canceled = new CancellationTokenSource();
        var pending = gate.WaitAsync(_ => { }, canceled.Token);
        List<DownloadProgress> updates = [];
        var next = gate.WaitAsync(updates.Add, timeout.Token);
        check(!pending.IsCompleted && !next.IsCompleted && updates.Count == 1,
            "concurrent YouTube player requests wait and report their status");
        canceled.Cancel();
        try { await pending; }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        check(pending.IsCanceled, "canceling a delayed YouTube job releases its turn");
        await next;
        check(elapsed.Elapsed >= TimeSpan.FromSeconds(5) && updates[^1].Detail is null,
            "next YouTube request starts after the interval and clears the wait message");

        var slowGate = new YouTubeStartGate();
        var pendingPage = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = slowGate.StartAsync(() => pendingPage.Task, _ => { }, timeout.Token);
        using var waiting = new CancellationTokenSource();
        bool overlapped = false;
        var behind = slowGate.StartAsync(() => { overlapped = true; return Task.FromResult(1); }, _ => { }, waiting.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(5150), timeout.Token);
        check(!overlapped && !behind.IsCompleted, "a busy Edge pipe does not pre-spend a later job's turn");
        waiting.Cancel();
        try { await behind; }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        pendingPage.SetResult(42);
        check(await page == 42 && behind.IsCanceled && !overlapped,
            "canceling behind an Edge lookup does not touch the in-flight request");
    }

    public static void Run(string sandbox, Action<bool, string> check)
    {
        EdgeYouTubeChecks.Run(check);
        var args = VideoDownloader.GetSelectionArguments(1080, true);
        check(args.Contains("res,fps,proto,vbr,abr") && args.Any(s => s.Contains("height<=1080")),
            "YouTube respects quality cap and ranks resolution and fps before transport");
        check(VideoDownloader.GetSelectionArguments(null).Contains("res,fps,vbr,abr"), "other sites retain original sort");

        const string tracks = """
            [{"format_id":"401","protocol":"https","vcodec":"av01","filesize":900000},
            {"format_id":"140","protocol":"https","vcodec":"none","filesize":100000}]
            """;
        var direct = new YouTubeAttempt();
        direct.Progress.ReadPlan("2160:60:https+https:" + tracks);
        check(direct.Progress.Read("401:450000:900000:100000:NA:NA:downloading:av01")?.Percent == 45,
            "whole-task denominator includes audio");
        check(direct.Progress.Read("401:450000:900000:100000:NA:NA:downloading:av01")?.EstimatedRemaining ==
            TimeSpan.FromSeconds(5.5), "remaining time includes pending audio");
        check(direct.Progress.Read("401:900000:900000:NA:NA:NA:finished:av01")?.Percent == 90,
            "video finished while audio is still pending");
        check(direct.Progress.Read("140:50000:100000:10000:NA:NA:downloading:none")?.Percent == 95 &&
            !direct.Progress.IncompleteVideo, "audio continues from video progress");
        check(direct.Progress.Read("140:100000:100000:NA:NA:NA:finished:none")?.Percent == 99,
            "100 percent reserved for validated MP4");
        direct.ObserveError("ERROR: HTTP Error 403: Forbidden");
        check(direct.CanRecover && direct.RecoverySelector()!.Contains("[height=2160][fps>=60][protocol^=m3u8]"),
            "refresh expired media without lowering quality");

        var hls = new YouTubeAttempt();
        hls.Progress.ReadPlan("2160:25:m3u8_native+https:" + tracks.Replace("\"https\"", "\"m3u8_native\""));
        check(hls.Progress.Read("401:712:712:200:0:1200:downloading:vp9")?.Percent == 0,
            "712-byte initialization fragment is not the whole file");
        check(hls.Progress.Read("401:712:712:50:12:1200:downloading:vp9")?.Percent is > 0 and < 1,
            "known playlist uses completed fragments");
        check(hls.Progress.Read("401:712:712:50:1:1200:downloading:vp9")?.Percent is > 0.8 and < 1,
            "out-of-order fragment notifications do not rewind progress");
        check(hls.Progress.Read("140:99999:100000:10000:NA:NA:downloading:none")?.Percent is null &&
            hls.Progress.IncompleteVideo && hls.CanRecover, "audio alone cannot mask missing video");
        check(hls.RecoverySelector()!.Contains("[height=2160][fps>=25][protocol=https]"),
            "failed HLS prefers same-quality direct media");
        var alternatives = hls.RecoverySelector()!.Split('/');
        check(alternatives[0].StartsWith("bv*[ext=mp4]") && alternatives[1].StartsWith("bv[ext=webm]") &&
            alternatives[1].Contains("[vcodec~='^(vp0?9|av01|av1)']") &&
            alternatives.Take(2).All(s => s.EndsWith("[height=2160][fps>=25][protocol=https]+ba[ext=m4a]")),
            "HLS recovery can also remux same-quality direct VP9 or AV1 without lowering fps");
        var unknown = new YouTubeProgress();
        var missing = new YouTubeAttempt();
        missing.Progress.ReadPlan("2160:25:m3u8_native:[]");
        missing.ObserveError("ERROR: ");
        missing.ObserveError("[download] Got error: HTTP Error 404: Not Found. Giving up after 4 retries");
        check(missing.CanRecover && missing.Failure(null, false).Message.Contains("分片"),
            "multiline missing fragment error selects recovery");
        var delayed = new YouTubeAttempt();
        delayed.ObserveError("[download] Got error: HTTP Error 404: Not Found. Giving up after 4 retries");
        delayed.Progress.ReadPlan("2160:25:m3u8_native:[]");
        check(delayed.CanRecover && delayed.Failure(null, false).Message.Contains("分片"),
            "HLS recovery survives stderr arriving before stdout");
        var gone = new YouTubeAttempt();
        gone.ObserveError("ERROR: Unable to download webpage: HTTP Error 404");
        check(!gone.CanRecover, "missing page is not retried as a media segment");
        unknown.ReadPlan("1080:30:m3u8_native:[]");
        check(unknown.Read("96:712:712:1024:NA:NA:downloading:vp9")?.Percent is null,
            "unknown fragment count never uses an individual fragment size");
        check(unknown.Read("bad") is null, "malformed progress ignored");
        unknown.Read("96:712:712:1024:0:1200:downloading:vp9");
        check(unknown.Read("96:712:712:1024:NA:NA:finished:vp9")?.Percent is null && unknown.IncompleteVideo,
            "init-only HLS track cannot report completion even without final counters");
        var login = new YouTubeAttempt();
        login.ObserveError("WARNING: HTTP Error 403");
        login.ObserveError("ERROR: [youtube] Sign in to confirm you're not a bot.");
        check(login.RequiresSignIn && !login.CanRecover && login.Failure(null, false).RequiresYouTubeSignIn,
            "verification requires user action, not repeated anonymous requests");
        check(login.Failure(null, false, audioOnly: true).Message.Contains("真人验证"),
            "original audio and video share human verification guidance");
        var captcha = new YouTubeAttempt();
        captcha.ObserveError("WARNING: [youtube] HTTP Error 403: Forbidden");
        captcha.ObserveError("ERROR: [youtube] YouTube is requiring a captcha challenge before playback");
        check(captcha.RequiresSignIn && !captcha.CanRecover &&
            captcha.Failure(null, false).RequiresYouTubeSignIn &&
            captcha.Failure(null, true, audioOnly: true).Message.Contains("真人验证"),
            "player captcha without a login keyword stops network recovery and offers verification");
        var captchaWarning = new YouTubeAttempt();
        captchaWarning.ObserveError("WARNING: [youtube] captcha challenge");
        check(!captchaWarning.RequiresSignIn, "an incidental warning does not demand verification");
        var machineCode = new YouTubeAttempt();
        machineCode.ObserveError("ERROR: [youtube] LOGIN_REQUIRED");
        check(machineCode.RequiresSignIn && !machineCode.CanRecover, "machine-readable login required state");
        var account = new YouTubeAttempt();
        account.ObserveError("ERROR: [youtube] Account authentication is required");
        check(account.Failure(null, false, audioOnly: true).RequiresYouTubeSignIn,
            "account authentication error offers login retry on original audio");
        var expired = new YouTubeAttempt();
        expired.ObserveError("WARNING: [youtube] The provided YouTube account cookies are no longer valid.");
        expired.ObserveError("ERROR: [youtube] Requested format is not available");
        check(expired.Failure(null, true, audioOnly: true).Message.Contains("已失效") && !expired.CanRecover,
            "expired session warning survives generic format errors");
        var restricted = new YouTubeAttempt();
        restricted.ObserveError("ERROR: Private video. Sign in if you have access.");
        check(!restricted.Failure(null, false, audioOnly: true).RequiresYouTubeSignIn && !restricted.CanRecover,
            "access restrictions are not treated as a guest verification challenge");
        var throttle = new YouTubeAttempt();
        throttle.ObserveError("ERROR: fragment 3: HTTP Error 429");
        check(!throttle.CanRecover, "no automatic retry loop after rate limiting");
        throttle.ObserveError("ERROR: Sign in to confirm you're not a bot");
        check(!throttle.Failure(null, false).RequiresYouTubeSignIn, "rate limits take priority over login prompts");
        foreach (var subject in new[] { "The current session", "Your account" })
        {
            var sessionLimit = new YouTubeAttempt();
            sessionLimit.ObserveError("WARNING: HTTP Error 403: Forbidden");
            sessionLimit.ObserveError($"ERROR: [youtube] {subject} has been rate-limited by YouTube for up to an hour.");
            sessionLimit.ObserveError("ERROR: [youtube] Sign in to continue");
            check(!sessionLimit.CanRecover && !sessionLimit.RequiresSignIn &&
                sessionLimit.Failure(null, true).Message.Contains("限制请求"),
                $"explicit YouTube rate limit suppresses retries and login advice: {subject}");
        }
        var blocked = new YouTubeAttempt();
        blocked.ObserveError("ERROR: This video is DRM protected");
        check(!blocked.CanRecover && !blocked.RequiresSignIn, "protected content is not a connection error");

        // Synthetic non-authentication preferences only. No browser profile or real accounts.
        string path = Path.Combine(sandbox, "example.txt");
        const string header = "# Netscape HTTP Cookie File\n";
        string other = "example.org\tFALSE\t/\tTRUE\t0\tlocale\tfr\n";
        string file = header + other + ".youtube.com\tTRUE\t/\tTRUE\t0\tlocale\ten\n";
        File.WriteAllText(path, file);
        string copy;
        var selection = YouTubeSession.Read(path);
        using (var session = selection.Open())
        {
            copy = session.FileName;
            var content = File.ReadAllText(copy);
            check(content.Contains(".youtube.com") && !content.Contains("example.org"),
                "one-job login file excludes other domains");
        }
        check(!File.Exists(copy) && File.ReadAllText(path) == file, "login copy removed, original file untouched");
        File.WriteAllText(path, header + other);
        using (var first = selection.Open())
        using (var second = selection.Open())
        {
            File.WriteAllText(first.FileName, header);
            check(first.FileName != second.FileName && File.ReadAllText(second.FileName).Contains(".youtube.com"),
                "parallel jobs receive isolated copies of the original selection even after file replacement");
        }
        try
        {
            _ = YouTubeSession.Read(path);
            check(false, "unrelated login file should be rejected");
        }
        catch (DownloadException ex)
        {
            check(ex.RequiresYouTubeSignIn && !ex.Message.Contains(path), "invalid file retry does not expose paths");
        }
    }
}
