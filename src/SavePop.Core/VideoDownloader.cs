using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SavePop.Core;

internal sealed class DownloadException(string message, bool retryLater = false, bool requiresYouTubeSignIn = false,
    bool transientNetwork = false)
    : Exception(message)
{
    public bool RequiresYouTubeSignIn { get; } = requiresYouTubeSignIn;
    public bool RetryLater { get; } = retryLater;
    public bool TransientNetwork { get; } = transientNetwork;
}

internal sealed class VideoDownloader(string toolsDirectory, PostNetwork? postNetwork = null)
{
    private readonly PostNetwork postNetwork = postNetwork ?? new();
    private readonly YouTubeStartGate youTubeStarts = new();
    private const string TitlePrefix = "SAVEPOP_TITLE:";
    private const string FilePrefix = "SAVEPOP_FILE:";
    private const string ProgressPrefix = "SAVEPOP_PROGRESS:";
    private const string PostProcessPrefix = "SAVEPOP_POSTPROCESS:";
    private const string ItemPrefix = "SAVEPOP_ITEM:";

    internal static string[] GetSelectionArguments(int? maximumVideoHeight, bool youtube = false, string? recovery = null,
        bool videoOnly = false)
    {
        var heightFilter = maximumVideoHeight is { } height
            ? FormattableString.Invariant($"[height<={height}]") : "";
        return
        [
            "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-colors",
            "--socket-timeout", "15", "--extractor-retries", "1", "--retries", "2",
            "--format", videoOnly ? $"bv[ext=mp4][acodec=none]{heightFilter}" :
                recovery ?? $"bv*[ext=mp4]{heightFilter}+ba[ext=m4a]/b[ext=mp4]{heightFilter}",
            "--format-sort", youtube ? "res,fps,proto,vbr,abr" : "res,fps,vbr,abr", "--format-sort-force"
        ];
    }

    public string? MissingTools(Uri source, string? audioFormat = null, bool local = false, bool tikTokSound = false,
        bool videoOnly = false)
    {
        if (videoOnly && FindTool("ffprobe.exe") is null)
            return "仅视频下载需要 FFprobe 校验视频轨，请检查 SavePop 工具目录。";
        if (audioFormat is null && PostAddress.Douyin(source) is not null)
            return FindTool("ffprobe.exe") is null ? "抖音下载需要 FFprobe 校验清晰度，请检查工具目录。" : null;
        if (audioFormat is null && PostAddress.Kuaishou(source) is not null)
            return FindTool("ffprobe.exe") is null ? "快手下载需要 FFprobe 校验清晰度，请检查工具目录。" : null;
        if (audioFormat is null && PostAddress.Zhihu(source) is not null)
            return FindTool("ffprobe.exe") is null ? "知乎下载需要 FFprobe 校验清晰度，请检查工具目录。" : null;
        if (audioFormat is not null && (FindTool("ffmpeg.exe") is null || FindTool("ffprobe.exe") is null))
            return "音频提取需要 FFmpeg 和 FFprobe，请检查 SavePop 工具目录。";
        if (audioFormat is null && PostAddress.Reddit(source) is not null)
            return FindTool("ffmpeg.exe") is null ? "未找到 FFmpeg，请检查工具目录。" : null;
        return local || tikTokSound || DirectMp4Downloader.IsDirectLink(source) ? null : MissingVideoTools();
    }

    private string? MissingVideoTools() =>
        FindTool("yt-dlp.exe") is null ? "未找到 yt-dlp，请将它放入 SavePop 的 tools 文件夹。"
        : FindTool("ffmpeg.exe") is null ? "未找到 FFmpeg，请将它放入 SavePop 的 tools 文件夹。"
        : null;

