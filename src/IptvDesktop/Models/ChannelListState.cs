using System.Diagnostics;
using IptvDesktop.Controls;
using IptvDesktop.Services;

namespace IptvDesktop.Models;

internal sealed record ChannelListPage(List<Channel> Rows, int Matched, int SourceCount, long ElapsedMs)
{
    public bool Truncated => Rows.Count < Matched;
    public string Status => Truncated
        ? $"显示前 {Rows.Count:N0} / 匹配 {Matched:N0} 个频道（列表上限 {ChannelListFilter.MaxVisibleRows:N0}，可用搜索缩小范围；{ElapsedMs} ms）"
        : $"显示 {Rows.Count:N0} / {SourceCount:N0} 个频道（{ElapsedMs} ms）";
}

/// <summary>主线程持有筛选状态。每轮计算捕获独立快照，只发布最后一次筛选结果。</summary>
internal sealed class ChannelListState
{
    private CancellationTokenSource? _pending;
    private string? _column;
    private bool _ascending = true;
    public bool Favorites { get; private set; }
    public bool Recent { get; private set; }
    public bool Custom { get; private set; }
    public List<Channel> Rows { get; private set; } = [];

    public void SetSort(string column, bool ascending) => (_column, _ascending) = (column, ascending);
    public void Reset() => Favorites = Recent = Custom = false;
    public void ToggleFavorites() => (Favorites, Recent) = (!Favorites, false);
    public void ToggleRecent() => (Recent, Favorites) = (!Recent, false);
    public void ToggleCustom()
    {
        Custom = !Custom;
        if (Custom)
            Favorites = Recent = false;
    }

    public int NextIndex(Channel? current, int delta)
    {
        if (Rows.Count == 0)
            return -1;
        var key = current?.LineKey;
        var index = key is null ? -1 : Rows.FindIndex(c => c.LineKey == key);
        return index < 0 ? (delta > 0 ? 0 : Rows.Count - 1) : (index + delta + Rows.Count) % Rows.Count;
    }

    public void Cancel() => _pending?.Cancel();

    public async Task<ChannelListPage?> RefreshAsync(
        IReadOnlyList<Channel> channels, IReadOnlyDictionary<string, CheckResult> results, FilterCriteria criteria,
        IEnumerable<string> favorites, IEnumerable<string> recent, Func<Channel, int> penalty)
    {
        Cancel();
        using var request = _pending = new CancellationTokenSource();
        var token = request.Token;
        var column = _column;
        var ascending = _ascending;
        // 收藏仍支持搜索，忽略来源、地区、测活等限制。
        criteria.IgnoreAllFilters = criteria.IgnoreCountries = Favorites;
        criteria.OnlyCustomImported = !Favorites && Custom;
        var keys = (Favorites ? favorites : Recent ? recent : null)?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            var page = await Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                var source = keys is null ? channels : channels.Where(c => keys.Contains(c.LineKey)).ToArray();
                var (rows, matched) = ChannelListFilter.FilterWithCount(source, results, criteria, column, ascending,
                    token, stabilityChannelPenaltyProvider: penalty);
                return new ChannelListPage(rows, matched, source.Count, timer.ElapsedMilliseconds);
            }, token);
            if (request != _pending || token.IsCancellationRequested)
                return null;
            Rows = page.Rows;
            return page;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally
        {
            if (_pending == request)
                _pending = null;
        }
    }
}
