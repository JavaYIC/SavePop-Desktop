using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SavePop.Protocol;

namespace SavePop.Core;

internal static class DirectMp4Downloader
{
    private const int MaximumRanges = 8;
    private const int MinimumRangeSize = 256 * 1024;
    private const int BufferSize = 128 * 1024;
    private const int CheckpointInterval = 4 * 1024 * 1024;
    private const int HeaderSize = 16;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);
    // Edge already followed the redirects and supplied its final URL. Never follow a new
    // redirect into a different file, a login page or an internal destination.
    private static readonly HttpClient FileClient = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = MaximumRanges,
        AllowAutoRedirect = false,
        UseCookies = false
    })
    { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = MaximumRanges,
        MaxAutomaticRedirections = 8,
        UseCookies = false
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static bool IsDirectLink(Uri source) =>
        source.IsAbsoluteUri && source.Scheme is ("http" or "https") &&
        source.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    public static async Task<string?> TryDownloadAsync(Uri source, string work,
        Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        return IsDirectLink(source)
            ? await TryTransferAsync(new(source, MaximumRanges), work, updateTitle, updateProgress, token)
            : null;
    }

    internal static Task<string?> TryDownloadTrackAsync(Uri source, Uri referer, string? userAgent,
        string work, string fileName, int ranges, Action<DownloadProgress> updateProgress, CancellationToken token) =>
        TryTransferAsync(new(source, ranges, fileName, referer, userAgent), work, _ => { }, updateProgress, token);

    internal static void CleanupWorkForRetry(string work) => Mp4ResumeCheckpoint.CleanupWorkForRetry(work);

    internal static async Task<string> TransferFileAsync(Uri source, BrowserFile file, string work,
        Action<DownloadProgress> report, CancellationToken token, bool requireResume = false, string? earlier = null,
        bool reconnecting = false) =>
        await TryTransferAsync(new(source, MaximumRanges, File: file, RequireResume: requireResume, Earlier: earlier,
            Reconnecting: reconnecting),
            work, _ => { }, report, token)
            ?? throw new DownloadException("下载内容与浏览器中的文件不符。");

    private static async Task<string?> TryTransferAsync(MediaSource source, string work,
        Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        bool keepCheckpoint = source.FileName is null;
        bool resumeOnly = source.RequireResume || source.Reconnecting;
        ParallelSource? parallel = null;
        using (var probe = await SendAsync(source, source.Url, new RangeHeaderValue(0, 0), null, token))
        {
            if (probe.StatusCode == HttpStatusCode.OK)
            {
                if (resumeOnly)
                    throw new DownloadException("服务器不再支持分段续传，已保留原断点。");
                if (keepCheckpoint)
                    Mp4ResumeCheckpoint.Discard(work);
                return await SaveWholeAsync(probe, source, work, updateTitle, updateProgress, token);
            }

            if (probe.StatusCode == HttpStatusCode.PartialContent)
            {
                if (!AcceptContent(probe, source))
                {
                    if (resumeOnly)
                        throw new DownloadException("新链接的文件大小或类型不符。");
                    if (keepCheckpoint)
                        Mp4ResumeCheckpoint.Discard(work);
                    return null;
                }

                var size = probe.Content.Headers.ContentRange?.Length;
                if (size is > 0 && (keepCheckpoint || size >= 2 * MinimumRangeSize) &&
                    MatchesRange(probe, 0, 0, size.Value) &&
                    GetValidator(probe) is { } validator && await CheckProbeByteAsync(probe, token, source.File is not null))
                {
                    parallel = new ParallelSource(source, probe.RequestMessage?.RequestUri ?? source.Url,
                        size.Value, validator, StagingName(source, probe));
                }
            }
            else if (source.Reconnecting && probe.Headers.RetryAfter is null &&
                probe.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                // A temporary URL can expire while the network is offline.
                throw new FileLinkRejectedException(probe.StatusCode);
            }
            else if (probe.StatusCode is not (HttpStatusCode.BadRequest or
                                                  HttpStatusCode.RequestedRangeNotSatisfiable))
            {
                throw UnexpectedStatus(probe);
            }
        }

        if (source.RequireResume && parallel?.Validator.EntityTag is null)
            throw new DownloadException("无法核对新链接的文件版本。");
        if (source.Reconnecting && parallel is null)
            throw new DownloadException("无法核对文件版本，已保留原断点。");
        if (parallel is not null)
        {
            int count = (int)Math.Clamp(parallel.Length / MinimumRangeSize, 1, source.Ranges);
            if (source.File is not null && !source.RequireResume && source.Earlier is { } earlier &&
                parallel.Validator.EntityTag is not null)
                Mp4ResumeCheckpoint.TryAdopt(work, earlier, GetFingerprint(parallel, count));
            var checkpoint = keepCheckpoint
                ? Mp4ResumeCheckpoint.Open(work, GetFingerprint(parallel, count), parallel.Length, count, resumeOnly)
                : null;
            string staging = checkpoint?.PartPath ?? Path.Combine(work, parallel.FileName + ".part");
            updateTitle(Path.GetFileNameWithoutExtension(parallel.FileName));
            var result = await TrySaveRangesAsync(parallel, staging, checkpoint, count, updateProgress, token);
            if (result == RangeResult.Completed)
            {
                token.ThrowIfCancellationRequested();
                string file = Path.Combine(work, parallel.FileName);
                File.Move(staging, file);
                if (keepCheckpoint)
                    Mp4ResumeCheckpoint.Discard(work);
                return file;
            }

            if (source.File is not null && (result == RangeResult.Interrupted || resumeOnly))
                throw new DownloadException(result == RangeResult.Interrupted ?
                    "下载连接中断，已保留可用断点。" : "续传时文件版本或内容发生变化。");
            if (!keepCheckpoint)
                File.Delete(staging);
            else if (result == RangeResult.Rejected)
                Mp4ResumeCheckpoint.Discard(work);
        }
        else if (keepCheckpoint)
        {
            Mp4ResumeCheckpoint.Discard(work);
        }

        using var whole = await SendAsync(source, source.Url, null, null, token);
        if (whole.StatusCode != HttpStatusCode.OK)
            throw UnexpectedStatus(whole);
        var fallback = await SaveWholeAsync(whole, source, work, updateTitle, updateProgress, token);
        if (fallback is not null && keepCheckpoint)
            Mp4ResumeCheckpoint.Discard(work);
        return fallback;
    }

    private static string GetFingerprint(ParallelSource source, int count)
    {
        // A renewed query is usable only within this job, for the same resource and strong ETag.
        var identity = source.Media.File is { } file && source.Validator.EntityTag is not null
            ? FormattableString.Invariant($"file\n{source.Url.GetLeftPart(UriPartial.Path)}\n{file.Site}\n{file.Name}\n{source.Validator}\n{source.Length}\n{count}")
            : FormattableString.Invariant($"{source.Media.Url.AbsoluteUri}\n{source.Url.AbsoluteUri}\n{source.Validator}\n{source.Length}\n{count}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static async Task<HttpResponseMessage> SendAsync(MediaSource source, Uri url,
        RangeHeaderValue? range, RangeConditionHeaderValue? validator, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        request.Headers.Referrer = source.Referer;
        if (source.UserAgent is { Length: > 0 } userAgent)
            request.Headers.UserAgent.TryParseAdd(userAgent);
        request.Headers.Range = range;
        request.Headers.IfRange = validator;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(IdleTimeout);
        try
        {
            var client = source.File is null ? Client : FileClient;
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("直链服务器响应超时。", transientNetwork: true);
        }
        catch (HttpRequestException error)
        {
            token.ThrowIfCancellationRequested();
            throw new DownloadException("无法连接直链服务器。", transientNetwork: error.HttpRequestError is
                HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                HttpRequestError.ResponseEnded or HttpRequestError.ProxyTunnelError or HttpRequestError.Unknown);
        }
    }

    private static async Task<bool> CheckProbeByteAsync(HttpResponseMessage probe, CancellationToken token, bool file)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var body = await OpenBodyAsync(probe, token);
            var bytes = new byte[2];
            return await ReadBodyAsync(body, bytes, timeout, token) == 1 &&
                   await ReadBodyAsync(body, bytes, timeout, token) == 0;
        }
        catch (DownloadException error) when (!file || !error.TransientNetwork)
        {
            return false;
        }
    }

    private static async Task<RangeResult> TrySaveRangesAsync(ParallelSource source, string staging,
        Mp4ResumeCheckpoint? checkpoint, int count, Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        long span = source.Length / count;
        using var output = File.OpenHandle(staging, checkpoint?.Resuming == true ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.RandomAccess);
        using var siblings = CancellationTokenSource.CreateLinkedTokenSource(token);
        var hashes = new IncrementalHash?[count];
        var restored = new long[count];
        try
        {
            if (checkpoint is not null)
            {
                for (int index = 0; index < count; index++)
                {
                    var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    hashes[index] = hash;
                    restored[index] = await checkpoint.RestoreAsync(output, index, index * span, hash, token);
                }
            }

            var progress = new TransferProgress(source.Length, updateProgress, restored.Sum());
            var tasks = new Task[count];
            for (int index = 0; index < count; index++)
            {
                long start = index * span;
                long end = index == count - 1 ? source.Length - 1 : start + span - 1;
                tasks[index] = SaveRangeAsync(source, output, start, end, restored[index], checkpoint,
                    index, hashes[index], progress, siblings);
            }

            var all = Task.WhenAll(tasks);
            try
            {
                await all;
            }
            catch
            {
                var errors = all.Exception?.Flatten().InnerExceptions;
                bool rejected = errors?.Any(error => error is RangeRejectedException) == true;
                if (rejected)
                    checkpoint?.Invalidate();
                else
                    checkpoint?.Flush(output);

                token.ThrowIfCancellationRequested();
                // Never restart the whole transfer after a disk error or a server request to back off.
                var fatal = errors?.FirstOrDefault(error =>
                    error is not (DownloadException { RetryLater: false } or RangeRejectedException));
                if (fatal is FileLinkRejectedException denied)
                    denied.Restored = restored.Sum();
                if (fatal is not null)
                    ExceptionDispatchInfo.Throw(fatal);
                if (source.Media.File is not null && !rejected &&
                    errors?.OfType<DownloadException>().FirstOrDefault() is { } interrupted)
                    throw new DownloadException(interrupted.Message + " 已保留可用断点。",
                        transientNetwork: interrupted.TransientNetwork);
                return rejected ? RangeResult.Rejected : RangeResult.Interrupted;
            }

            // Keep a completed set of ranges if the caller cancels before publishing the finished file.
            checkpoint?.Flush(output);
            var header = new byte[(int)Math.Min(HeaderSize, source.Length)];
            if (RandomAccess.GetLength(output) != source.Length ||
                await RandomAccess.ReadAsync(output, header, 0, token) != header.Length ||
                !AcceptHeader(source.Media, header, source.Length))
                return RangeResult.Rejected;

            return RangeResult.Completed;
        }
        finally
        {
            foreach (var hash in hashes)
                hash?.Dispose();
        }
    }

    private static async Task SaveRangeAsync(ParallelSource source, SafeFileHandle output,
        long start, long end, long restored, Mp4ResumeCheckpoint? checkpoint, int index, IncrementalHash? hash,
        TransferProgress progress, CancellationTokenSource siblings)
    {
        long position = start + restored;
        if (position > end)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var token = siblings.Token;
        long captured = position;
        bool validated = false;
        bool complete = false;
        async Task ReceiveRangeAsync()
        {
            using var response = await SendAsync(source.Media, source.Url, new RangeHeaderValue(position, end),
                source.Validator, token);
            // A denied request says nothing about the bytes previously validated. Never
            // invalidate them or retry an expired ticket as a full, unbounded GET.
            if (source.Media.File is not null &&
                response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                if (response.Headers.RetryAfter is null && source.Validator.EntityTag is not null)
                    throw new FileLinkRejectedException(response.StatusCode);
                throw UnexpectedStatus(response);
            }
            if ((int)response.StatusCode >= 500 ||
                response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
            {
                throw UnexpectedStatus(response);
            }

            if (!MatchesRange(response, position, end, source.Length) || !AcceptContent(response, source.Media) ||
                response.RequestMessage?.RequestUri != source.Url ||
                !MatchesValidator(response, source.Validator))
            {
                throw new RangeRejectedException();
            }

            validated = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var body = await OpenBodyAsync(response, token);
            while (position <= end)
            {
                int limit = (int)Math.Min(BufferSize, end - position + 1);
                int read = await ReadBodyAsync(body, buffer.AsMemory(0, limit), timeout, token);
                if (read == 0)
                    throw new DownloadException("文件分段提前结束。", transientNetwork: true);
                await RandomAccess.WriteAsync(output, buffer.AsMemory(0, read), position, token);
                position += read;
                if (hash is not null)
                {
                    hash.AppendData(buffer.AsSpan(0, read));
                    if (position <= end && position - captured >= CheckpointInterval)
                    {
                        checkpoint!.Capture(output, index, position - start, hash);
                        captured = position;
                    }
                }
                progress.Add(read);
            }

            if (await ReadBodyAsync(body, buffer.AsMemory(0, 1), timeout, token) != 0)
                throw new RangeRejectedException();
            complete = true;
        }
        try
        {
            int stalled = 0;
            for (int reconnects = 0; ; reconnects++)
            {
                long before = position;
                try
                {
                    await ReceiveRangeAsync();
                    break;
                }
                catch (DownloadException error) when (!error.RetryLater && position <= end &&
                    !token.IsCancellationRequested && (source.Media.File is not null ?
                        reconnects < 32 : reconnects == 0 && position > before))
                {
                    // Some networks truncate long responses. A brief failure before
                    // the first byte should not cancel the other seven healthy writers.
                    // Reset the budget only after substantial, validated progress.
                    if (source.Media.File is not null)
                    {
                        stalled = position - before >= CheckpointInterval ? 0 : stalled + 1;
                        if (stalled > 2) throw;
                    }
                    await Task.Delay(stalled switch { 1 => 750, 2 => 2000, _ => 250 }, token);
                }
            }
        }
        catch
        {
            siblings.Cancel();
            throw;
        }
        finally
        {
            if (validated && hash is not null && position > captured && (position <= end || complete))
                checkpoint!.Capture(output, index, position - start, hash);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string?> SaveWholeAsync(HttpResponseMessage response, MediaSource source,
        string work, Action<string> updateTitle, Action<DownloadProgress> updateProgress, CancellationToken token)
    {
        if (!AcceptContent(response, source))
            return null;

        long? length = response.Content.Headers.ContentLength;
        if (response.Content.Headers.ContentRange is { } range)
        {
            if (range.From != 0 || range.Length is not > 0 || range.To != range.Length - 1 ||
                length is not null && range.Length != length)
                throw new DownloadException("服务器只返回了部分内容，无法保存完整文件。");
            length = range.Length;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var body = await OpenBodyAsync(response, token);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            if (source.File is { Bytes: > 0 } file) length ??= file.Bytes;
            int needed = (int)Math.Min(HeaderSize, length ?? HeaderSize);
            int headerLength = 0;
            while (headerLength < needed)
            {
                int read = await ReadBodyAsync(body,
                    buffer.AsMemory(headerLength, needed - headerLength), timeout, token);
                if (read == 0)
                    return null;
                headerLength += read;
            }
            if (!AcceptHeader(source, buffer.AsSpan(0, needed), length))
                return null;

            string fileName = StagingName(source, response);
            updateTitle(Path.GetFileNameWithoutExtension(fileName));
            string path = Path.Combine(work, fileName);
            var progress = new TransferProgress(length, updateProgress);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long written = needed;
            await output.WriteAsync(buffer.AsMemory(0, needed), token);
            progress.Add(needed);
            int next;
            while ((next = await ReadBodyAsync(body, buffer.AsMemory(0, BufferSize), timeout, token)) > 0)
            {
                if (length is not null && next > length - written)
                    throw new DownloadException("文件超过了服务器声明的长度。");
                await output.WriteAsync(buffer.AsMemory(0, next), token);
                written += next;
                progress.Add(next);
            }

            if (length is not null && written != length)
                throw new DownloadException("文件的实际长度和服务器声明的不一致。");
            return path;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<Stream> OpenBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(token);
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            throw new DownloadException("无法读取直链服务器返回的文件。", transientNetwork: true);
        }
    }

    private static async ValueTask<int> ReadBodyAsync(Stream body, Memory<byte> bytes,
        CancellationTokenSource timeout, CancellationToken token)
    {
        timeout.CancelAfter(IdleTimeout);
        try
        {
            return await body.ReadAsync(bytes, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DownloadException("直链服务器长时间没有发送数据。", transientNetwork: true);
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            token.ThrowIfCancellationRequested();
            throw new DownloadException("接收文件时，服务器连接中断。", transientNetwork: true);
        }
        finally
        {
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static bool MatchesRange(HttpResponseMessage response, long start, long end, long total)
    {
        var range = response.Content.Headers.ContentRange;
        var length = response.Content.Headers.ContentLength;
        return response.StatusCode == HttpStatusCode.PartialContent &&
               range is not null && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
               range.From == start && range.To == end && range.Length == total &&
               (length is null || length == end - start + 1);
    }

    private static RangeConditionHeaderValue? GetValidator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } etag)
            return etag.IsWeak ? null : new RangeConditionHeaderValue(etag);

        // RFC 9110 §8.8.2.2 permits this date to act as a strong validator.
        if (response.Content.Headers.LastModified is { } modified &&
            response.Headers.Date is { } date && date - modified >= TimeSpan.FromMinutes(1))
        {
            return new RangeConditionHeaderValue(modified);
        }
        return null;
    }

    private static bool MatchesValidator(HttpResponseMessage response, RangeConditionHeaderValue validator) =>
        validator.EntityTag is { } tag
            ? tag.Equals(response.Headers.ETag)
            : response.Content.Headers.LastModified == validator.Date;

    private static string StagingName(MediaSource source, HttpResponseMessage response) =>
        source.File is not null ? "payload.tmp" : source.FileName ?? GetFileName(response, source.Url);

    private static bool AcceptContent(HttpResponseMessage response, MediaSource source)
    {
        var headers = response.Content.Headers;
        string mediaType = headers.ContentType?.MediaType ?? "";
        if (!headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (source.File is { } file)
        {
            long? size = headers.ContentRange?.Length ?? headers.ContentLength;
            return (size is > 0 || file.Bytes > 0) && (file.Bytes == 0 || size is null || file.Bytes == size) &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                (!mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) &&
                (!mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        }
        return !mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
               !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
               !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AcceptHeader(MediaSource source, ReadOnlySpan<byte> bytes, long? length) =>
        source.File is { } file ? BrowserFileDownloader.MatchesHeader(file.Name, bytes)
            : bytes.Length >= HeaderSize && HasMp4Header(bytes, length);

    private static bool HasMp4Header(ReadOnlySpan<byte> header, long? length)
    {
        // ISO Base Media File Format starts with a file type box. Do not publish HTML error bodies.
        if (!header[4..8].SequenceEqual("ftyp"u8))
            return false;
        ulong boxLength = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        ulong minimum = HeaderSize;
        if (boxLength == 1)
        {
            boxLength = BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
            minimum += sizeof(ulong);
        }
        return boxLength >= minimum && (length is null || boxLength <= (ulong)length.Value);
    }

    private static string GetFileName(HttpResponseMessage response, Uri source)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        string candidate = disposition?.FileNameStar ?? disposition?.FileName ??
            Uri.UnescapeDataString(Path.GetFileName((response.RequestMessage?.RequestUri ?? source).AbsolutePath));
        string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(candidate.Replace('\\', '/').Trim('"')));
        return GetMp4FileName(stem);
    }

    internal static string GetMp4FileName(string stem) => SafeFileStem(stem) + ".mp4";

    internal static string SafeFileStem(string stem)
    {
        var invalid = Path.GetInvalidFileNameChars();
        stem = new string(stem.Select(ch => char.IsControl(ch) || invalid.Contains(ch) ? '_' : ch)
            .Take(112).ToArray()).Trim(' ', '.');
        if (stem.Length > 0 && char.IsHighSurrogate(stem[^1])) stem = stem[..^1].TrimEnd(' ', '.');
        string device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
              device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3])))
        {
            stem = "_" + stem;
        }

        return stem.Length == 0 ? "视频" : stem;
    }

    private static DownloadException UnexpectedStatus(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not null
            ? new($"服务器暂时限制下载（HTTP {(int)response.StatusCode}），请稍后重试。", retryLater: true)
            : new($"直链服务器没有返回完整文件（HTTP {(int)response.StatusCode}）。");

    private sealed record MediaSource(Uri Url, int Ranges, string? FileName = null, Uri? Referer = null,
        string? UserAgent = null, BrowserFile? File = null, bool RequireResume = false, string? Earlier = null,
        bool Reconnecting = false);

    private sealed record ParallelSource(MediaSource Media, Uri Url, long Length,
        RangeConditionHeaderValue Validator, string FileName);

    private enum RangeResult { Completed, Interrupted, Rejected }

    private sealed class RangeRejectedException : Exception;
    internal sealed class FileLinkRejectedException(HttpStatusCode code) : Exception
    {
        public HttpStatusCode Code { get; } = code;
        public long Restored { get; set; }
    }

    private sealed class TransferProgress
    {
        private readonly object gate = new();
        private readonly long? length;
        private readonly long restored;
        private readonly Action<DownloadProgress> notify;
        private long received;
        private long previousBytes;
        private double? speed;
        private long lastReport = Stopwatch.GetTimestamp();

        public TransferProgress(long? length, Action<DownloadProgress> notify, long restored = 0)
        {
            this.length = length;
            this.notify = notify;
            this.restored = restored;
            if (restored > 0)
                Report();
        }

        public void Add(int bytes)
        {
            lock (gate)
            {
                received += bytes;
                long now = Stopwatch.GetTimestamp();
                double elapsed = Stopwatch.GetElapsedTime(lastReport, now).TotalSeconds;
                if (elapsed < 0.2)
                    return;

                double sample = (received - previousBytes) / elapsed;
                speed = speed is { } previous ? 0.65 * previous + 0.35 * sample : sample;
                lastReport = now;
                previousBytes = received;
                Report();
            }
        }

        private void Report()
        {
            long transferred = restored + received;
            double? percent = length is > 0 ? Math.Min(99, 100.0 * transferred / length.Value) : null;
            TimeSpan? remaining = null;
            if (length is > 0 && speed is > 0)
            {
                double seconds = Math.Max(0, length.Value - transferred) / speed.Value;
                if (seconds < TimeSpan.MaxValue.TotalSeconds - 1)
                    remaining = TimeSpan.FromSeconds(seconds);
            }
            notify(new(DownloadStatus.Downloading, percent, speed, remaining, TotalBytes: length));
        }
    }
}
