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

    private CancellationTokenSource? _checkCts;
    private int _checkGeneration;
    private Task? _activeScanTask;

    public ConcurrentDictionary<string, CheckResult> Results { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsScanning { get; private set; }

    public CheckController(
        ChannelChecker checker,
        Func<bool> isDisposed,
        Action<string, AppStatusSeverity, bool> setStatus)
    {
        _checker = checker;
        _isDisposed = isDisposed;
        _setStatus = setStatus;
    }

    public void LoadCachedResults(Dictionary<string, CheckResult> cached)
    {
        Results = new ConcurrentDictionary<string, CheckResult>(cached, StringComparer.OrdinalIgnoreCase);
    }

    public Dictionary<string, CheckResult> LoadCachedFromDisk() => _checker.LoadCached().Results;

    public bool HasAnyOnlineResult() => Results.Values.Any(r => r.IsOnline);

    public CheckResult? TryGetResult(Channel channel) =>
        Results.TryGetValue(channel.Key, out var result) ? result : null;

    public void PruneToCatalog(IEnumerable<Channel> channels, bool persist)
    {
        var validKeys = channels.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pruned = new ConcurrentDictionary<string, CheckResult>(
            Results.Where(kv => validKeys.Contains(kv.Key)),
            StringComparer.OrdinalIgnoreCase);
        Results = pruned;
        if (persist)
            _ = Task.Run(() => _checker.SaveResults(pruned));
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
        Action invalidateStatusColumns)
    {
        var task = StartScanCoreAsync(
            catalog, concurrency, timeoutMs, forceAll, canStart,
            updateScanUi, applyFilterAsync, invalidateStatusColumns);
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
        Action invalidateStatusColumns)
    {
        if (catalog is null || !canStart)
            return;
        if (!NetworkStatus.IsOnline)
        {
            _setStatus("当前离线，已跳过测活；网络恢复后可重试。", AppStatusSeverity.Warning, false);
            return;
        }

        var targets = ChannelListFilter.OrderForChecking(catalog.Channels);
        if (targets.Count == 0)
        {
            _setStatus("当前没有可检测的频道", AppStatusSeverity.Normal, false);
            return;
        }

        var prev = _checkCts;
        var checkCts = _checkCts = new CancellationTokenSource();
        prev?.Cancel();

        var generation = ++_checkGeneration;
        IsScanning = true;
        updateScanUi(false, true, 0);

        var liveResults = new ConcurrentDictionary<string, CheckResult>(Results, StringComparer.OrdinalIgnoreCase);
        Results = liveResults;

        var progress = new Progress<CheckProgress>(p =>
        {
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
                freshTtl: forceAll ? null : ChannelChecker.FreshTtl);
            if (generation != _checkGeneration || _isDisposed())
                return;

            Results = new ConcurrentDictionary<string, CheckResult>(checkedResults, StringComparer.OrdinalIgnoreCase);
            await applyFilterAsync();

            var online = Results.Values.Count(r => r.IsOnline);
            var checkedNow = checkedResults.Values.Count(r => r.CheckedAtUtc >= startedUtc);
            _setStatus(
                $"检测完成：本次检测 {checkedNow:N0} / 全部 {targets.Count:N0} 个频道，在线 {online:N0} 个",
                AppStatusSeverity.Normal,
                false);
        }
        catch (OperationCanceledException)
        {
            if (generation != _checkGeneration || _isDisposed())
                return;
            Results = new ConcurrentDictionary<string, CheckResult>(liveResults, StringComparer.OrdinalIgnoreCase);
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
                updateScanUi(true, false, 0);
            }
        }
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
        Results[channel.Key] = result;

    public void FlushPendingSave() => _checker.FlushPendingSave();

    public void CancelAll() => _checkCts?.Cancel();

    public IEnumerable<Task> GetActiveTasks()
    {
        if (_activeScanTask is { IsCompleted: false } scan) yield return scan;
    }
}