    public async Task<string> DownloadAsync(Uri source, Guid id, DownloadPreferences preferences,
        Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken cancellationToken,
        YouTubeSession.Selection? youTubeLogin = null, string? localVideo = null, PostMedia? selectedMedia = null,
        TikTokSound? pageSound = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preferences.VideoOnly && (preferences.AudioFormat is not null || preferences.TikTokSound ||
            localVideo is not null || selectedMedia is not null || DownloadQueue.BilibiliVideoOnlyUrl(source.AbsoluteUri) is null))
            throw new DownloadException("仅视频下载需要 B 站视频详情页链接。");
        var downloadsDirectory = preferences.DownloadsDirectory;
        if (preferences.PluginFolder is { } folder)
        {
            if (!DownloadPlugin.IsSafeFolder(folder))
                throw new DownloadException("插件指定的文件夹无效。");
            downloadsDirectory = Path.Combine(downloadsDirectory, folder);
            EnsurePluginFolder(downloadsDirectory);
        }
        var scratch = SavePopStorage.ScratchDirectory(downloadsDirectory, id);
        var jobDirectory = Path.Combine(scratch, id.ToString("N"));
        var directWork = selectedMedia is null && localVideo is null && DirectMp4Downloader.IsDirectLink(source)
            ? Path.Combine(jobDirectory, "direct") : null;
        // A retry can follow a crash. Only the validated direct MP4 checkpoint is reusable.
        var work = Path.Combine(jobDirectory, Path.GetRandomFileName());
        CreateScratchDirectory(scratch);
        CreateScratchDirectory(jobDirectory);
        if (directWork is not null)
            CreateScratchDirectory(directWork);
        bool completed = false;

        string? Publish(string directory, string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
            var result = SaveResult(downloadsDirectory, directory, path, cancellationToken);
            completed = result is not null;
            return result;
        }

        string Complete(string directory, string? path) =>
            Publish(directory, path) ?? throw new DownloadException("未找到完整的 MP4 视频，请重试。");

        async Task<string> ExtractAsync(string input, string format, string? title = null)
        {
            CreateScratchDirectory(work);
            var ffmpeg = FindTool("ffmpeg.exe");
            var ffprobe = FindTool("ffprobe.exe");
            if (ffmpeg is null || ffprobe is null) throw new DownloadException("找不到 FFmpeg 或 FFprobe。");
            string staged = await AudioExtractor.ExtractAsync(input, work, format, ffmpeg, ffprobe,
                updateProgress, cancellationToken).ConfigureAwait(false);
            if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
            string result = PublishFile(downloadsDirectory, staged, title ?? Path.GetFileNameWithoutExtension(input), cancellationToken);
            completed = true;
            return result;
        }

        async Task<string> SaveClipAsync((string Path, string Title) clip)
        {
            if (preferences.AudioFormat is { } format)
                return await ExtractAsync(clip.Path, format, clip.Title).ConfigureAwait(false);
            if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
            var saved = PublishFile(downloadsDirectory, clip.Path, clip.Title, cancellationToken);
            completed = true;
            return saved;
        }

