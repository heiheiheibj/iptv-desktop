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
    private const string CheckFile = "checks.json";
    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isOnline;

    public ChannelChecker(HttpClient httpClient, Func<bool>? isOnline = null)
    {
        _httpClient = httpClient;
        _isOnline = isOnline ?? (() => NetworkStatus.IsOnline);
    }

    public CheckResultCache LoadCached() => CacheStore.ReadJson<CheckResultCache>(CheckFile) ?? new CheckResultCache();

    public Task<Dictionary<string, CheckResult>> CheckAsync(
        IReadOnlyList<Channel> channels,
        int concurrency,
        int timeoutMs,
        IProgress<CheckProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        CheckAsync(channels, concurrency, timeoutMs, null, progress, cancellationToken);

    public async Task<Dictionary<string, CheckResult>> CheckAsync(
        IReadOnlyList<Channel> channels,
        int concurrency,
        int timeoutMs,
        ConcurrentDictionary<string, CheckResult>? liveResults,
        IProgress<CheckProgress>? progress = null,
        CancellationToken cancellationToken = default)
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
        var total = channels.Count;

        if (targets.Count == 0)
        {
            progress?.Report(new CheckProgress(total, total, results.Values.Count(r => r.IsOnline)));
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
                        var result = await CheckOneAsync(channel, timeoutMs, ct).ConfigureAwait(false);
                        results[channel.Id] = result;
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

    /// <summary>只复检单个频道并把合并后的全量结果落盘（双击播放时调用）。</summary>
    public async Task<CheckResult> CheckOneAndSaveAsync(
        Channel channel,
        int timeoutMs,
        IReadOnlyDictionary<string, CheckResult> current,
        CancellationToken cancellationToken = default)
    {
        var result = await CheckOneAsync(channel, timeoutMs, cancellationToken).ConfigureAwait(false);
        var merged = new Dictionary<string, CheckResult>(current, StringComparer.OrdinalIgnoreCase)
        {
            [channel.Id] = result
        };
        await Task.Run(() => SaveResults(merged), CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    public void SaveResults(IReadOnlyDictionary<string, CheckResult> results)
    {
        CacheStore.WriteJson(CheckFile, new CheckResultCache
        {
            Results = new Dictionary<string, CheckResult>(results, StringComparer.OrdinalIgnoreCase),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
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

    private static bool IsRemoteHttpTarget(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is not ("http" or "https"))
            return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip))
            return false;
        return true;
    }

    private async Task<CheckResult> CheckOneAsync(Channel channel, int timeoutMs, CancellationToken outerToken)
    {
        var result = new CheckResult { CheckedAtUtc = DateTimeOffset.UtcNow };
        if (!Uri.TryCreate(channel.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            result.Status = CheckStatus.InvalidUrl;
            result.Error = "仅支持 http/https 地址";
            return result;
        }

        var stopwatch = Stopwatch.StartNew();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 60_000)));

        try
        {
            var headCode = await ProbeAsync(uri, channel.Headers, HttpMethod.Head, timeoutSource.Token).ConfigureAwait(false);
            if (IsSuccess(headCode))
            {
                result.Status = CheckStatus.Online;
                result.HttpCode = headCode;
            }
            else
            {
                var getCode = await ProbeAsync(uri, channel.Headers, HttpMethod.Get, timeoutSource.Token).ConfigureAwait(false);
                if (IsSuccess(getCode))
                {
                    result.Status = CheckStatus.Online;
                    result.HttpCode = getCode;
                }
                else
                {
                    result.Status = CheckStatus.HttpError;
                    result.HttpCode = getCode;
                    result.Error = $"HEAD {headCode?.ToString() ?? "无响应"} / GET {getCode?.ToString() ?? "无响应"}";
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

        return result;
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
