namespace IptvDesktop.Models;

public sealed class Catalog
{
    public List<Channel> Channels { get; set; } = new();
    public CatalogSummary Summary { get; set; } = new();
    public string? EpgUrl { get; set; }
    public bool FromCache { get; set; }
    public int AddedSincePrevious { get; set; }
    public int RemovedSincePrevious { get; set; }
    public DateTimeOffset LoadedAt { get; set; } = DateTimeOffset.UtcNow;
}
