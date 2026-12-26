using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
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
    private readonly object _writeLock = new();
    private long _saveVersion;
    private Dictionary<string, CheckResult>? _latestSnapshot;
    private IReadOnlyDictionary<string, CheckResult>? _lastMergedSource;
    private bool _snapshotDirty;
    private CancellationTokenSource? _saveDebounceCts;

    /// <summary>仅用于单元测试访问本地 <c>127.0.0.1</c> 测试服务器；生产环境默认关闭以防 SSRF。</summary>
    internal bool AllowLoopback { get; init; }
    internal bool IsOnline => _isOnline();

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

    internal static CheckProgress Summarize(IReadOnlyList<Channel> targets,
        IReadOnlyDictionary<string, CheckResult> results, DateTimeOffset startedUtc)
    {
        var done = 0;
        var online = 0;
        foreach (var channel in targets)
        {
            if (!results.TryGetValue(channel.LineKey, out var result))
                continue;
            if (result.CheckedAtUtc >= startedUtc) done++;
            if (result.IsOnline) online++;
        }
        return new CheckProgress(done, targets.Count, online);
    }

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
        bool includeTimeShift = true,
        Predicate<string>? keepLine = null)
    {
        var results = liveResults ?? new ConcurrentDictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
        if (liveResults is null)
        {
            foreach (var pair in await Task.Run(() => LoadCached().Results, cancellationToken).ConfigureAwait(false))
                results[pair.Key] = pair.Value;
        }
        // channels 可能只是一页筛选结果，不能据此认定旧频道键唯一。迁移只在加载完整目录时做。
        foreach (var key in results.Keys)
            if (!Channel.IsLineKey(key))
                results.TryRemove(key, out _);

        var offline = !_isOnline();
        var targets = offline
            ? channels.Where(c => !IsRemoteHttpTarget(c.Url)).ToArray()
            : channels;
        if (freshTtl is { } ttl)
        {
            // 增量模式：近期检测过的结果直接复用，只检测过期/未检测的频道。
            targets = targets.Where(c =>
                !results.TryGetValue(c.LineKey, out var cached) || !cached.IsFresh(ttl)).ToArray();
        }
        var total = targets.Count;

        if (total == 0)
        {
            progress?.Report(new CheckProgress(channels.Count, channels.Count,
                channels.Count(c => results.TryGetValue(c.LineKey, out var result) && result.IsOnline)));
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
                        var key = channel.LineKey;
                        if (keepLine is not null && !keepLine(key))
                            return;
                        results.TryGetValue(key, out var previous);
                        var result = await CheckOneAsync(channel, timeoutMs, ct, includeTimeShift).ConfigureAwait(false);
                        // 探测期间实播可能已回写新结果，不能用先发出的请求覆盖它。
                        var saved = results.AddOrUpdate(key, result,
                            (_, current) => ReferenceEquals(current, previous) ? result : current);
                        // 片源可能在请求期间刷新，仅移除本次迟到的旧线路结果。
                        if (keepLine is not null && !keepLine(key))
                        {
                            results.TryRemove(new KeyValuePair<string, CheckResult>(key, result));
                            return;
                        }
                        if (saved.IsOnline)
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
            await Task.Run(() => SaveResults(results)).ConfigureAwait(false);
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
            UpdateSnapshot(channel.LineKey, result, current);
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
        RecordAndQueueSave(channel.LineKey, result, current);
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
        var online = channels.Where(c => results.TryGetValue(c.LineKey, out var r) && r.IsOnline).ToArray();
        if (online.Length == 0)
            return 0;

        await Parallel.ForEachAsync(online,
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken },
            async (channel, ct) =>
            {
                if (!results.TryGetValue(channel.LineKey, out var result) || !result.IsOnline)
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
        Dictionary<string, CheckResult> toWrite;
        long version;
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
            version = ++_saveVersion;
            _snapshotDirty = false;
        }
        prevCts?.Cancel();
        WriteSnapshot(toWrite, version);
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
                Dictionary<string, CheckResult> toWrite;
                long version;
                lock (_snapshotLock)
                {
                    if (!ReferenceEquals(_saveDebounceCts, cts) || !_snapshotDirty || _latestSnapshot is null)
                        return;
                    toWrite = new Dictionary<string, CheckResult>(_latestSnapshot, StringComparer.OrdinalIgnoreCase);
                    version = ++_saveVersion;
                    _snapshotDirty = false;
                    _saveDebounceCts = null;
                }
                WriteSnapshot(toWrite, version);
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
        lock (_snapshotLock)
        {
            _latestSnapshot = new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase);
            _lastMergedSource = results;
            _snapshotDirty = true;
        }
        FlushPendingSave();
    }

    private void WriteSnapshot(Dictionary<string, CheckResult> snapshot, long version)
    {
        // 单台复检可能先于目录加载，磁盘回填的旧别名不能再写回。
        foreach (var key in snapshot.Keys.Where(k => !Channel.IsLineKey(k)).ToArray())
            snapshot.Remove(key);
        lock (_writeLock)
        {
            // 序列化不持有内存锁，较晚到达写锁的过期快照也不能覆盖新一轮结果。
            if (version == Volatile.Read(ref _saveVersion))
                CacheStore.WriteJson(_checkFile, new CheckResultCache { Results = snapshot });
        }
    }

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
            await CheckStreamAsync(uri, channel.Headers, result, timeoutSource.Token).ConfigureAwait(false);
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
        catch (HttpRequestException ex)
        {
            result.Status = CheckStatus.NetworkError;
            result.Error = DescribeNetworkError(ex);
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

    private async Task CheckStreamAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        CheckResult result,
        CancellationToken token)
    {
        // 扩展名只用于选择请求方式，是否为清单由实际内容决定。
        var probe = await ProbeGetAsync(uri, headers, maxBytes: 65536, token, sendRangeHeader: !IsHlsUrl(uri)).ConfigureAwait(false);
        if (!IsSuccess(probe.StatusCode))
        {
            result.Status = CheckStatus.HttpError;
            result.HttpCode = probe.StatusCode;
            result.Error = $"GET {probe.StatusCode?.ToString() ?? "无响应"}";
            return;
        }

        if (probe.PayloadKind is ProbePayloadKind.Empty or ProbePayloadKind.Html or ProbePayloadKind.Text)
        {
            result.Status = CheckStatus.InvalidContent;
            result.HttpCode = probe.StatusCode;
            result.Error = DescribeInvalidPayload(probe.PayloadKind);
            return;
        }

        if (probe.PayloadKind != ProbePayloadKind.HlsPlaylist)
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
            result.Status = CheckStatus.InvalidContent;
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
            if (variant.PayloadKind is ProbePayloadKind.Empty or ProbePayloadKind.Html or ProbePayloadKind.Text)
            {
                result.Status = CheckStatus.InvalidContent;
                result.HttpCode = variant.StatusCode;
                result.Error = DescribeInvalidPayload(variant.PayloadKind);
                return;
            }

            if (variant.PayloadKind != ProbePayloadKind.HlsPlaylist)
            {
                result.Status = CheckStatus.Online;
                result.HttpCode = variant.StatusCode;
                return;
            }

            var mediaTarget = ExtractFirstHlsTarget(variant.BodyPreview);
            if (mediaTarget.Kind != HlsTargetKind.MediaSegment || string.IsNullOrWhiteSpace(mediaTarget.UriText))
            {
                result.Status = CheckStatus.InvalidContent;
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

        var segProbe = await ProbeGetAsync(safeNextUri, headers, maxBytes: 1024, token).ConfigureAwait(false);
        result.HttpCode = segProbe.StatusCode;
        if (!IsSuccess(segProbe.StatusCode))
        {
            result.Status = CheckStatus.HttpError;
            result.Error = $"HLS 分片失效 (HTTP {segProbe.StatusCode?.ToString() ?? "无响应"})";
        }
        else if (segProbe.PayloadKind != ProbePayloadKind.Binary)
        {
            result.Status = CheckStatus.InvalidContent;
            result.Error = $"HLS 分片无效：{DescribeInvalidPayload(segProbe.PayloadKind)}";
        }
        else
        {
            result.Status = CheckStatus.Online;
        }
    }

    private enum HlsTargetKind { None, VariantPlaylist, MediaSegment }

    private enum ProbePayloadKind { Empty, HlsPlaylist, Html, Text, Binary }

    private static (HlsTargetKind Kind, string? UriText) ExtractFirstHlsTarget(string playlistText)
    {
        if (string.IsNullOrWhiteSpace(playlistText))
            return (HlsTargetKind.None, null);

        bool expectVariant = false;
        using var reader = new StringReader(playlistText.TrimStart('\uFEFF', '\0', ' ', '\t', '\r', '\n'));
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

    private sealed record GetProbeResult(
        int? StatusCode,
        string BodyPreview,
        ProbePayloadKind PayloadKind,
        Uri? FinalUri);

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
        if (sendRangeHeader && code == (int)HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return await ProbeGetAsync(uri, headers, maxBytes, token, sendRangeHeader: false).ConfigureAwait(false);
        }
        var finalUri = response.RequestMessage?.RequestUri ?? uri;
        if (!IsSuccess(code))
            return new GetProbeResult(code, string.Empty, ProbePayloadKind.Empty, finalUri);

        var payload = await ReadBoundedPayloadAsync(response.Content, maxBytes, token).ConfigureAwait(false);
        var body = Encoding.UTF8.GetString(payload);
        var payloadKind = ClassifyPayload(payload, body, response.Content.Headers.ContentType?.MediaType);
        if (payloadKind == ProbePayloadKind.HlsPlaylist)
        {
            // 206 或读取上限可能正好落在 URL 中间，不能拿半截 URL 去探测。
            var range = response.Content.Headers.ContentRange;
            var partial = response.StatusCode == HttpStatusCode.PartialContent &&
                (range?.Length is not long total || range.To != total - 1);
            if (partial || payload.Length == maxBytes && response.Content.Headers.ContentLength != maxBytes)
            {
                body = body[..(body.LastIndexOfAny(['\r', '\n']) + 1)];
                if (partial && sendRangeHeader && ExtractFirstHlsTarget(body).Kind == HlsTargetKind.None)
                {
                    response.Dispose();
                    return await ProbeGetAsync(uri, headers, maxBytes, token, sendRangeHeader: false).ConfigureAwait(false);
                }
            }
        }
        return new GetProbeResult(code, body, payloadKind, finalUri);
    }

    private static async Task<byte[]> ReadBoundedPayloadAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[Math.Min(maxBytes, 8192)];
        var count = 0;
        var playlist = false;
        var lineStart = 0;
        var scanned = 0;
        while (count < maxBytes)
        {
            if (count == buffer.Length)
                Array.Resize(ref buffer, Math.Min(maxBytes, count * 2));
            var read = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (read == 0)
                break;
            count += read;
            if (!playlist)
            {
                // 普通直播收到首块就返回。只对拆开的清单标记和过短的首块继续读。
                if (count < 4)
                    continue;
                var prefix = Encoding.UTF8.GetString(buffer, 0, Math.Min(count, 64))
                    .TrimStart('\uFEFF', '\0', ' ', '\t', '\r', '\n');
                if (count < 64 && "#EXTM3U".StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!prefix.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    break;
                playlist = true;
            }
            // 网络分块可以位于任意字符中间。按完整行寻找第一个地址，避免重复扫描长清单。
            for (; scanned < count; scanned++)
            {
                if (buffer[scanned] is not (10 or 13))
                    continue;
                var line = Encoding.UTF8.GetString(buffer, lineStart, scanned - lineStart)
                    .TrimStart('\uFEFF', '\0', ' ', '\t');
                if (line.Length > 0 && !line.StartsWith('#'))
                    return buffer[..(scanned + 1)];
                lineStart = scanned + 1;
            }
        }
        return buffer[..count];
    }

    private static ProbePayloadKind ClassifyPayload(byte[] payload, string body, string? mediaType)
    {
        if (payload.Length == 0)
            return ProbePayloadKind.Empty;

        var trimmed = body.TrimStart('\uFEFF', '\0', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            return ProbePayloadKind.HlsPlaylist;

        if (mediaType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true ||
            trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<body", StringComparison.OrdinalIgnoreCase))
            return ProbePayloadKind.Html;

        // 某些站点对拒绝访问的提示也返回 audio/mpeg。先识别媒体标记，再排除纯文本。
        var bytes = payload.AsSpan();
        if (bytes.StartsWith("ID3"u8) || bytes.StartsWith("OggS"u8) || bytes.StartsWith("fLaC"u8) ||
            bytes.StartsWith("RIFF"u8) || bytes.StartsWith("FLV"u8))
            return ProbePayloadKind.Binary;

        if (mediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true ||
            mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true ||
            mediaType?.Contains("xml", StringComparison.OrdinalIgnoreCase) == true ||
            IsMostlyText(payload, body))
            return ProbePayloadKind.Text;

        return ProbePayloadKind.Binary;
    }

    private static bool IsMostlyText(byte[] payload, string body)
    {
        var sample = payload.AsSpan(0, Math.Min(payload.Length, 256));
        if (sample.Length == 0)
            return false;
        var printable = 0;
        foreach (var value in sample)
        {
            if (value is 9 or 10 or 13 or >= 32 and <= 126)
                printable++;
        }
        if (printable >= sample.Length * 0.95)
            return true;
        // 兼容中文错误提示，二进制转 UTF-8 时通常含有替换字符或控制字符。
        return !body.Contains('\uFFFD') && !body.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c));
    }

    private static string DescribeInvalidPayload(ProbePayloadKind kind) => kind switch
    {
        ProbePayloadKind.Empty => "响应为空（无可播放数据）",
        ProbePayloadKind.Html => "返回 HTML 页面（可能是登录页、拦截页或错误页）",
        ProbePayloadKind.Text => "返回文本而非音视频数据",
        _ => "响应内容不可播放"
    };

    private static string DescribeNetworkError(HttpRequestException exception)
    {
        // ToString() 含调用栈的 timeoutMs 参数名，不能用于识别超时。
        var text = exception.Message + " " + exception.GetBaseException().Message;
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError ||
            exception.InnerException is System.Security.Authentication.AuthenticationException ||
            PlaybackHealthTracker.IsTlsOrCertificateFailure(text))
            return "TLS/证书握手失败";
        if (text.Contains("已阻止连接", StringComparison.Ordinal) || text.Contains("安全策略禁止", StringComparison.Ordinal))
            return "地址解析到受限网络，已阻止连接";
        if (text.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "网络连接超时";
        if (text.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("name or service not known", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("no such host", StringComparison.OrdinalIgnoreCase))
            return "网络连接失败或域名无法解析";
        return "HttpRequestException";
    }

    private static bool IsSuccess(int? code) => code is >= 200 and < 300;
}
