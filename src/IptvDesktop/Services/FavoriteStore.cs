using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>收藏频道的本地持久化（按线路键存储，缓存目录 favorites.json）。</summary>
public sealed class FavoriteStore
{
    private const string FileName = "favorites.json";
    private readonly string _fileName;

    private sealed class FavoriteFile
    {
        public HashSet<string> Ids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public HashSet<string> Ids { get; }

    /// <param name="fileName">缓存文件名（测试可注入隔离文件，默认 favorites.json）。</param>
    public FavoriteStore(string? fileName = null)
    {
        _fileName = fileName ?? FileName;
        var loaded = CacheStore.ReadJson<FavoriteFile>(_fileName);
        Ids = loaded?.Ids is { } ids
            ? new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public bool Contains(string? channelId) =>
        !string.IsNullOrEmpty(channelId) && Ids.Contains(channelId);

    public bool Toggle(string? channelId)
    {
        if (string.IsNullOrEmpty(channelId))
            return false;
        var added = Ids.Add(channelId);
        if (!added)
            Ids.Remove(channelId);
        Save();
        return added;
    }

    public void Save() => CacheStore.WriteJson(_fileName, new FavoriteFile
    {
        Ids = new HashSet<string>(Ids, StringComparer.OrdinalIgnoreCase)
    });

    /// <summary>把旧版 tvg-id/URL 收藏迁移为线路键，无法区分的旧 tvg-id 会展开到同 ID 的所有线路。</summary>
    public int MigrateToCatalog(IEnumerable<Channel> channels)
    {
        var catalog = channels.ToArray();
        var exact = catalog.Select(c => c.LineKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byLegacy = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in catalog)
        {
            foreach (var key in channel.LegacyKeys.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!byLegacy.TryGetValue(key, out var list))
                    byLegacy[key] = list = new List<Channel>();
                list.Add(channel);
            }
        }

        var migrated = 0;
        var changed = false;
        foreach (var oldKey in Ids.ToArray())
        {
            if (exact.Contains(oldKey) || !byLegacy.TryGetValue(oldKey, out var matches))
                continue;
            foreach (var channel in matches)
                if (Ids.Add(channel.LineKey)) migrated++;
            changed |= Ids.Remove(oldKey);
        }
        if (changed)
            Save();
        return migrated;
    }

    /// <summary>导出收藏（每行一个稳定键）；带 url: 前缀的是无 tvg-id 频道。</summary>
    public string Export() => string.Join(Environment.NewLine, Ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    /// <summary>导入收藏，与现有集合合并；返回新增数量。</summary>
    public int Import(string text)
    {
        var added = 0;
        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var key = line.Trim();
            if (key.Length > 0 && Ids.Add(key))
                added++;
        }
        if (added > 0)
            Save();
        return added;
    }
}
