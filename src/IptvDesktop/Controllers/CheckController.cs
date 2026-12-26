using System.Collections.Concurrent;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Controllers;

/// <summary>
/// 托管频道批量测活扫描与单台播放复检（2 秒防抖落盘）的并发状态与取消代数控制。
/// </summary>
public sealed class CheckController
{
    private readonly ChannelChecker _checker;
    private readonly Func<bool> _isDisposed;
    private readonly Action<string, AppStatusSeverity, bool> _setStatus;
    private readonly Func<Func<Task>, Task> _runOnUiThread;

    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _timeShiftCts;
    private int _checkGeneration;
    private Task? _activeScanTask;
    private Task? _activeTimeShiftTask;
    private int _timeShiftGeneration;
    private volatile HashSet<string>? _reloadedLines;

    public ConcurrentDictionary<string, CheckResult> Results { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsScanning { get; private set; }

    public CheckController(
        ChannelChecker checker,
        Func<bool> isDisposed,
        Action<string, AppStatusSeverity, bool> setStatus,
        Func<Func<Task>, Task>? runOnUiThread = null)
    {
        _checker = checker;
        _isDisposed = isDisposed;
        _setStatus = setStatus;
        _runOnUiThread = runOnUiThread ?? (work => work());
    }

    public void LoadCachedResults(Dictionary<string, CheckResult> cached)
    {
        Results = new ConcurrentDictionary<string, CheckResult>(cached, StringComparer.OrdinalIgnoreCase);
    }

    public Dictionary<string, CheckResult> LoadCachedFromDisk() => _checker.LoadCached().Results;

    public bool HasAnyOnlineResult() => Results.Values.Any(r => r.IsOnline);

    internal bool AreAllFresh(IReadOnlyList<Channel> channels) =>
        channels.Count > 0 && channels.All(c => TryGetResult(c)?.IsFresh(ChannelChecker.FreshTtl) == true);

    public CheckResult? TryGetResult(Channel channel) =>
        TryGetResult(channel, out var result) ? result : null;

    private bool TryGetResult(Channel channel, out CheckResult? result) =>
        Results.TryGetValue(channel.LineKey, out result);

    /// <summary>仅用完整目录迁移唯一匹配的旧键。多线路无法推断归属，留待重新测活。</summary>
    public int MigrateToCatalog(IEnumerable<Channel> channels)
    {
        var legacy = Results.Keys.Where(k => !Channel.IsLineKey(k)).ToArray();
        if (legacy.Length == 0)
            return 0;

        var lines = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            var line = channel.LineKey;
            foreach (var key in channel.LegacyKeys)
            {
                if (lines.TryGetValue(key, out var existing) && existing != line)
                    lines[key] = null;
                else
                    lines[key] = line;
            }
        }
        if (lines.Count == 0)
            return 0;

        var migrated = 0;
        foreach (var key in legacy)
        {
            if (Results.TryRemove(key, out var result) &&
                lines.TryGetValue(key, out var line) && line is not null &&
                Results.TryAdd(line, result))
                migrated++;
        }
        _checker.SaveResults(Results);
        return migrated;
    }