        try
        {
            if (preferences.TikTokSound)
            {
                if (preferences.AudioFormat != Protocol.AudioFormats.Original || selectedMedia is not null ||
                    localVideo is not null || PostAddress.Parse(source.AbsoluteUri) is not { SupportsTikTokSound: true } post)
                    throw new DownloadException("请粘贴 TikTok 帖子链接下载配乐。");
                // A fresh Edge page already has the music. A second anonymous page request can
                // return an empty shell. A manual retry resolves the post again, never an old URL.
                var sound = pageSound ?? await PostReader.ReadSoundAsync(postNetwork, post, cancellationToken).ConfigureAwait(false);
                updateTitle(sound.Name);
                CreateScratchDirectory(work);
                var temp = Path.Combine(work, "sound.part");
                const long soundLimit = 512L * 1024 * 1024;
                await PostFile.TransferAsync(postNetwork, post, new MediaFile(sound.Url), soundLimit, temp,
                    updateProgress, cancellationToken).ConfigureAwait(false);
                updateProgress(new(DownloadStatus.Merging, Detail: "正在校验配乐时长"));
                var audio = await AudioExtractor.VerifySoundAsync(temp, work, sound.Duration,
                    FindTool("ffmpeg.exe") ?? throw new DownloadException("找不到 FFmpeg。"),
                    FindTool("ffprobe.exe") ?? throw new DownloadException("找不到 FFprobe。"), cancellationToken).ConfigureAwait(false);
                var duration = TimeSpan.FromSeconds(Math.Round(audio.Duration.TotalSeconds));
                updateTitle(sound.Name + " · " + duration.ToString(duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss"));
                if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
                string soundFile = PublishFile(downloadsDirectory, audio.Path, sound.Name, cancellationToken);
                completed = true;
                return soundFile;
            }
            if (localVideo is null && PostAddress.Zhihu(source) is { } zhihu)
            {
                CreateScratchDirectory(work);
                var probe = FindTool("ffprobe.exe") ?? throw new DownloadException("未找到 FFprobe。");
                var clip = await ZhihuDownloader.DownloadAsync(zhihu, selectedMedia, postNetwork, preferences.MaximumVideoHeight,
                    work, probe, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false);
                return await SaveClipAsync(clip).ConfigureAwait(false);
            }
            if (selectedMedia is not null)
            {
                CreateScratchDirectory(work);
                var staged = await SavePostItemAsync(selectedMedia, preferences.MaximumVideoHeight, work,
                    updateProgress, cancellationToken).ConfigureAwait(false);
                if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
                return PublishFile(downloadsDirectory, staged, selectedMedia.Title, cancellationToken);
            }
            if (localVideo is not null)
                return await ExtractAsync(localVideo, preferences.AudioFormat!).ConfigureAwait(false);
            if (directWork is not null)
            {
                DirectMp4Downloader.CleanupWorkForRetry(directWork);
                if (await DirectMp4Downloader.TryDownloadAsync(source, directWork, updateTitle, updateProgress,
                    cancellationToken).ConfigureAwait(false) is { } directFile)
                {
                    if (preferences.AudioFormat is { } directFormat)
                        return await ExtractAsync(directFile, directFormat).ConfigureAwait(false);
                    return Complete(directWork, directFile);
                }
            }

            if ((PostAddress.Douyin(source) ?? PostAddress.Kuaishou(source)) is { } shortVideo)
            {
                CreateScratchDirectory(work);
                var probe = FindTool("ffprobe.exe") ?? throw new DownloadException("未找到 FFprobe。");
                var clip = shortVideo.Site == PostSite.Kuaishou
                    ? await KuaishouDownloader.DownloadAsync(shortVideo, postNetwork, preferences.MaximumVideoHeight,
                        work, probe, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false)
                    : await DouyinDownloader.DownloadAsync(shortVideo, postNetwork, preferences.MaximumVideoHeight,
                        work, probe, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false);
                return await SaveClipAsync(clip).ConfigureAwait(false);
            }
            var ffmpeg = FindTool("ffmpeg.exe") ?? throw new DownloadException("未找到 FFmpeg，请检查工具目录。");
            CreateScratchDirectory(work);
            if (preferences.AudioFormat is null && PostAddress.Reddit(source) is { } reddit &&
                await RedditDownloader.TryDownloadAsync(reddit, postNetwork, preferences.MaximumVideoHeight,
                    work, ffmpeg, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false) is { } result)
            {
                if (preferences.PluginFolder is not null) EnsurePluginFolder(downloadsDirectory);
                string publishedFile = PublishFile(downloadsDirectory, result.Path, result.Title, cancellationToken);
                completed = true;
                return publishedFile;
            }
            var ytDlp = FindTool("yt-dlp.exe") ?? throw new DownloadException("未找到 yt-dlp，请检查工具目录。");
            bool youtube = IsYouTube(source);
            using var session = youtube ? youTubeLogin?.Open() : null;
            if (preferences.AudioFormat is { } audioFormat)
            {
                // Request a standalone audio stream first. A muxed source is only the fallback.
                string[] args = ["--ignore-config", "--no-plugin-dirs", "--no-playlist", "--playlist-items", "1",
                    "--no-colors", "--socket-timeout", "15", "--extractor-retries", "1", "--retries", "2",
                    "--abort-on-unavailable-fragments", "--format", "ba/b"];
                string? media = await RunDownloadAsync(source, ytDlp, ffmpeg, work, args, null, null,
                    session, false, updateTitle, updateProgress, cancellationToken, audioOnly: true).ConfigureAwait(false);
                string? input = StagedPath(work, media);
                if (input is null) throw new DownloadException("未找到可提取音频的媒体文件。");
                return await ExtractAsync(input, audioFormat).ConfigureAwait(false);
            }
            var selectionArguments = GetSelectionArguments(preferences.MaximumVideoHeight, youtube, videoOnly: preferences.VideoOnly);
            if (preferences.VideoOnly)
            {
                var track = await BilibiliDownloader.TryDownloadVideoTrackAsync(source, ytDlp, selectionArguments,
                    work, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false);
                if (track is null)
                {
                    // A CDN may not support the fast path. Keep the same video-only selector on fallback.
                    string? raw = await RunDownloadAsync(source, ytDlp, ffmpeg, work,
                        [.. selectionArguments, "--abort-on-unavailable-fragments"], preferences.MaximumVideoHeight,
                        null, null, false, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false);
                    if (StagedPath(work, raw) is not { } input) throw new DownloadException("未获取到独立的 B 站视频轨。");
                    track = (input, Path.GetFileNameWithoutExtension(input), null);
                }
                updateProgress(new(DownloadStatus.Merging, Detail: "正在封装仅视频 MP4"));
                var output = await BilibiliDownloader.RemuxVideoOnlyAsync(track.Value.File, track.Value.Title,
                    track.Value.Duration, work, ffmpeg, FindTool("ffprobe.exe") ?? throw new DownloadException("未找到 FFprobe。"),
                    cancellationToken).ConfigureAwait(false);
                return Complete(work, output);
            }
            if (BilibiliDownloader.IsVideoPage(source) &&
                await BilibiliDownloader.TryDownloadAsync(source, ytDlp, ffmpeg, selectionArguments,
                    work, updateTitle, updateProgress, cancellationToken).ConfigureAwait(false) is { } fastFile
                && Publish(work, fastFile) is { } published)
            {
                return published;
            }

            var attempt = youtube ? new YouTubeAttempt() : null;
            try
            {
                updateProgress(new(DownloadStatus.Preparing));
                string? path = await RunDownloadAsync(source, ytDlp, ffmpeg, work, selectionArguments,
                    preferences.MaximumVideoHeight, attempt, session, false, updateTitle, updateProgress,
                    cancellationToken).ConfigureAwait(false);
                return Complete(work, path);
            }
            catch (DownloadException) when (attempt is { CanRecover: true })
            {
                cancellationToken.ThrowIfCancellationRequested();
                updateProgress(new(DownloadStatus.Preparing, Detail: "连接中断，正在重新获取同画质视频…"));
                await Task.Delay(800, cancellationToken).ConfigureAwait(false);
                // A new codec or stream URL cannot safely resume a different attempt's partial files.
                var retry = Path.Combine(work, "retry");
                CreateScratchDirectory(retry);
                var args = GetSelectionArguments(preferences.MaximumVideoHeight, true, attempt.RecoverySelector());
                string? path = await RunDownloadAsync(source, ytDlp, ffmpeg, retry, args,
                    preferences.MaximumVideoHeight, new YouTubeAttempt(), session, true, updateTitle, updateProgress,
                    cancellationToken).ConfigureAwait(false);
                return Complete(retry, path);
            }
        }
        finally
        {
            if (Directory.Exists(work))
                TryDeleteDirectory(work, recursive: true);
            if (directWork is not null)
            {
                if (!completed)
                    DirectMp4Downloader.CleanupWorkForRetry(directWork);
                TryDeleteDirectory(directWork, recursive: completed);
            }
            TryDeleteDirectory(jobDirectory, recursive: false);
        }
    }

    private async Task<string> SavePostItemAsync(PostMedia media, int? maximumHeight, string work,
        Action<DownloadProgress> progress, CancellationToken token)
    {
        var ffmpeg = FindTool("ffmpeg.exe") ?? throw new DownloadException("未找到 FFmpeg，请检查工具目录。");
        if (media.ExtractorId is not { } expected)
            return await PostFile.FetchAsync(postNetwork, media, maximumHeight, work, ffmpeg, progress, token)
                .ConfigureAwait(false);

        var ytDlp = FindTool("yt-dlp.exe") ?? throw new DownloadException("未找到 yt-dlp，请检查工具目录。");
        // The normal one-click selector is untouched. This request may select one specific silent video.
        var ceiling = maximumHeight is { } h ? FormattableString.Invariant($"[height<={h}]") : "";
        string[] args = ["--ignore-config", "--no-plugin-dirs", "--yes-playlist", "--playlist-items",
            media.Number.ToString(CultureInfo.InvariantCulture), "--no-colors", "--socket-timeout", "15",
            "--abort-on-unavailable-fragments", "--extractor-retries", "1", "--retries", "2",
            "--format", $"bv*[ext=mp4]{ceiling}+ba[ext=m4a]/bv*[ext=mp4]{ceiling}",
            "--format-sort", "res,fps,vbr,abr", "--format-sort-force", "--print", "before_dl:" + ItemPrefix + "%(id)j"];
        var file = await RunDownloadAsync(media.Post.Url, ytDlp, ffmpeg, work, args, maximumHeight, null,
            null, false, _ => { }, progress, token, expectedItem: expected).ConfigureAwait(false);
        if (StagedPath(work, file) is not { } path || !media.Selection.Matches(path) || !ContainsMp4Video(path, token))
            throw new DownloadException("所选视频未能完整下载，请重新选择。");
        return path;
    }

    private async Task<string?> RunDownloadAsync(Uri source, string ytDlp, string ffmpeg, string work,
        string[] selectionArguments, int? maximumHeight, YouTubeAttempt? attempt, YouTubeSession? session,
        bool recovering, Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken cancellationToken,
        bool audioOnly = false, string? expectedItem = null)
    {
        var info = CreateToolStartInfo(ytDlp, work, selectionArguments);
        var audioAttempt = audioOnly && IsYouTube(source) ? new YouTubeAttempt() : null;
        if (!audioOnly)
        {
            foreach (var argument in new[] { "--merge-output-format", "mp4", "--remux-video", "mp4" })
                info.ArgumentList.Add(argument);
        }
        foreach (var argument in new[]
        {
            "--no-simulate", "--newline", "--progress", "--progress-delta", "0.25", "--windows-filenames",
            "--fragment-retries", attempt is null ? "2" : "4", "--ffmpeg-location", ffmpeg,
            "--output", "%(title).130B.%(ext)s",
            "--print", "before_dl:" + TitlePrefix + "%(title)j",
            "--print", "after_move:" + FilePrefix + "%(filepath)j",
            "--progress-template", "download:" + ProgressPrefix
                + (attempt is not null ? YouTubeProgress.Template :
                    "%(progress.downloaded_bytes)s:%(progress.total_bytes,progress.total_bytes_estimate)s"
                    + ":%(progress.speed)s:%(progress.eta)s:%(info.vcodec)s"),
            "--progress-template", "postprocess:" + PostProcessPrefix + "%(progress.postprocessor)s"
        })
        {
            info.ArgumentList.Add(argument);
        }
        if (attempt is not null)
        {
            foreach (string option in new[]
            {
                "--print", YouTubeProgress.PlanTemplate, "--downloader", "m3u8:native",
                "--concurrent-fragments", recovering ? "1" : "4", "--abort-on-unavailable-fragments",
                "--abort-on-error", "--retry-sleep", "fragment:exp=0.5:3", "--retry-sleep", "http:linear=1:3"
            }) info.ArgumentList.Add(option);
        }
        if (session is not null)
        {
            info.ArgumentList.Add("--cookies");
            info.ArgumentList.Add(session.FileName);
        }
        if (FindTool("node.exe") is { } node)
        {
            info.ArgumentList.Add("--js-runtimes");
            info.ArgumentList.Add("node:" + node);
        }
        EdgeYouTube.Media? browser = null;
        if (attempt is not null || audioAttempt is not null)
        {
            // A manually selected login file always takes precedence over the Edge session.
            if (session is null)
            {
                var lookup = await youTubeStarts.StartAsync(
                    () => EdgeYouTube.TryResolveAsync(source, maximumHeight, audioOnly,
                        new EdgePlayback(work, ffmpeg, FindTool("ffprobe.exe"), updateTitle, updateProgress),
                        updateProgress, cancellationToken),
                    updateProgress, cancellationToken).ConfigureAwait(false);
                browser = lookup.Result;
                if (browser?.PlayerFile is { } ready) return ready;
                if (lookup.Queried && browser is null)
                    await youTubeStarts.WaitAsync(updateProgress, cancellationToken).ConfigureAwait(false);
            }
            else
                await youTubeStarts.WaitAsync(updateProgress, cancellationToken).ConfigureAwait(false);
        }
        if (browser is not null)
        {
            info.ArgumentList.Add("--no-cache-dir");
            info.ArgumentList.Add("--load-info-json");
            info.ArgumentList.Add("-");
        }
        else
        {
            info.ArgumentList.Add("--");
            info.ArgumentList.Add(source.AbsoluteUri);
        }

        string? produced = null;
        bool itemChecked = false;
        string? diagnostic = null;
        var progressGate = new object();
        bool postProcessing = false;

        void ReportToolProgress(string line)
        {
            lock (progressGate)
            {
                if (attempt is not null && line.StartsWith(YouTubeProgress.PlanPrefix, StringComparison.Ordinal))
                {
                    attempt.Progress.ReadPlan(line[YouTubeProgress.PlanPrefix.Length..]);
                }
                else if (line.StartsWith(PostProcessPrefix, StringComparison.Ordinal))
                {
                    var processor = line[PostProcessPrefix.Length..].Trim();
                    if (processor is "Merger" or "FFmpegMerger" or "VideoRemuxer" or "FFmpegVideoRemuxer")
                    {
                        postProcessing = true;
                        updateProgress(new(DownloadStatus.Merging, Detail: processor.Contains("Remuxer", StringComparison.Ordinal)
                            ? "正在封装 MP4" : "正在合并音视频"));
                    }
                }
                else if (!postProcessing && line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
                {
                    string data = line[ProgressPrefix.Length..];
                    var progress = attempt is null ? ReadToolProgress(data) : attempt.Progress.Read(data);
                    if (progress is not null) updateProgress(progress);
                }
            }
        }

        int exitCode = await RunToolAsync(info, line =>
        {
            if (expectedItem is not null && line.StartsWith(ItemPrefix, StringComparison.Ordinal))
            {
                if (itemChecked || ReadJsonString(line[ItemPrefix.Length..]) != expectedItem)
                    throw new DownloadException("帖子内容已变化，请重新选择要保存的视频。");
                itemChecked = true;
            }
            else if (line.StartsWith(TitlePrefix, StringComparison.Ordinal))
            {
                if (ReadJsonString(line[TitlePrefix.Length..]) is { Length: > 0 } title)
                    updateTitle(title);
            }
            else if (line.StartsWith(FilePrefix, StringComparison.Ordinal))
            {
                produced = ReadJsonString(line[FilePrefix.Length..]);
            }
            else
            {
                ReportToolProgress(line);
            }
        }, line =>
        {
            ReportToolProgress(line);
            (attempt ?? audioAttempt)?.ObserveError(line);
            diagnostic = ErrorHint(line, maximumHeight, audioOnly) ?? diagnostic;
        }, cancellationToken, browser?.Input).ConfigureAwait(false);
        if (exitCode != 0 && audioAttempt is not null)
            throw audioAttempt.Failure(diagnostic, session is not null, audioOnly: true);
        if (attempt is not null && (exitCode != 0 || attempt.Progress.IncompleteVideo))
            throw attempt.Failure(diagnostic, session is not null);
        if (exitCode != 0)
            throw new DownloadException(diagnostic ?? (audioOnly ? "音频下载失败，请检查链接是否可访问。" :
                $"视频下载失败（退出代码 {exitCode}）。"));

        if (expectedItem is not null && !itemChecked)
            throw new DownloadException("没有找到所选视频，请重新读取帖子。");
        if (browser is not null && !audioOnly)
        {
            var path = StagedPath(work, produced) ?? throw new DownloadException("未找到 Edge 任务的完整视频。");
            var probe = FindTool("ffprobe.exe") ?? throw new DownloadException("未找到 FFprobe。");
            await new Mp4Info(0, browser.Duration, true).VerifyAsync("YouTube",
                new MediaFile(source, browser.Width, browser.Height), path, work, probe, cancellationToken)
                .ConfigureAwait(false);
        }
        return produced;
    }

    private static DownloadProgress? ReadToolProgress(string line)
    {
        var values = line.Split(':', 5);
        if (values.Length != 5)
            return null;

        static double? ReadNumber(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) && number >= 0 ? number : null;

        var received = ReadNumber(values[0]);
        var total = ReadNumber(values[1]);
        var speed = ReadNumber(values[2]);
        var eta = ReadNumber(values[3]);
        if (eta is null && total > received && speed is > 0)
            eta = (total - received) / speed;
        double? percent = received is { } bytes && total is > 0
            ? Math.Clamp(100 * (bytes / total.Value), 0, 99) : null;
        var remaining = eta is > 0 and < 31536000 ? TimeSpan.FromSeconds(eta.Value) : (TimeSpan?)null;
        return new(DownloadStatus.Downloading, percent, speed is > 0 ? speed : null, remaining,
            values[4] == "none" ? "正在下载音频" : "正在下载视频");
    }

    private static void EnsurePluginFolder(string directory)
    {
        if (Directory.CreateDirectory(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DownloadException("插件指定的文件夹是链接，请选择普通文件夹后重试。");
    }

    internal static void CreateScratchDirectory(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DownloadException("临时目录已被重定向，请更换下载目录后重试。");
    }

    internal static void TryDeleteDirectory(string directory, bool recursive)
    {
        try
        {
            if (!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(directory, recursive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsYouTube(Uri source) =>
        source.Host is ("youtube.com" or "youtu.be" or "youtube-nocookie.com") ||
        source.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
        source.Host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);

    internal static ProcessStartInfo CreateToolStartInfo(string executable, string work,
        IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = work
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static async Task<int> RunToolAsync(ProcessStartInfo info, Action<string> stdout,
        Action<string> stderr, CancellationToken token, byte[]? input = null)
    {
        token.ThrowIfCancellationRequested();
        if (input is not null) info.RedirectStandardInput = true;
        using var process = Process.Start(info) ?? throw new DownloadException("无法启动视频工具。");
        void StopTool()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException
                or System.ComponentModel.Win32Exception or AggregateException)
            { }
        }

        // A failed callback must not leave the child blocked on a full stdout/stderr pipe.
        async Task ReadLinesAsync(StreamReader reader, Action<string> handle)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    handle(line);
            }
            catch
            {
                StopTool();
                throw;
            }
        }

        async Task FeedInputAsync()
        {
            if (input is null) return;
            try
            {
                await using var stream = process.StandardInput.BaseStream;
                await stream.WriteAsync(input, token).ConfigureAwait(false);
            }
            catch (IOException) { StopTool(); }
        }

        using var killOnCancel = token.Register(StopTool);
        await Task.WhenAll(process.WaitForExitAsync(),
            FeedInputAsync(),
            ReadLinesAsync(process.StandardOutput, stdout),
            ReadLinesAsync(process.StandardError, stderr)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    private static string? StagedPath(string work, string? produced)
    {
        if (string.IsNullOrWhiteSpace(produced)) return null;
        var path = Path.GetFullPath(produced, work);
        // The Bilibili fast path merges its tracks in a private child of work.
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(work));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
        for (var dir = Path.GetDirectoryName(path); dir is not null && dir.Length > root.Length;
            dir = Path.GetDirectoryName(dir))
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return null;
        return path;
    }

    private static string? SaveResult(string downloadsDirectory, string work, string? produced, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(produced))
            throw new DownloadException("视频工具没有返回已完成的文件。");
        var path = StagedPath(work, produced);
        if (path is null || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || !ContainsMp4Video(path, token)) return null;
        return PublishFile(downloadsDirectory, path, Path.GetFileNameWithoutExtension(path), token);
    }

    private static string PublishFile(string downloadsDirectory, string path, string stem, CancellationToken token)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return PublishNamedFile(downloadsDirectory, path, stem, extension, token);
    }

    internal static string PublishNamedFile(string downloadsDirectory, string path, string stem, string extension, CancellationToken token)
    {
        for (var number = 1; ; number++)
        {
            token.ThrowIfCancellationRequested();
            var filename = number == 1 ? stem + extension : $"{stem} ({number}){extension}";
            var destination = Path.GetFullPath(Path.Combine(downloadsDirectory, filename));
            try
            {
                File.Move(path, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
            {
                // Keep the file already in Downloads when another job uses the same name.
            }
        }
    }

    internal static bool ContainsMp4Video(string path, CancellationToken token)
    {
        // Both audio-only and video MP4s have moov and mdat. Check the track's handler
        // and all top-level boundaries, including fragments after the first mdat.
        using var file = File.OpenRead(path);
        long length = file.Length;
        bool hasVideo = false;
        bool hasMedia = false;
        Span<byte> header = stackalloc byte[8];
        while (file.Position < length)
        {
            token.ThrowIfCancellationRequested();
            if (!ReadBox(file, length, header, out var end))
                return false;
            if (header[4..].SequenceEqual("moov"u8))
                hasVideo |= HasVideoHandler(file, end, "trakmdiahdlr"u8, token);
            if (header[4..].SequenceEqual("mdat"u8) && end > file.Position)
                hasMedia = true;
            file.Position = end;
        }
        return hasVideo && hasMedia;
    }

    // Walk only moov/trak/mdia/hdlr. The fixed path bounds recursion to three levels.
    private static bool HasVideoHandler(Stream file, long limit, ReadOnlySpan<byte> path, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        Span<byte> handler = stackalloc byte[12];
        while (file.Position < limit)
        {
            token.ThrowIfCancellationRequested();
            if (!ReadBox(file, limit, header, out var end))
                return false;
            if (header[4..].SequenceEqual(path[..4]))
            {
                if (path.Length > 4)
                {
                    if (HasVideoHandler(file, end, path[4..], token))
                        return true;
                }
                else if (end - file.Position >= handler.Length)
                {
                    file.ReadExactly(handler);
                    if (handler[8..].SequenceEqual("vide"u8))
                        return true;
                }
            }
            file.Position = end;
        }
        return false;
    }

    private static bool ReadBox(Stream file, long limit, Span<byte> header, out long end)
    {
        end = limit;
        long start = file.Position;
        if (limit - start < header.Length)
            return false;
        file.ReadExactly(header);
        ulong size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        if (size == 0)
            return true;
        if (size == 1)
        {
            Span<byte> extended = stackalloc byte[8];
            if (limit - file.Position < extended.Length)
                return false;
            file.ReadExactly(extended);
            size = BinaryPrimitives.ReadUInt64BigEndian(extended);
        }
        if (size < (ulong)(file.Position - start) || size > (ulong)(limit - start))
            return false;
        end = start + (long)size;
        return true;
    }

    internal string? FindTool(string filename)
    {
        var projectTool = Path.Combine(toolsDirectory, filename);
        if (File.Exists(projectTool))
            return Path.GetFullPath(projectTool);
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var folder = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder))
                continue;
            var path = Path.Combine(folder, filename);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static string? ReadJsonString(string value)
    {
        try { return JsonSerializer.Deserialize<string>(value); }
        catch (JsonException) { return null; }
    }

    internal static string? ErrorHint(string line, int? maximumVideoHeight, bool audioOnly)
    {
        if (!line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (line.Contains("DRM", StringComparison.OrdinalIgnoreCase))
            return "此视频受 DRM 保护。";
        if (line.Contains("account authentication is required", StringComparison.OrdinalIgnoreCase)
            || line.Contains("sign in", StringComparison.OrdinalIgnoreCase)
            || line.Contains("login", StringComparison.OrdinalIgnoreCase))
            return "网站要求登录或验证。可先试一条无需登录的公开视频。";
        if (line.Contains("requested format is not available", StringComparison.OrdinalIgnoreCase)
            || line.Contains("no video formats", StringComparison.OrdinalIgnoreCase))
            return audioOnly ? "没有可下载的音轨，请检查视频是否有声音。" :
                maximumVideoHeight is { } height ? $"此地址没有提供 {height}p 或更低画质的可下载 MP4。"
                : "此地址没有提供可下载的 MP4 格式。";
        if (line.Contains("unsupported url", StringComparison.OrdinalIgnoreCase))
            return "未识别到视频，请打开视频详情页后再试。";
        if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || line.Contains("unable to download", StringComparison.OrdinalIgnoreCase))
            return "无法从网站获取视频，请检查页面和网络后重试。";
        return null;
    }
}
