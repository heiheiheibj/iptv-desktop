using IptvDesktop.Models;
using System.Net.Http.Headers;
using System.Text;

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
    private const long MaxRemoteM3uBytes = 32L * 1024 * 1024;
    private const long MaxLocalM3uBytes = 128L * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Func<bool> _isOnline;
    private readonly Func<Catalog?> _readCache;
    private readonly Func<Catalog, bool> _writeCache;

    public CatalogService(HttpClient httpClient, Func<bool>? isOnline = null,
        Func<Catalog?>? readCache = null, Func<Catalog, bool>? writeCache = null)
    {
        _httpClient = httpClient;
        _isOnline = isOnline ?? (() => NetworkStatus.IsOnline);
        _readCache = readCache ?? ReadCachedFromDisk;
        _writeCache = writeCache ?? WriteCacheToDisk;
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
            var rebuildSummary = cached.Summary?.Total != cached.Channels.Count;
            foreach (var channel in cached.Channels)
            {
                var renamed = string.Equals(channel.Country, "中国", StringComparison.Ordinal);
                if (renamed)
                {
                    channel.Country = "中国大陆地区";
                    rebuildSummary = true;
                }
                if (renamed || string.IsNullOrEmpty(channel.SearchBlob))
                    channel.SearchBlob = BuildSearchBlob(channel);
            }
            if (rebuildSummary)
                cached.Summary = BuildSummary(cached.Channels, DefaultSourceUrl, cached.EpgUrl);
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
                var text = await ReadFileTextWithLimitAsync(BundledM3uPath, MaxLocalM3uBytes, cancellationToken)
                    .ConfigureAwait(false);
                var result = ParseAndSave(text, sourceUrl, cached, preserveCustom: false, cancellationToken);
                progress?.Report($"内置片源加载完成：{result.Channels.Count} 个频道");
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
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
            var text = await ReadTextWithLimitAsync(response.Content, MaxRemoteM3uBytes, token)
                .ConfigureAwait(false);

            // 解析、去重、统计与写盘全在后台线程完成，避免阻塞 UI 线程。
            var catalog = await Task.Run(
                () => ParseAndSave(text, sourceUrl, cached, preserveCustom: true, token), token).ConfigureAwait(false);
            progress?.Report($"片源更新完成：新增 {catalog.AddedSincePrevious}，移除 {catalog.RemovedSincePrevious}，现有 {catalog.Channels.Count} 个频道");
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

    private Catalog ParseAndSave(
        string text, string sourceUrl, Catalog? cached, bool preserveCustom, CancellationToken token)
    {
        var parsed = M3uParser.Parse(text);
        var channels = Dedupe(parsed.Channels);
        // 必须在合入自定义频道之前验证上游结果，防止 HTTP 200 的错误页覆盖可用目录。
        if (channels.Count == 0)
            throw new InvalidDataException("片源未包含有效频道");

        var epgUrl = parsed.EpgUrl;
        if (preserveCustom && cached is not null)
        {
            var custom = cached.Channels.Where(c => c.IsCustomImported).ToList();
            if (custom.Count > 0)
            {
                // 用户导入项按地址覆盖公共片源，保留用户设置的名称、请求头和自定义标识。
                // 片源目录本身仍按线路键去重，同地址不同请求头的公共线路不会互相覆盖。
                var urls = custom.Select(c => c.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
                channels.RemoveAll(c => urls.Contains(c.Url));
                channels.AddRange(custom);
                epgUrl ??= cached.EpgUrl;
            }
        }

        channels = channels.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var oldKeys = cached?.Channels.Select(c => c.LineKey).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var newKeys = channels.Select(c => c.LineKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Catalog
        {
            Channels = channels,
            EpgUrl = epgUrl,
            Summary = BuildSummary(channels, sourceUrl, epgUrl),
            AddedSincePrevious = newKeys.Count(k => !oldKeys.Contains(k)),
            RemovedSincePrevious = oldKeys.Count(k => !newKeys.Contains(k))
        };
        token.ThrowIfCancellationRequested();
        if (!_writeCache(result))
            result.DegradedReason = "新片源仅本次可用，缓存写入失败";
        return result;
    }

    internal async Task<Catalog?> ImportAndSaveAsync(Catalog current, string source, CancellationToken token)
    {
        var (channels, added, epgUrl) = await MergeCustomM3uAsync(current, source, token).ConfigureAwait(false);
        if (added == 0)
            return null;

        var updated = new Catalog
        {
            Channels = channels,
            EpgUrl = string.IsNullOrWhiteSpace(current.EpgUrl) ? epgUrl : current.EpgUrl,
            AddedSincePrevious = added
        };
        updated.Summary = BuildSummary(channels, DefaultSourceUrl, updated.EpgUrl);
        token.ThrowIfCancellationRequested();
        if (!_writeCache(updated))
            throw new IOException("无法保存频道目录，请检查缓存目录权限和磁盘空间。");
        return updated;
    }

    private bool WriteCacheToDisk(Catalog catalog)
    {
        if (!CacheStore.TryWriteJson(CatalogFile, catalog))
            return false;
        CacheStore.WriteText(SummaryFile, catalog.Summary.ToReadableText());
        RecordChange(catalog.AddedSincePrevious, catalog.RemovedSincePrevious, catalog.Channels.Count);
        return true;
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
        var seenLineKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Channel>();

        foreach (var channel in channels)
        {
            if (string.IsNullOrWhiteSpace(channel.Url))
                continue;

            if (!seenLineKey.Add(channel.LineKey))
                continue;

            channel.SearchBlob = BuildSearchBlob(channel);
            result.Add(channel);
        }

        return result;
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
        Func<string, int>? stabilityPenaltyProvider = null,
        Func<Channel, int>? stabilityChannelPenaltyProvider = null)
    {
        var target = NormalizeChannelMatchName(failedChannel.Name);
        var failedKey = failedChannel.LineKey;
        var id = failedChannel.Id.Trim();

        // 同 ID 的别名也可用。仅按台名匹配时，排除明确来自其他地区的同名频道。
        return channels
            .Where(c => !string.IsNullOrWhiteSpace(c.Url) && !triedUrls.Contains(c.LineKey) && c.LineKey != failedKey)
            .Select(c => new
            {
                Channel = c,
                SameId = id.Length > 0 && string.Equals(c.Id.Trim(), id, StringComparison.OrdinalIgnoreCase),
                Region = RegionRank(failedChannel, c)
            })
            .Where(x => x.SameId || x.Region < 2 && target.Length > 0 &&
                string.Equals(NormalizeChannelMatchName(x.Channel.Name), target, StringComparison.OrdinalIgnoreCase))
            .Select(x => (Match: x, Result: resultProvider?.Invoke(x.Channel)))
            .OrderByDescending(x => x.Match.SameId)
            .ThenBy(x => x.Match.Region)
            .ThenBy(x => x.Result is { IsOnline: true } ? 0 : x.Result is null or { Status: CheckStatus.Unknown } ? 1 : 2)
            .ThenBy(x => stabilityChannelPenaltyProvider?.Invoke(x.Match.Channel)
                ?? stabilityPenaltyProvider?.Invoke(x.Match.Channel.Url) ?? 0)
            .ThenBy(x => x.Result?.LatencyMs is > 0 and var ms ? ms : long.MaxValue)
            .Select(x => x.Match.Channel)
            .FirstOrDefault();
    }

    private static int RegionRank(Channel first, Channel other)
    {
        if (!string.IsNullOrWhiteSpace(first.CountryCode) && !string.IsNullOrWhiteSpace(other.CountryCode))
            return string.Equals(first.CountryCode, other.CountryCode, StringComparison.OrdinalIgnoreCase) ? 0 : 2;
        if (string.IsNullOrWhiteSpace(first.Country) || first.Country == "其他" ||
            string.IsNullOrWhiteSpace(other.Country) || other.Country == "其他")
            return 1;
        return string.Equals(first.Country, other.Country, StringComparison.OrdinalIgnoreCase) ? 0 : 2;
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
            using var request = new HttpRequestMessage(HttpMethod.Get, validatedUri);
            request.Headers.TryAddWithoutValidation("User-Agent", "IptvDesktop/1.0");
            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            text = await ReadTextWithLimitAsync(response.Content, MaxRemoteM3uBytes, cts.Token)
                .ConfigureAwait(false);
        }
        else if (File.Exists(trimmed))
        {
            text = await ReadFileTextWithLimitAsync(trimmed, MaxLocalM3uBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            throw new FileNotFoundException("找不到指定的 M3U 文件，或链接格式不正确。", trimmed);
        }

        var parsed = M3uParser.Parse(text);
        var seenLineKey = existingCatalog.Channels
            .Select(c => c.LineKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var merged = new List<Channel>(existingCatalog.Channels.Count + parsed.Channels.Count);
        merged.AddRange(existingCatalog.Channels);

        int added = 0;
        foreach (var ch in parsed.Channels)
        {
            if (string.IsNullOrWhiteSpace(ch.Url) || !seenLineKey.Add(ch.LineKey))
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

    private static async Task<string> ReadFileTextWithLimitAsync(
        string path,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        if (length > maxBytes)
            throw new InvalidDataException($"M3U 文件超过大小上限（{maxBytes / (1024 * 1024)} MB）");

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);
        using var content = new StreamContent(stream);
        return await ReadTextWithLimitAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ReadTextWithLimitAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var declared = content.Headers.ContentLength;
        if (declared is > 0 && declared.Value > maxBytes)
            throw new InvalidDataException($"远程 M3U 响应超过大小上限（{maxBytes / (1024 * 1024)} MB）");

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"远程 M3U 响应超过大小上限（{maxBytes / (1024 * 1024)} MB）");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        buffer.Position = 0;
        var encoding = ResolveEncoding(content.Headers.ContentType);
        using var reader = new StreamReader(buffer, encoding, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Encoding ResolveEncoding(MediaTypeHeaderValue? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType?.CharSet))
            return new UTF8Encoding(false, true);
        try
        {
            return Encoding.GetEncoding(contentType.CharSet.Trim('"', '\''),
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch
        {
            return new UTF8Encoding(false, true);
        }
    }
}
