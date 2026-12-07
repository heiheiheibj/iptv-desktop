using System.Net;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public sealed class CatalogService
{
    public const string DefaultSourceUrl = "https://iptv-org.github.io/iptv/index.m3u";
    /// <summary>随发布包分发的 M3U 路径（优先使用，避免用户机器联网下载片源）。</summary>
    public static string BundledM3uPath =>
        Path.Combine(AppContext.BaseDirectory, "data", "index.m3u");
    private const string CatalogFile = "catalog.json";
    private const string SummaryFile = "catalog-summary.txt";
    private const int LoadTimeoutSeconds = 12;

    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isOnline;
    private readonly Func<Catalog?> _readCache;

    public CatalogService(HttpClient httpClient, Func<bool>? isOnline = null, Func<Catalog?>? readCache = null)
    {
        _httpClient = httpClient;
        _isOnline = isOnline ?? (() => NetworkStatus.IsOnline);
        _readCache = readCache ?? ReadCachedFromDisk;
    }

    public static HttpClient CreateHttpClient()
    {
        var handler = RemoteUriGuard.CreateGuardedHttpHandler(allowPrivateNetwork: true, allowLoopback: false);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public Catalog? LoadCached()
    {
        var cached = _readCache();
        if (cached is not null)
        {
            cached.FromCache = true;
            foreach (var channel in cached.Channels)
            {
                var renamed = string.Equals(channel.Country, "中国", StringComparison.Ordinal);
                if (renamed)
                    channel.Country = "中国大陆地区";
                if (renamed || string.IsNullOrEmpty(channel.SearchBlob))
                    channel.SearchBlob = BuildSearchBlob(channel);
            }
        }
        return cached;
    }

    private static Catalog? ReadCachedFromDisk() => CacheStore.ReadJson<Catalog>(CatalogFile);

    public Task<Catalog?> LoadCachedAsync(CancellationToken cancellationToken = default) =>
        Task.Run(LoadCached, cancellationToken);

    private const string HistoryFile = "catalog-history.json";

    public sealed record CatalogChange(DateTimeOffset AtUtc, int Added, int Removed, int Total);

    private sealed class CatalogHistory
    {
        public List<CatalogChange> Changes { get; set; } = new();
    }

    /// <summary>记录片源变更历史（最多 60 条）。</summary>
    public void RecordChange(int added, int removed, int total)
    {
        var history = CacheStore.ReadJson<CatalogHistory>(HistoryFile) ?? new CatalogHistory();
        history.Changes.Add(new CatalogChange(DateTimeOffset.UtcNow, added, removed, total));
        if (history.Changes.Count > 60)
            history.Changes.RemoveRange(0, history.Changes.Count - 60);
        CacheStore.WriteJson(HistoryFile, history);
    }

    public IReadOnlyList<CatalogChange> ReadHistory() =>
        (CacheStore.ReadJson<CatalogHistory>(HistoryFile)?.Changes ?? new List<CatalogChange>()).AsReadOnly();

    public async Task<Catalog> LoadAsync(
        string sourceUrl,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        bool preferBundled = false)
    {
        var cached = await LoadCachedAsync(cancellationToken).ConfigureAwait(false);

        // 首次启动优先用随包分发的 M3U：用户机器无需联网下载片源，直接得到完整频道列表。
        if (preferBundled && File.Exists(BundledM3uPath))
        {
            try
            {
                progress?.Report("正在从内置片源读取频道…");
                var text = await File.ReadAllTextAsync(BundledM3uPath, cancellationToken).ConfigureAwait(false);
                var parsed = M3uParser.Parse(text);
                var channels = Dedupe(parsed.Channels);
                var summary = BuildSummary(channels, sourceUrl, parsed.EpgUrl);
                var oldKeys = cached?.Channels.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                              ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var newKeys = channels.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var result = new Catalog
                {
                    Channels = channels,
                    EpgUrl = parsed.EpgUrl,
                    Summary = summary,
                    FromCache = false,
                    LoadedAt = DateTimeOffset.UtcNow,
                    AddedSincePrevious = newKeys.Count(k => !oldKeys.Contains(k)),
                    RemovedSincePrevious = oldKeys.Count(k => !newKeys.Contains(k))
                };
                CacheStore.WriteJson(CatalogFile, result);
                CacheStore.WriteText(SummaryFile, summary.ToReadableText());
                RecordChange(result.AddedSincePrevious, result.RemovedSincePrevious, channels.Count);
                progress?.Report($"内置片源加载完成：{channels.Count} 个频道");
                return result;
            }
            catch (Exception ex)
            {
                progress?.Report($"内置片源读取失败：{ex.Message}，改用缓存或网络片源");
            }
        }

        if (!_isOnline())
        {
            var hasCache = cached is { Channels.Count: > 0 };
            var reason = hasCache ? "当前离线，显示缓存目录" : "当前离线，暂无缓存目录";
            if (hasCache)
            {
                cached!.FromCache = true;
                cached.DegradedReason = reason;
                progress?.Report(reason);
                return cached;
            }

            progress?.Report(reason);
            return EmptyCatalog(reason);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(LoadTimeoutSeconds));
        var token = timeoutCts.Token;

        try
        {
            if (!RemoteUriGuard.TryValidateHttpUri(sourceUrl, out var validatedUri, out var guardError, allowPrivateNetwork: false)
                || validatedUri is null)
                throw new InvalidOperationException(guardError ?? "片源地址未通过安全校验");

            progress?.Report("正在拉取片源…");
            using var request = new HttpRequestMessage(HttpMethod.Get, validatedUri);
            request.Headers.TryAddWithoutValidation("User-Agent", "IptvDesktop/1.0 (+https://github.com/iptv-org/iptv)");
            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            progress?.Report("正在解析频道…");
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);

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
                RecordChange(added, removed, channels.Count);
                progress?.Report($"片源更新完成：新增 {added}，移除 {removed}，现有 {channels.Count} 个频道（跳过 {parsed.SkippedLines} 行）");
                return result;
            }, token).ConfigureAwait(false);

            return catalog;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException
                ? $"拉取片源超时（{LoadTimeoutSeconds} 秒）"
                : $"拉取失败（{ex.Message}）";

            if (cached is { Channels.Count: > 0 })
            {
                cached.FromCache = true;
                cached.DegradedReason = $"{reason}，已加载缓存目录";
                progress?.Report(cached.DegradedReason);
                return cached;
            }

            // 空目录绝不写回缓存，避免一次失败覆盖历史片源。
            var empty = EmptyCatalog($"{reason}，暂无缓存目录，请稍后重试");
            progress?.Report(empty.DegradedReason!);
            return empty;
        }
    }

    private static Catalog EmptyCatalog(string reason) => new()
    {
        DegradedReason = reason,
        FromCache = false,
        LoadedAt = DateTimeOffset.UtcNow
    };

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

    private static string ChannelKey(Channel channel) => channel.Key;

    private static string BuildSearchBlob(Channel channel) => string.Join("\n",
        channel.Name, channel.RawName, channel.Id, channel.Country, channel.CountryCode,
        channel.Language, channel.CategoryText, string.Join(" ", channel.Categories), channel.Url);

    private static void Increment(Dictionary<string, int> map, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            key = "其他";
        map[key] = map.TryGetValue(key, out var count) ? count + 1 : 1;
    }

    public static string NormalizeChannelMatchName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        var s = System.Text.RegularExpressions.Regex.Replace(
            name.Trim(),
            @"\s*(\([^)]*\)|\[[^\]]*\])",
            string.Empty);
        s = System.Text.RegularExpressions.Regex.Replace(
            s.Trim(),
            @"\s+(HD|SD|FHD|UHD|4K)$",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s.Trim();
    }

    public static Channel? FindAlternateSource(
        IReadOnlyList<Channel> channels,
        Channel failedChannel,
        ISet<string> triedUrls,
        Func<Channel, CheckResult?>? resultProvider = null,
        Func<string, int>? stabilityPenaltyProvider = null)
    {
        var target = NormalizeChannelMatchName(failedChannel.Name);
        if (string.IsNullOrEmpty(target))
            return null;

        return channels
            .Where(c => !string.IsNullOrWhiteSpace(c.Url) &&
                        !triedUrls.Contains(c.Url) &&
                        !string.Equals(c.Url, failedChannel.Url, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(NormalizeChannelMatchName(c.Name), target, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c =>
            {
                var res = resultProvider?.Invoke(c);
                if (res is { Status: CheckStatus.Online }) return 0;
                if (res is null || res.Status == CheckStatus.Unknown) return 1;
                return 2;
            })
            .ThenBy(c => stabilityPenaltyProvider?.Invoke(c.Url) ?? 0)
            .ThenBy(c => resultProvider?.Invoke(c)?.LatencyMs is > 0 and var ms ? ms : int.MaxValue)
            .FirstOrDefault();
    }

    public async Task<(List<Channel> Channels, int Added, string? EpgUrl)> MergeCustomM3uAsync(
        Catalog existingCatalog,
        string sourcePathOrUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(existingCatalog);
        if (string.IsNullOrWhiteSpace(sourcePathOrUrl))
            throw new ArgumentException("请填写有效的本地路径或 M3U 链接", nameof(sourcePathOrUrl));

        var trimmed = sourcePathOrUrl.Trim();
        bool isRemoteSource = false;
        string text;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (!RemoteUriGuard.TryValidateHttpUri(trimmed, out var validatedUri, out var guardError, allowPrivateNetwork: false)
                || validatedUri is null)
                throw new InvalidOperationException(guardError ?? "订阅链接未通过安全校验");

            isRemoteSource = true;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            text = await _httpClient.GetStringAsync(validatedUri, cts.Token).ConfigureAwait(false);
        }
        else if (File.Exists(trimmed))
        {
            text = await File.ReadAllTextAsync(trimmed, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new FileNotFoundException("找不到指定的 M3U 文件，或链接格式不正确。", trimmed);
        }

        var parsed = M3uParser.Parse(text);
        var seenUrl = existingCatalog.Channels
            .Select(c => c.Url.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var merged = new List<Channel>(existingCatalog.Channels.Count + parsed.Channels.Count);
        merged.AddRange(existingCatalog.Channels);

        int added = 0;
        foreach (var ch in parsed.Channels)
        {
            if (string.IsNullOrWhiteSpace(ch.Url) || !seenUrl.Add(ch.Url.Trim()))
                continue;
            // 若频道为 HTTP/HTTPS 链接，禁止包含回环/元数据地址；若来自远端订阅链接，则同样禁止内网 IP（本地 M3U 保留局域网 IPTV 代理支持）。
            if (Uri.TryCreate(ch.Url.Trim(), UriKind.Absolute, out var chUri)
                && (chUri.Scheme == Uri.UriSchemeHttp || chUri.Scheme == Uri.UriSchemeHttps)
                && !RemoteUriGuard.TryValidateHttpUri(
                    ch.Url,
                    out _,
                    out _,
                    allowPrivateNetwork: !isRemoteSource,
                    allowLoopback: false))
            {
                continue;
            }
            ch.IsCustomImported = true;
            ch.SearchBlob = BuildSearchBlob(ch);
            merged.Add(ch);
            added++;
        }

        merged = merged.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return (merged, added, parsed.EpgUrl);
    }
}
