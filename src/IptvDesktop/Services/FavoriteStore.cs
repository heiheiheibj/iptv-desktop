namespace IptvDesktop.Services;

/// <summary>收藏频道的本地持久化（按频道 Id 存储，缓存目录 favorites.json）。</summary>
public sealed class FavoriteStore
{
    private const string FileName = "favorites.json";

    private sealed class FavoriteFile
    {
        public HashSet<string> Ids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public HashSet<string> Ids { get; }

    public FavoriteStore()
    {
        var loaded = CacheStore.ReadJson<FavoriteFile>(FileName);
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

    public void Save() => CacheStore.WriteJson(FileName, new FavoriteFile
    {
        Ids = new HashSet<string>(Ids, StringComparer.OrdinalIgnoreCase)
    });
}
