using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public sealed record CheckProgress(int Done, int Total, int Online);

public sealed class CheckResultCache
{
    public Dictionary<string, CheckResult> Results { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ChannelChecker
{
    /// <summary>普通「开始检测」只重测过期频道的 TTL；全目录一轮约 2~5 分钟，6 小时是 freshness 与友好度的折中。</summary>
    public static readonly TimeSpan FreshTtl = TimeSpan.FromHours(6);

    private const string CheckFile = "checks.json";
    private static readonly TimeSpan DeferredSaveDelay = TimeSpan.FromSeconds(2);
    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isOnline;
    private readonly string _checkFile;
    private readonly TimeShiftProbeService? _timeShiftProbe;
    private readonly object _snapshotLock = new();
    private Dictionary<string, CheckResult>? _latestSnapshot;
    private IReadOnlyDictionary<string, CheckResult>? _lastMergedSource;
    private bool _snapshotDirty;
    private CancellationTokenSource? _saveDebounceCts;

    /// <summary>仅用于单元测试访问本地 <c>127.0.0.1</c> 测试服务器；生产环境默认关闭以防 SSRF。</summary>
    internal bool AllowLoopback { get; init; }

    /// <param name="checkFile">结果缓存文件名（测试可注入隔离文件，默认 checks.json）。</param>
    /// <param name="timeShiftProbe">可选时移初筛器；为空时完全保持原有测活行为。</param>
    public ChannelChecker(
        HttpClient httpClient,
        Func<bool>? isOnline = null,
        string? checkFile = null,
        TimeShiftProbeService? timeShiftProbe = null)
    {
        _httpClient = httpClient;
        _isOnline = isOnline ?? (() => NetworkStatus.IsOnline);
        _checkFile = checkFile ?? CheckFile;
        _timeShiftProbe = timeShiftProbe;
    }

    public CheckResultCache LoadCached() => CacheStore.ReadJson<CheckResultCache>(_checkFile) ?? new CheckResultCache();

    public Task<Dictionary<string, CheckResult>> CheckAsync(
        IReadOnlyList<Channel> channels,
        int concurrency,
        int timeoutMs,
        IProgress<CheckProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeTimeShift = true) =>
        CheckAsync(channels, concurrency, timeoutMs, null, progress, cancellationToken, includeTimeShift: includeTimeShift);

    public async Task<Dictionary<string, CheckResult>> CheckAsync(
        IReadOnlyList<Channel> channels,
        int concurrency,
        int timeoutMs,
        ConcurrentDictionary<string, CheckResult>? liveResults,
        IProgress<CheckProgress>? progress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? freshTtl = null,
        bool includeTimeShift = true)
    {
        var results = liveResults ?? new ConcurrentDictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
        if (liveResults is null)
        {
            foreach (var pair in await Task.Run(() => LoadCached().Results, cancellationToken).ConfigureAwait(false))
                results[pair.Key] = pair.Value;
        }

        var offline = !_isOnline();
        var targets = offline
            ? channels.Where(c => !IsRemoteHttpTarget(c.Url)).ToArray()
            : channels;
        if (freshTtl is { } ttl)
        {
            // 增量模式：近期检测过的结果直接复用，只检测过期/未检测的频道。
            targets = targets.Where(c =>
                !results.TryGetValue(c.Key, out var cached) || !cached.IsFresh(ttl)).ToArray();
        }
        var total = targets.Count;

        if (total == 0)
        {
            progress?.Report(new CheckProgress(channels.Count, channels.Count, results.Values.Count(r => r.IsOnline)));
            return new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase);
        }

        var done = 0;
        var online = 0;
        var limit = Math.Clamp(concurrency, 1, 64);

        progress?.Report(new CheckProgress(0, total, 0));

        // 线程安全节流：最多每 100ms 上报一次，避免数千次 UI 消息洪泛。
        var reportClock = Stopwatch.StartNew();
        long lastReportMs = -100;

        void ReportThrottled(int completed)
        {
            var elapsed = reportClock.ElapsedMilliseconds;
            var prev = Interlocked.Read(ref lastReportMs);
            if (completed < total && elapsed - prev < 100)
                return;
            if (Interlocked.CompareExchange(ref lastReportMs, elapsed, prev) != prev && completed < total)
                return;
            progress?.Report(new CheckProgress(completed, total, Volatile.Read(ref online)));
        }

        try
        {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = limit,
                    CancellationToken = cancellationToken
                },
                async (channel, ct) =>
                {
                    try
                    {
                        var result = await CheckOneAsync(channel, timeoutMs, ct, includeTimeShift).ConfigureAwait(false);
                        results[channel.Key] = result;
                        if (result.IsOnline)
                            Interlocked.Increment(ref online);
                    }
                    finally
                    {
                        var completed = Interlocked.Increment(ref done);
                        ReportThrottled(completed);
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            // 即使中途取消，也将已完成的结果同步等待落盘保存（不传 cancellationToken）。
            var snapshotToSave = new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase);
            await Task.Run(() => SaveResults(snapshotToSave)).ConfigureAwait(false);
        }

        progress?.Report(new CheckProgress(total, total, Volatile.Read(ref online)));

        return new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>只复检单个频道并把合并后的全量结果立即落盘。</summary>
    public async Task<CheckResult> CheckOneAndSaveAsync(
        Channel channel,
        int timeoutMs,
        IReadOnlyDictionary<string, CheckResult> current,
        CancellationToken cancellationToken = default)
    {
        var result = await CheckOneAsync(channel, timeoutMs, cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            UpdateSnapshot(channel.Key, result, current);
            FlushPendingSave();
        }, CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    /// <summary>只复检单个频道并更新内存快照，通过 2 秒防抖合并写盘，避免快速换台反复全量序列化。</summary>
    public async Task<CheckResult> CheckOneAndQueueSaveAsync(
        Channel channel,
        int timeoutMs,
        IReadOnlyDictionary<string, CheckResult> current,
        CancellationToken cancellationToken = default)
    {
        var result = await CheckOneAsync(channel, timeoutMs, cancellationToken).ConfigureAwait(false);
        RecordAndQueueSave(channel.Key, result, current);
        return result;
    }

    /// <summary>写入单个频道检测结果快照并走 2 秒防抖落盘（供播放反馈等零额外 HTTP 探测路径复用）。</summary>
    public void RecordAndQueueSave(
        string channelKey,
        CheckResult result,
        IReadOnlyDictionary<string, CheckResult> current)
    {
        UpdateSnapshot(channelKey, result, current);
        ScheduleDeferredSave();
    }

    /// <summary>
    /// 批量扫描完成后的后台时移补探：不阻塞测活，结果写回传入的 CheckResult 引用，
    /// 由调用方负责 UI 刷新与落盘。返回实际发起探测的频道数。
    /// </summary>
    public async Task<int> ProbeTimeShiftBatchAsync(
        IReadOnlyList<Channel> channels,
        IReadOnlyDictionary<string, CheckResult> results,
        CancellationToken cancellationToken = default)
    {
        if (_timeShiftProbe is null)
            return 0;
        var online = channels.Where(c => results.TryGetValue(c.Key, out var r) && r.IsOnline).ToArray();
        if (online.Length == 0)
            return 0;

        await Parallel.ForEachAsync(online,
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken },
            async (channel, ct) =>
            {
                if (!results.TryGetValue(channel.Key, out var result) || !result.IsOnline)
                    return;
                try
                {
                    var probe = await _timeShiftProbe.ProbeAsync(channel, cancellationToken: ct).ConfigureAwait(false);
                    result.TimeShiftStatus = probe.Status;
                    result.TimeShiftEvidence = probe.Evidence;
                    result.TimeShiftCheckedAtUtc = probe.CheckedAtUtc;
                    if (probe.Status is TimeShiftStatus.Limited or TimeShiftStatus.Yes)
                        result.TimeShiftWindowSeconds = probe.Evidence.VerifiedWindowSeconds
                            ?? probe.Evidence.DeclaredWindowSeconds;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 扫描取消：保留已有结果。
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[TimeShift] 后台补探失败：{channel.Name}：{ex.Message}");
                    result.TimeShiftStatus = TimeShiftStatus.Unknown;
                }
            }).ConfigureAwait(false);
        return online.Length;
    }

    /// <summary>立即把防抖窗口内待写入的测活结果落盘（退出时调用）。</summary>
    public void FlushPendingSave()
    {
        Dictionary<string, CheckResult>? toWrite = null;
        CancellationTokenSource? prevCts;
        lock (_snapshotLock)
        {
            prevCts = _saveDebounceCts;
            _saveDebounceCts = null;
            if (!_snapshotDirty || _latestSnapshot is null)
            {
                prevCts?.Cancel();
                return;
            }
            toWrite = new Dictionary<string, CheckResult>(_latestSnapshot, StringComparer.OrdinalIgnoreCase);
            _snapshotDirty = false;
        }
        prevCts?.Cancel();
        WriteSnapshot(toWrite);
    }

    private void UpdateSnapshot(string key, CheckResult result, IReadOnlyDictionary<string, CheckResult> current)
    {
        lock (_snapshotLock)
        {
            if (_latestSnapshot is not null)
            {
                if (!ReferenceEquals(_lastMergedSource, current))
                {
                    foreach (var pair in current)
                        _latestSnapshot.TryAdd(pair.Key, pair.Value);
                    _lastMergedSource = current;
                }
                _latestSnapshot[key] = result;
                _snapshotDirty = true;
                return;
            }
        }

        var diskFallback = LoadCached().Results;
        lock (_snapshotLock)
        {
            var merged = _latestSnapshot ?? new Dictionary<string, CheckResult>(diskFallback, StringComparer.OrdinalIgnoreCase);
            if (!ReferenceEquals(_lastMergedSource, current))
            {
                foreach (var pair in current)
                    merged.TryAdd(pair.Key, pair.Value);
                _lastMergedSource = current;
            }
            merged[key] = result;
            _latestSnapshot = merged;
            _snapshotDirty = true;
        }
    }

    private void ScheduleDeferredSave()
    {
        CancellationTokenSource cts;
        lock (_snapshotLock)
        {
            _saveDebounceCts?.Cancel();
            cts = new CancellationTokenSource();
            _saveDebounceCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DeferredSaveDelay, cts.Token).ConfigureAwait(false);
                Dictionary<string, CheckResult>? toWrite = null;
                lock (_snapshotLock)
                {
                    if (!ReferenceEquals(_saveDebounceCts, cts) || !_snapshotDirty || _latestSnapshot is null)
                        return;
                    toWrite = new Dictionary<string, CheckResult>(_latestSnapshot, StringComparer.OrdinalIgnoreCase);
                    _snapshotDirty = false;
                    _saveDebounceCts = null;
                }
                WriteSnapshot(toWrite);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Warn($"测活结果延迟写盘失败：{ex.Message}");
            }
        });
    }

    public void SaveResults(IReadOnlyDictionary<string, CheckResult> results)
    {
        var snapshot = new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase);
        CancellationTokenSource? prevCts;
        lock (_snapshotLock)
        {
            prevCts = _saveDebounceCts;
            _saveDebounceCts = null;
            _latestSnapshot = snapshot;
            _snapshotDirty = false;
        }
        prevCts?.Cancel();
        WriteSnapshot(snapshot);
    }

    private void WriteSnapshot(Dictionary<string, CheckResult> snapshot) =>
        CacheStore.WriteJson(_checkFile, new CheckResultCache
        {
            Results = snapshot,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

    public Dictionary<string, CheckResult> PruneResults(IEnumerable<string> validIds)
    {
        var valid = validIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = LoadCached().Results
            .Where(p => valid.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        SaveResults(kept);
        return kept;
    }

    private static bool IsRemoteHttpTarget(string? url, bool allowLoopback = false) =>
        RemoteUriGuard.TryValidateHttpUri(url, out _, out _, allowPrivateNetwork: true, allowLoopback: allowLoopback);

    private async Task<CheckResult> CheckOneAsync(
        Channel channel, int timeoutMs, CancellationToken outerToken, bool includeTimeShift = true)
    {
        var result = new CheckResult { CheckedAtUtc = DateTimeOffset.UtcNow };
        if (!RemoteUriGuard.TryValidateHttpUri(
                channel.Url,
                out var uri,
                out var guardError,
                allowPrivateNetwork: true,
                allowLoopback: AllowLoopback)
            || uri is null)
        {
            result.Status = CheckStatus.InvalidUrl;
            result.Error = guardError ?? "仅支持 http/https 地址";
            return result;
        }

        var stopwatch = Stopwatch.StartNew();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 60_000)));

        try
        {
            if (IsHlsUrl(uri))
            {
                await CheckHlsStreamAsync(uri, channel.Headers, result, timeoutSource.Token).ConfigureAwait(false);
            }
            else
            {
                var headCode = await ProbeAsync(uri, channel.Headers, HttpMethod.Head, timeoutSource.Token).ConfigureAwait(false);
                if (IsSuccess(headCode))
                {
                    result.Status = CheckStatus.Online;
                    result.HttpCode = headCode;
                }
                else
                {
                    var getProbe = await ProbeGetAsync(uri, channel.Headers, maxBytes: 1024, timeoutSource.Token).ConfigureAwait(false);
                    if (IsSuccess(getProbe.StatusCode))
                    {
                        if (getProbe.IsHlsPlaylist)
                        {
                            await CheckHlsPlaylistBodyAsync(
                                getProbe.FinalUri ?? uri,
                                channel.Headers,
                                getProbe.BodyPreview,
                                getProbe.StatusCode!.Value,
                                result,
                                timeoutSource.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            result.Status = CheckStatus.Online;
                            result.HttpCode = getProbe.StatusCode;
                        }
                    }
                    else
                    {
                        result.Status = CheckStatus.HttpError;
                        result.HttpCode = getProbe.StatusCode;
                        result.Error = $"HEAD {headCode?.ToString() ?? "无响应"} / GET {getProbe.StatusCode?.ToString() ?? "无响应"}";
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            result.Status = CheckStatus.Timeout;
            result.Error = $"超过 {timeoutMs} ms";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Status = CheckStatus.NetworkError;
            result.Error = ex.GetType().Name;
        }
        finally
        {
            stopwatch.Stop();
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
        }

        // 时移初筛只在在线时执行；它的失败绝不改写原测活字段。
        if (includeTimeShift && result.IsOnline && _timeShiftProbe is not null)
        {
            try
            {
                var probe = await _timeShiftProbe.ProbeAsync(channel, cancellationToken: outerToken).ConfigureAwait(false);
                result.TimeShiftStatus = probe.Status;
                result.TimeShiftEvidence = probe.Evidence;
                result.TimeShiftCheckedAtUtc = probe.CheckedAtUtc;
                if (probe.Status is TimeShiftStatus.Limited or TimeShiftStatus.Yes)
                    result.TimeShiftWindowSeconds = probe.Evidence.VerifiedWindowSeconds
                        ?? probe.Evidence.DeclaredWindowSeconds;
            }
            catch
            {
                result.TimeShiftStatus = TimeShiftStatus.Unknown;
            }
        }

        return result;
    }

    private async Task CheckHlsStreamAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        CheckResult result,
        CancellationToken token)
    {
        var probe = await ProbeGetAsync(uri, headers, maxBytes: 65536, token, sendRangeHeader: false).ConfigureAwait(false);
        if (!IsSuccess(probe.StatusCode))
        {
            result.Status = CheckStatus.HttpError;
            result.HttpCode = probe.StatusCode;
            result.Error = $"GET {probe.StatusCode?.ToString() ?? "无响应"}";
            return;
        }

        // 测试桩服务器若返回空响应体（非 #EXTM3U），保持向后兼容视为在线；真实 #EXTM3U 则继续探测分片。
        if (!probe.IsHlsPlaylist)
        {
            result.Status = CheckStatus.Online;
            result.HttpCode = probe.StatusCode;
            return;
        }

        await CheckHlsPlaylistBodyAsync(
            probe.FinalUri ?? uri,
            headers,
            probe.BodyPreview,
            probe.StatusCode!.Value,
            result,
            token).ConfigureAwait(false);
    }

    private async Task CheckHlsPlaylistBodyAsync(
        Uri baseUri,
        IReadOnlyDictionary<string, string> headers,
        string playlistText,
        int playlistHttpCode,
        CheckResult result,
        CancellationToken token)
    {
        var target = ExtractFirstHlsTarget(playlistText);
        if (target.Kind == HlsTargetKind.None || string.IsNullOrWhiteSpace(target.UriText))
        {
            result.Status = CheckStatus.HttpError;
            result.HttpCode = playlistHttpCode;
            result.Error = "HLS 列表无有效分片";
            return;
        }

        var nextUri = ResolveHlsUri(baseUri, target.UriText);
        string? guardError = null;
        if (nextUri is null || !RemoteUriGuard.TryValidateHttpUri(
                nextUri.ToString(), out var safeNextUri, out guardError, allowPrivateNetwork: true, allowLoopback: AllowLoopback) ||
            safeNextUri is null)
        {
            result.Status = CheckStatus.InvalidUrl;
            result.Error = guardError ?? "HLS 子地址未通过安全校验";
            return;
        }

        if (target.Kind == HlsTargetKind.VariantPlaylist)
        {
            var variant = await ProbeGetAsync(safeNextUri, headers, maxBytes: 65536, token, sendRangeHeader: false).ConfigureAwait(false);
            if (!IsSuccess(variant.StatusCode))
            {
                result.Status = CheckStatus.HttpError;
                result.HttpCode = variant.StatusCode;
                result.Error = $"HLS 子清单异常 (HTTP {variant.StatusCode})";
                return;
            }
            if (!variant.IsHlsPlaylist)
            {
                result.Status = CheckStatus.Online;
                result.HttpCode = variant.StatusCode;
                return;
            }

            var mediaTarget = ExtractFirstHlsTarget(variant.BodyPreview);
            if (mediaTarget.Kind != HlsTargetKind.MediaSegment || string.IsNullOrWhiteSpace(mediaTarget.UriText))
            {
                result.Status = CheckStatus.HttpError;
                result.HttpCode = variant.StatusCode;
                result.Error = "HLS 子清单无有效分片";
                return;
            }
            var segUri = ResolveHlsUri(variant.FinalUri ?? safeNextUri, mediaTarget.UriText);
            if (segUri is null || !RemoteUriGuard.TryValidateHttpUri(
                    segUri.ToString(), out safeNextUri, out guardError, allowPrivateNetwork: true, allowLoopback: AllowLoopback) ||
                safeNextUri is null)
            {
                result.Status = CheckStatus.InvalidUrl;
                result.Error = guardError ?? "HLS 分片地址未通过安全校验";
                return;
            }
        }

        var segProbe = await ProbeSegmentBytesAsync(safeNextUri, headers, token).ConfigureAwait(false);
        if (IsSuccess(segProbe.StatusCode) && segProbe.HasPayload)
        {
            result.Status = CheckStatus.Online;
            result.HttpCode = segProbe.StatusCode;
        }
        else if (IsSuccess(segProbe.StatusCode))
        {
            result.Status = CheckStatus.HttpError;
            result.HttpCode = segProbe.StatusCode;
            result.Error = "HLS 分片为空（无音视频数据）";
        }
        else
        {
            result.Status = CheckStatus.HttpError;
            result.HttpCode = segProbe.StatusCode;
            result.Error = $"HLS 分片失效 (HTTP {segProbe.StatusCode?.ToString() ?? "无响应"})";
        }
    }

    private enum HlsTargetKind { None, VariantPlaylist, MediaSegment }

    private static (HlsTargetKind Kind, string? UriText) ExtractFirstHlsTarget(string playlistText)
    {
        if (string.IsNullOrWhiteSpace(playlistText))
            return (HlsTargetKind.None, null);

        bool expectVariant = false;
        using var reader = new StringReader(playlistText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (trimmed.StartsWith('#'))
            {
                if (trimmed.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                    expectVariant = true;
                continue;
            }
            return (expectVariant ? HlsTargetKind.VariantPlaylist : HlsTargetKind.MediaSegment, trimmed);
        }
        return (HlsTargetKind.None, null);
    }

    private static Uri? ResolveHlsUri(Uri baseUri, string raw) =>
        Uri.TryCreate(baseUri, raw, out var resolved) ? resolved : null;

    private static bool IsHlsUrl(Uri uri) =>
        uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
        uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);

    private sealed record GetProbeResult(int? StatusCode, string BodyPreview, bool IsHlsPlaylist, Uri? FinalUri);

    private async Task<GetProbeResult> ProbeGetAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        int maxBytes,
        CancellationToken token,
        bool sendRangeHeader = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var pair in headers)
            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        if (sendRangeHeader)
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-1023");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        if (!IsSuccess(code))
            return new GetProbeResult(code, string.Empty, false, finalUri);

        var body = await ReadBoundedTextAsync(response.Content, maxBytes, token).ConfigureAwait(false);
        var isHls = body.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase);
        return new GetProbeResult(code, body, isHls, finalUri);
    }

    private async Task<(int? StatusCode, bool HasPayload)> ProbeSegmentBytesAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken token)
    {
        var attempt = await ProbeSegmentCoreAsync(uri, headers, useRange: true, token).ConfigureAwait(false);
        if (attempt.StatusCode == 416)
            attempt = await ProbeSegmentCoreAsync(uri, headers, useRange: false, token).ConfigureAwait(false);
        return attempt;
    }

    private async Task<(int? StatusCode, bool HasPayload)> ProbeSegmentCoreAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        bool useRange,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var pair in headers)
            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        if (useRange)
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-1023");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var code = (int)response.StatusCode;
        if (!IsSuccess(code))
            return (code, false);

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buf = new byte[1];
        var read = await stream.ReadAsync(buf.AsMemory(0, 1), token).ConfigureAwait(false);
        return (code, read > 0);
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[Math.Clamp(maxBytes, 1024, 65536)];
        int total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }
        return total == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    private async Task<int?> ProbeAsync(Uri uri, IReadOnlyDictionary<string, string> headers, HttpMethod method, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, uri);
        foreach (var pair in headers)
            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        if (method == HttpMethod.Get)
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-1023");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    private static bool IsSuccess(int? code) => code is >= 200 and < 400;
}
