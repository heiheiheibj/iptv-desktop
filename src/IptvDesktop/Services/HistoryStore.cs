namespace IptvDesktop.Services;

/// <summary>一条播放历史：频道稳定键 + 标题快照 + 观看时间（UTC）。</summary>
public sealed record HistoryItem(string Key, string Title, DateTime WatchedAtUtc);

/// <summary>
/// 最近播放记录：按频道稳定键保存，最多 50 条，最近优先，重复观看只更新时间。
/// 写盘做 2 秒防抖合并，快速换台不再每次在调用线程同步落盘。
/// </summary>
public sealed class HistoryStore
{
    private const string FileName = "recent.json";
    private const int MaxEntries = 50;
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);

    private sealed class HistoryFile
    {
        /// <summary>新格式：带时间戳条目。</summary>
        public List<HistoryItem>? Items { get; set; }
        /// <summary>旧格式：仅 key 字符串数组（读取时自动转换，保留向后兼容）。</summary>
        public List<string>? Keys { get; set; }
    }

    private readonly object _lock = new();
    private readonly string _fileName;
    private List<HistoryItem> _items;
    private CancellationTokenSource? _saveCts;

    /// <param name="fileName">缓存文件名（测试可注入隔离文件，默认 recent.json）。</param>
    public HistoryStore(string? fileName = null)
    {
        _fileName = fileName ?? FileName;
        var file = CacheStore.ReadJson<HistoryFile>(_fileName);
        _items = file?.Items
            ?? file?.Keys?.Select(k => new HistoryItem(k, string.Empty, DateTime.MinValue)).ToList()
            ?? new List<HistoryItem>();
    }

    public IReadOnlyList<string> Keys
    {
        get { lock (_lock) return _items.Select(i => i.Key).ToArray(); }
    }

    public IReadOnlyList<HistoryItem> Items
    {
        get { lock (_lock) return _items.ToArray(); }
    }

    /// <summary>立即落盘未写入的历史（程序退出时调用，避免 2 秒防抖窗口内丢失）。</summary>
    public void Flush()
    {
        CancellationTokenSource? cts;
        List<HistoryItem> snapshot;
        lock (_lock)
        {
            cts = _saveCts;
            _saveCts = null;
            snapshot = _items.ToList();
        }
        cts?.Cancel();
        CacheStore.WriteJson(_fileName, new HistoryFile { Items = snapshot });
    }

    public void Add(string? key, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        lock (_lock)
        {
            _items.RemoveAll(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase));
            _items.Insert(0, new HistoryItem(key, title ?? string.Empty, DateTime.UtcNow));
            if (_items.Count > MaxEntries)
                _items.RemoveRange(MaxEntries, _items.Count - MaxEntries);
            ScheduleSave();
        }
    }

    /// <summary>2 秒防抖：连续换台只落最后一次盘，写入移出调用线程。</summary>
    private void ScheduleSave()
    {
        _saveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _saveCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelay, cts.Token).ConfigureAwait(false);
                List<HistoryItem> snapshot;
                lock (_lock)
                {
                    // 已被更新的批次或 Flush 取代时不再写旧快照。
                    if (!ReferenceEquals(_saveCts, cts))
                        return;
                    snapshot = _items.ToList();
                }
                CacheStore.WriteJson(_fileName, new HistoryFile { Items = snapshot });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Warn($"播放历史写盘失败：{ex.Message}");
            }
        });
    }
}
