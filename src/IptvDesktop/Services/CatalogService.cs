using System.Net;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public sealed class CatalogService
{
    public const string DefaultSourceUrl = "https://iptv-org.github.io/iptv/index.m3u";
    private const string CatalogFile = "catalog.json";
    private const string SummaryFile = "catalog-summary.txt";

    private readonly HttpClient _httpClient;

    public CatalogService(HttpClient httpClient) => _httpClient = httpClient;

    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public Catalog? LoadCached()
    {
        var cached = CacheStore.ReadJson<Catalog>(CatalogFile);
        if (cached is not null)
        {
            cached.FromCache = true;
            foreach (var channel in cached.Channels)
            {
                if (string.IsNullOrEmpty(channel.SearchBlob))
                    channel.SearchBlob = BuildSearchBlob(channel);
            }
        }
        return cached;
    }

    public Task<Catalog?> LoadCachedAsync(CancellationToken cancellationToken = default) =>
        Task.Run(LoadCached, cancellationToken);

    public async Task<Catalog> LoadAsync(
        string sourceUrl,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var cached = await LoadCachedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            progress?.Report("正在拉取片源…");
            using var request = new HttpRequestMessage(HttpMethod.Get, sourceUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", "IptvDesktop/1.0 (+https://github.com/iptv-org/iptv)");
            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            progress?.Report("正在解析频道…");
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // 解析、去重、统计与写盘全在后台线程完成，避免阻塞 UI 线程。
            var catalog = await Task.Run(() =>
            {
                var parsed = M3uParser.Parse(text);
                var channels = Dedupe(parsed.Channels);

                var oldKeys = cached?.Channels.Select(ChannelKey).ToHashSet(StringComparer.OrdinalIgnoreCase)
                              ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var newKeys = channels.Select(ChannelKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var added = newKeys.Count(k => !oldKeys.Contains(k));
                var removed = oldKeys.Count(k => !newKeys.Contains(k));

                var summary = BuildSummary(channels, sourceUrl, parsed.EpgUrl);
                var result = new Catalog
                {
                    Channels = channels,
                    EpgUrl = parsed.EpgUrl,
                    Summary = summary,
                    FromCache = false,
                    AddedSincePrevious = added,
                    RemovedSincePrevious = removed,
                    LoadedAt = DateTimeOffset.UtcNow
                };

                CacheStore.WriteJson(CatalogFile, result);
                CacheStore.WriteText(SummaryFile, summary.ToReadableText());
                progress?.Report($"片源更新完成：新增 {added}，移除 {removed}，现有 {channels.Count} 个频道（跳过 {parsed.SkippedLines} 行）");
                return result;
            }, cancellationToken).ConfigureAwait(false);

            return catalog;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (cached is { Channels.Count: > 0 })
            {
                cached.FromCache = true;
                progress?.Report($"拉取失败（{ex.Message}），已加载上次缓存：{cached.Channels.Count} 个频道");
                return cached;
            }
            throw;
        }
    }

    public string? ReadCachedSummary() => CacheStore.ReadText(SummaryFile);

    /// <summary>从内存频道实时重建可读统计（分类已翻译为中文），不依赖磁盘缓存文件的新旧。</summary>
    public static string BuildReadableSummary(Catalog catalog) =>
        BuildSummary(catalog.Channels, DefaultSourceUrl, catalog.EpgUrl).ToReadableText();

    private static List<Channel> Dedupe(IEnumerable<Channel> channels)
    {
        var seenUrl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenId = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Channel>();

        foreach (var channel in channels)
        {
            if (string.IsNullOrWhiteSpace(channel.Url))
                continue;

            if (!seenUrl.Add(channel.Url.Trim()))
                continue;

            if (!string.IsNullOrWhiteSpace(channel.Id) && !seenId.Add(channel.Id.Trim()))
                continue;

            channel.SearchBlob = BuildSearchBlob(channel);
            result.Add(channel);
        }

        return result.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static CatalogSummary BuildSummary(List<Channel> channels, string sourceUrl, string? epgUrl)
    {
        var summary = new CatalogSummary
        {
            SourceUrl = sourceUrl,
            LoadedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            Total = channels.Count,
            EpgUrl = epgUrl
        };

        foreach (var channel in channels)
        {
            Increment(summary.ByCountry, channel.Country);
            Increment(summary.ByLanguage, channel.Language);
            foreach (var category in channel.TranslatedCategories)
                Increment(summary.ByCategory, category);
        }

        return summary;
    }

    private static string ChannelKey(Channel channel) =>
        string.IsNullOrWhiteSpace(channel.Id) ? channel.Url.Trim() : channel.Id.Trim();

    private static string BuildSearchBlob(Channel channel) => string.Join("\n",
        channel.Name, channel.RawName, channel.Id, channel.Country, channel.CountryCode,
        channel.Language, channel.CategoryText, string.Join(" ", channel.Categories), channel.Url);

    private static void Increment(Dictionary<string, int> map, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            key = "其他";
        map[key] = map.TryGetValue(key, out var count) ? count + 1 : 1;
    }
}
