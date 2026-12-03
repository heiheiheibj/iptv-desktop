namespace IptvDesktop.Services;

/// <summary>最近播放记录：按频道稳定键保存，最多 50 条，最近优先。</summary>
public sealed class HistoryStore
{
    private const string FileName = "recent.json";
    private const int MaxEntries = 50;

    private sealed class HistoryFile
    {
        public List<string> Keys { get; set; } = new();
    }

    private readonly object _lock = new();
    private List<string> _keys;

    public HistoryStore()
    {
        _keys = CacheStore.ReadJson<HistoryFile>(FileName)?.Keys ?? new List<string>();
    }

    public IReadOnlyList<string> Keys
    {
        get { lock (_lock) return _keys.ToArray(); }
    }

    public void Add(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        lock (_lock)
        {
            _keys.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            _keys.Insert(0, key);
            if (_keys.Count > MaxEntries)
                _keys.RemoveRange(MaxEntries, _keys.Count - MaxEntries);
            CacheStore.WriteJson(FileName, new HistoryFile { Keys = _keys });
        }
    }
}
