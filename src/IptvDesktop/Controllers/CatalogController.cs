using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Controllers;

public enum AppStatusSeverity
{
    Normal,
    Playing,
    Warning,
    Error
}

/// <summary>
/// 片源加载和导入互斥，避免旧任务覆盖新目录。台标缓存独立运行。
/// </summary>
public sealed class CatalogController
{
    private readonly CatalogService _catalogService;
    private readonly Func<bool> _isDisposed;
    private readonly Action<string, AppStatusSeverity, bool> _setStatus;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _logoCts;
    private bool _logoCaching;
    private bool _autoRetriedNoCatalog;
    private Task? _activeLoadTask;
    private Task? _activeLogoTask;

    public Catalog? CurrentCatalog { get; private set; }
    public bool IsLoading { get; private set; }
    public bool DegradedNoCatalog { get; private set; }

    public CatalogController(
        CatalogService catalogService,
        Func<bool> isDisposed,
        Action<string, AppStatusSeverity, bool> setStatus)
    {
        _catalogService = catalogService;
        _isDisposed = isDisposed;
        _setStatus = setStatus;
    }

    public void SetInitialCatalog(Catalog catalog)
    {
        CurrentCatalog = catalog;
        DegradedNoCatalog = catalog.Channels.Count == 0;
        if (!DegradedNoCatalog)
            _autoRetriedNoCatalog = false;
    }

    public Task<int> ImportCustomM3uAsync(string sourcePathOrUrl, Action<Catalog> onMerged)
    {
        if (IsLoading)
            throw new InvalidOperationException("正在处理片源，请等待完成后再导入。");
        var task = ImportCoreAsync(sourcePathOrUrl, onMerged);
        _activeLoadTask = task;
        return task;
    }

    private async Task<int> ImportCoreAsync(string source, Action<Catalog> onMerged)
    {
        IsLoading = true;
        using var cts = _loadCts = new CancellationTokenSource();
        try
        {
            var updated = await _catalogService.ImportAndSaveAsync(CurrentCatalog ?? new Catalog(), source, cts.Token);
            if (updated is null || _isDisposed())
                return 0;
            SetInitialCatalog(updated);
            onMerged(updated);
            return updated.AddedSincePrevious;
        }
        finally
        {
            _loadCts = null;
            IsLoading = false;
        }
    }

    public Task<Catalog?> LoadCachedAsync() => _catalogService.LoadCachedAsync();

    public string? ReadCachedSummary() => _catalogService.ReadCachedSummary();

    public IReadOnlyList<CatalogService.CatalogChange> ReadHistory() => _catalogService.ReadHistory();

    public Task LoadAsync(
        bool forceRefresh,
        Action<bool> setRefreshEnabled,
        Action<Catalog> onCatalogLoaded,
        Action<Catalog> onDegradedEmpty)
    {
        if (IsLoading)
        {
            _setStatus("正在处理片源，请等待完成后再更新。", AppStatusSeverity.Warning, false);
            return Task.CompletedTask;
        }
        var task = LoadCoreAsync(forceRefresh, setRefreshEnabled, onCatalogLoaded, onDegradedEmpty);
        _activeLoadTask = task;
        return task;
    }

    private async Task LoadCoreAsync(
        bool forceRefresh,
        Action<bool> setRefreshEnabled,
        Action<Catalog> onCatalogLoaded,
        Action<Catalog> onDegradedEmpty)
    {
        using var loadCts = _loadCts = new CancellationTokenSource();
        IsLoading = true;

        try
        {
            setRefreshEnabled(false);
            var catalog = await _catalogService.LoadAsync(
                CatalogService.DefaultSourceUrl,
                new Progress<string>(msg => _setStatus(msg, AppStatusSeverity.Normal, false)),
                loadCts.Token,
                preferBundled: !forceRefresh);

            if (loadCts.IsCancellationRequested || _isDisposed())
                return;

            SetInitialCatalog(catalog);

            onCatalogLoaded(catalog);
            if (DegradedNoCatalog && catalog.DegradedReason is { Length: > 0 })
                onDegradedEmpty(catalog);

            _setStatus(FormatCatalogStatus(catalog), AppStatusSeverity.Normal, false);
        }
        catch (OperationCanceledException)
        {
            if (!_isDisposed())
                _setStatus("加载已取消", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Error($"片源加载失败（forceRefresh={forceRefresh}）", ex);
            if (_isDisposed())
                return;
            DegradedNoCatalog = CurrentCatalog is not { Channels.Count: > 0 };
            _setStatus($"片源加载失败：{ex.Message}", AppStatusSeverity.Normal, false);
            if (DegradedNoCatalog)
                onDegradedEmpty(new Catalog { DegradedReason = ex.Message });
        }
        finally
        {
            _loadCts = null;
            IsLoading = false;
            if (!_isDisposed())
                setRefreshEnabled(true);
        }
    }

    public Task StartLogoCachingAsync(Catalog? catalog)
    {
        if (catalog is null || _logoCaching)
            return Task.CompletedTask;
        var task = CacheLogosCoreAsync(catalog);
        _activeLogoTask = task;
        return task;
    }

    private async Task CacheLogosCoreAsync(Catalog catalog)
    {
        if (!NetworkStatus.IsOnline)
        {
            _setStatus("当前离线，已跳过台标缓存。", AppStatusSeverity.Normal, true);
            return;
        }

        _logoCaching = true;
        var prev = _logoCts;
        var logoCts = _logoCts = new CancellationTokenSource();
        prev?.Cancel();

        LogoStore.RefreshSeedNames();
        _ = Task.Run(() => LogoStore.NormalizeExistingCache());
        var progress = new Progress<(int Done, int Total)>(p =>
            _setStatus($"后台缓存台标 {p.Done}/{p.Total}", AppStatusSeverity.Normal, true));

        try
        {
            var saved = await LogoStore.CacheAllAsync(catalog.Channels, 8, progress, logoCts.Token);
            if (saved > 0 && !_isDisposed())
                _setStatus($"台标缓存完成：新保存 {saved} 个", AppStatusSeverity.Normal, true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"台标缓存失败：{ex.Message}");
        }
        finally
        {
            _logoCaching = false;
        }
    }

    /// <summary>响应网络通断变化；返回 true 表示当前无目录且需要自动重连拉取。</summary>
    public bool OnNetworkAvailabilityChanged(bool isOnline)
    {
        if (!isOnline)
        {
            _logoCts?.Cancel();
            return false;
        }
        if (DegradedNoCatalog && !_autoRetriedNoCatalog && !IsLoading)
        {
            _autoRetriedNoCatalog = true;
            return true;
        }
        return false;
    }

    public void CancelAll()
    {
        _loadCts?.Cancel();
        _logoCts?.Cancel();
    }

    public IEnumerable<Task> GetActiveTasks()
    {
        if (_activeLoadTask is { IsCompleted: false } load) yield return load;
        if (_activeLogoTask is { IsCompleted: false } logo) yield return logo;
    }

    public static string FormatCatalogStatus(Catalog catalog)
    {
        if (catalog.DegradedReason is { Length: > 0 } reason)
            return $"{reason}：{catalog.Channels.Count:N0} 个频道";
        return catalog.FromCache
            ? $"已加载缓存目录：{catalog.Channels.Count:N0} 个频道"
            : $"片源已更新：新增 {catalog.AddedSincePrevious}，移除 {catalog.RemovedSincePrevious}，现有 {catalog.Channels.Count:N0} 个频道";
    }
}