    public void PruneToCatalog(IEnumerable<Channel> channels, bool persist)
    {
        var catalog = channels as IReadOnlyList<Channel> ?? channels.ToArray();
        MigrateToCatalog(catalog);
        var validKeys = catalog.Select(c => c.LineKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 保留正在测活的字典引用，否则刷新片源后新到的探测结果只会留在旧字典里。
        if (IsScanning)
            _reloadedLines = validKeys;
        var live = Results;
        foreach (var key in live.Keys)
            if (!validKeys.Contains(key))
                live.TryRemove(key, out _);
        if (persist)
            _ = Task.Run(() => _checker.SaveResults(live));
    }

    public void StopScan() => _checkCts?.Cancel();

    public Task StartScanAsync(
        Catalog? catalog,
        int concurrency,
        int timeoutMs,
        bool forceAll,
        bool canStart,
        Action<bool, bool, int> updateScanUi,
        Func<Task> applyFilterAsync,
        Action invalidateStatusColumns,
        IReadOnlyList<Channel>? subset = null)
    {
        var task = StartScanCoreAsync(
            catalog, concurrency, timeoutMs, forceAll, canStart,
            updateScanUi, applyFilterAsync, invalidateStatusColumns, subset);
        _activeScanTask = task;
        return task;
    }

    private async Task StartScanCoreAsync(
        Catalog? catalog,
        int concurrency,
        int timeoutMs,
        bool forceAll,
        bool canStart,
        Action<bool, bool, int> updateScanUi,
        Func<Task> applyFilterAsync,
        Action invalidateStatusColumns,
        IReadOnlyList<Channel>? subset)
    {
        if (catalog is null || !canStart || IsScanning)
            return;
        if (!_checker.IsOnline)
        {
            _setStatus("当前离线，已跳过测活；网络恢复后可重试。", AppStatusSeverity.Warning, false);
            return;
        }

        var targets = ChannelListFilter.OrderForChecking(subset ?? catalog.Channels);
        if (targets.Count == 0)
        {
            _setStatus(subset is null ? "当前没有可检测的频道" : "当前列表为空，没有可检测的频道",
                AppStatusSeverity.Normal, false);
            return;
        }

        var prev = _checkCts;
        var checkCts = _checkCts = new CancellationTokenSource();
        prev?.Cancel();

        var generation = ++_checkGeneration;
        _timeShiftCts?.Cancel();
        Interlocked.Increment(ref _timeShiftGeneration);
        _reloadedLines = null;
        IsScanning = true;
        updateScanUi(false, true, 0);

        var liveResults = Results;

        var progress = new Progress<CheckProgress>(p =>
        {
            if (!IsScanning || generation != _checkGeneration || _isDisposed())
                return;
            var pct = p.Total == 0 ? 0 : (int)Math.Min(100, 100L * p.Done / p.Total);
            updateScanUi(false, true, pct);
            _setStatus($"检测中 {p.Done:N0}/{p.Total:N0} · 在线 {p.Online:N0}", AppStatusSeverity.Normal, false);
            invalidateStatusColumns();
        });

        var startedUtc = DateTimeOffset.UtcNow;
        try
        {
            var checkedResults = await _checker.CheckAsync(
                targets,
                concurrency,
                timeoutMs,
                liveResults,
                progress,
                checkCts.Token,
                freshTtl: forceAll ? null : ChannelChecker.FreshTtl,
                includeTimeShift: false,
                keepLine: key => _reloadedLines?.Contains(key) ?? true);
            if (generation != _checkGeneration || _isDisposed())
                return;

            // 检测直接更新 liveResults，列表外的缓存已保留，不再用返回快照覆盖新到的播放结果。
            await applyFilterAsync();

            var summary = ChannelChecker.Summarize(targets, checkedResults, startedUtc);
            _setStatus(
                $"检测完成：本次检测 {summary.Done:N0} / 共 {summary.Total:N0} 个频道，范围内在线 {summary.Online:N0} 个",
                AppStatusSeverity.Normal,
                false);
            StartTimeShiftBackground(targets, generation, applyFilterAsync, invalidateStatusColumns);
        }
        catch (OperationCanceledException)
        {
            if (generation != _checkGeneration || _isDisposed())
                return;
            invalidateStatusColumns();
            _setStatus("检测已取消（已完成结果已保存）", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Error("频道测活失败", ex);
            if (generation == _checkGeneration && !_isDisposed())
                _setStatus($"检测失败：{ex.Message}", AppStatusSeverity.Warning, false);
        }
        finally
        {
            if (generation == _checkGeneration && !_isDisposed())
            {
                IsScanning = false;
                _reloadedLines = null;
                updateScanUi(true, false, 0);
            }
        }
    }

    /// <summary>
    /// 批量扫描后的时移补探：完全在后台执行，结果写回同一批 CheckResult 引用，
    /// 完成后刷新 UI 并落盘；新的扫描会取消上一轮补探，避免旧结果覆盖新结果。
    /// </summary>
    private void StartTimeShiftBackground(
        IReadOnlyList<Channel> targets,
        int generation,
        Func<Task> applyFilterAsync,
        Action invalidateStatusColumns)
    {
        var prev = _timeShiftCts;
        var cts = _timeShiftCts = new CancellationTokenSource();
        prev?.Cancel();
        var token = cts.Token;
        var myGeneration = ++_timeShiftGeneration;
        var snapshot = Results;

        var task = Task.Run(async () =>
        {
            var probed = 0;
            try
            {
                probed = await _checker.ProbeTimeShiftBatchAsync(targets, snapshot, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[TimeShift] 后台补探失败：{ex.Message}");
                return;
            }

            bool IsObsolete() => token.IsCancellationRequested || myGeneration != _timeShiftGeneration
                || generation != _checkGeneration || _isDisposed() || !ReferenceEquals(Results, snapshot);

            if (probed == 0 || IsObsolete())
                return;

            try
            {
                _checker.SaveResults(snapshot);
                await _runOnUiThread(async () =>
                {
                    if (IsObsolete())
                        return;
                    await applyFilterAsync();
                    if (IsObsolete())
                        return;
                    invalidateStatusColumns();
                    _setStatus($"时移初筛完成：已补探 {probed:N0} 个在线频道（不影响测活结果）",
                        AppStatusSeverity.Normal, true);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[TimeShift] 后台补探结果刷新失败：{ex.Message}");
            }
        }, token);

        _activeTimeShiftTask = task;
    }

    /// <summary>播放某台时后台复检该台状态（防抖延迟落盘），并通过回调刷新列表状态列。</summary>
    public void RefreshSingleChannel(
        Channel channel,
        int timeoutMs,
        bool canRun,
        Action<Channel, CheckResult> onUiApply)
    {
        if (!NetworkStatus.IsOnline || !canRun || _isDisposed())
            return;

        var snapshot = Results;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _checker.CheckOneAndQueueSaveAsync(channel, timeoutMs, snapshot).ConfigureAwait(false);
                if (_isDisposed())
                    return;
                onUiApply(channel, result);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"频道复检失败：{channel.Name}：{ex.Message}");
            }
        });
    }

    public void UpdateSingleResult(Channel channel, CheckResult result) =>
        Results[channel.LineKey] = result;

    /// <summary>
    /// 依据播放器真实起播/报错结果直接更新测活状态，避免换台时并发重复探测同一地址。
    /// 保留既有的时移探测证据。
    /// </summary>
    public void RecordPlaybackOutcome(Channel channel, CheckStatus status, long? latencyMs = null, string? error = null)
    {
        TryGetResult(channel, out var prev);
        var updated = new CheckResult
        {
            Status = status,
            LatencyMs = latencyMs is > 0 ? latencyMs.Value : prev?.LatencyMs ?? 0,
            HttpCode = status == CheckStatus.Online
                ? prev?.HttpCode is >= 200 and < 300 ? prev.HttpCode : 200
                : null,
            Error = status == CheckStatus.Online ? string.Empty : (error ?? prev?.Error ?? string.Empty),
            CheckedAtUtc = DateTimeOffset.UtcNow,
            TimeShiftStatus = prev?.TimeShiftStatus ?? TimeShiftStatus.Unknown,
            TimeShiftWindowSeconds = prev?.TimeShiftWindowSeconds,
            TimeShiftEvidence = prev?.TimeShiftEvidence ?? new TimeShiftEvidence(),
            TimeShiftCheckedAtUtc = prev?.TimeShiftCheckedAtUtc
        };
        Results[channel.LineKey] = updated;
        _checker.RecordAndQueueSave(channel.LineKey, updated, Results);
    }

    public void FlushPendingSave() => _checker.FlushPendingSave();

    public void CancelAll()
    {
        _checkCts?.Cancel();
        _timeShiftCts?.Cancel();
    }

    public IEnumerable<Task> GetActiveTasks()
    {
        if (_activeScanTask is { IsCompleted: false } scan) yield return scan;
        if (_activeTimeShiftTask is { IsCompleted: false } timeShift) yield return timeShift;
    }
}
