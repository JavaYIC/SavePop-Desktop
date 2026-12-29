using System.Globalization;

namespace SavePop.Core;

internal sealed class YouTubeAttempt
{
    public YouTubeProgress Progress { get; } = new();
    public bool RequiresSignIn => (loginRequired || expiredSession) && !restricted && !rateLimited;
    private bool loginRequired, expiredSession, humanCheck;
    private bool restricted, rateLimited, networkFailure, fragmentFailure, exhaustedDownload, unavailable;

    // stdout and stderr drain independently. The selected protocol can arrive after the error.
    private bool IncompleteMedia => fragmentFailure || Progress.IncompleteVideo || (exhaustedDownload && Progress.UsesHls);

    public void ObserveError(string line)
    {
        // Tool diagnostics can contain signed URLs. Retain classifications only.
        if (!line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("WARNING:", StringComparison.OrdinalIgnoreCase)) return;
        bool Has(string text) => line.Contains(text, StringComparison.OrdinalIgnoreCase);
        bool error = Has("ERROR:");
        // A player CAPTCHA can be reported without "sign in" or an HTTP error.
        humanCheck |= error && (Has("not a bot") || Has("not a robot") || Has("captcha challenge") ||
            Has("captcha required") || Has("不是机器人") || Has("不是機器人") || Has("真人验证"));
        expiredSession |= Has("cookies are no longer valid") || Has("cookies have expired");
        loginRequired |= error && (humanCheck || Has("sign in") || Has("login required") || Has("LOGIN_REQUIRED")
            || Has("confirm your age") || Has("requires authentication") || Has("account authentication is required")
            || Has("登录以确认") || Has("登入以確認"));
        restricted |= error && (Has("drm") || Has("members-only") || Has("private video") || Has("not available in your country"));
        rateLimited |= Has("HTTP Error 429") || Has("too many requests") || Has("rate-limited by YouTube");
        unavailable |= error && (Has("requested format is not available") || Has("no video formats"));
        networkFailure |= Has("HTTP Error 403") || Has("HTTP Error 5") || Has("timed out") ||
            Has("connection reset") || Has("incomplete read") || Has("remote end closed");
        fragmentFailure |= error && Has("fragment");
        exhaustedDownload |= error && Has("[download]") && (Has("HTTP Error 404") || Has("giving up after"));
    }

    public bool CanRecover => !RequiresSignIn && !restricted && !rateLimited &&
        (IncompleteMedia || networkFailure);

    public DownloadException Failure(string? diagnostic, bool authenticated, bool audioOnly = false)
    {
        if (restricted) return new("该视频受保护或当前账号没有访问权限。");
        if (rateLimited) return new("YouTube 暂时限制请求，请稍后再试。");
        if (expiredSession && authenticated)
            return new("YouTube 登录信息已失效，请重新验证后选择新的登录文件。", requiresYouTubeSignIn: true);
        if (RequiresSignIn)
            return new(humanCheck ? "YouTube 要求真人验证。点「登录重试」打开原视频，完成验证后再试。" :
                authenticated ? "YouTube 未接受此次登录，请在网站验证后再试。" :
                "YouTube 要求登录。请使用「登录重试」处理。", requiresYouTubeSignIn: true);
        if (audioOnly) return new(diagnostic ?? (networkFailure ? "YouTube 音频连接中断，请稍后重试。" :
            "YouTube 音频下载未完成，请检查视频可用性后重试。"));
        if (IncompleteMedia)
            return new("YouTube 视频分片不完整，已停止保存。请稍后重试。");
        if (networkFailure) return new("YouTube 媒体连接中断，请稍后重试。");
        if (unavailable) return new(diagnostic ?? "YouTube 没有提供所需画质的 MP4。");
        return new(diagnostic ?? "YouTube 下载未完成，请检查视频可用性后重试。");
    }

    public string? RecoverySelector()
    {
        if (Progress.Height is not { } height) return null;
        var fps = Progress.Fps is > 0 and var rate
            ? $"[fps>={rate.ToString(CultureInfo.InvariantCulture)}]" : "";
        string quality = $"[height={height}]{fps}";
        string video = $"bv*[ext=mp4]{quality}";
        const string audio = "ba[ext=m4a]";
        // Prefer a different transport at the same quality. A fresh extraction
        // can also repair an expired URL when only one transport is available.
        string alternate = Progress.UsesHls ? "[protocol=https]" : "[protocol^=m3u8]";
        // VP9 and AV1 can also be remuxed from WebM into MP4 without transcoding.
        string directBackup = Progress.UsesHls
            ? $"bv[ext=webm][vcodec~='^(vp0?9|av01|av1)']{quality}[protocol=https]+{audio}/"
            : "";
        return $"{video}{alternate}+{audio}/{directBackup}{video}+{audio}/b[ext=mp4]{quality}";
    }
}
