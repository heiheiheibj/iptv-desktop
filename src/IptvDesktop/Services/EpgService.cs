using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace IptvDesktop.Services;

public sealed record EpgProgram(string Title, DateTimeOffset Start, DateTimeOffset End, string? Description, string? Category = null);

/// <summary>轻量 XMLTV 读取：按频道 id 索引，给出当前/下一节目。结果进程内缓存 30 分钟。</summary>
public sealed class EpgService
{
    private const int CacheMinutes = 30;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(CacheMinutes);
    private readonly HttpClient _http;
    private readonly EpgApiClient? _api;
    private readonly Func<bool> _isOnline;
    private readonly Dictionary<string, (DateTimeOffset Fetched, Dictionary<string, List<EpgProgram>> Index)> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<Dictionary<string, List<EpgProgram>>?>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();

    public EpgService(HttpClient http, Func<bool> isOnline, EpgApiClient? api = null)
    {
        _http = http;
        _isOnline = isOnline;
        _api = api;
    }

    /// <summary>EPG API 最近一次失败原因（如服务端 502、Key 无效），供界面提示。</summary>
    public string? ApiLastError => _api?.LastError;

    /// <summary>取当前与下一节目；无 EPG 地址、离线或解析失败时返回 null。</summary>
    public async Task<(EpgProgram? Current, EpgProgram? Next)> GetNowNextAsync(
        string? epgUrl, string channelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(epgUrl) || string.IsNullOrWhiteSpace(channelId) || !_isOnline())
            return (null, null);

        var index = await GetIndexAsync(epgUrl, cancellationToken).ConfigureAwait(false);
        if (index is null || !index.TryGetValue(channelId, out var programs) || programs.Count == 0)
            return (null, null);

        var now = DateTimeOffset.UtcNow;
        var current = programs.LastOrDefault(p => p.Start <= now && p.End > now);
        var next = programs.FirstOrDefault(p => p.Start > now);
        return (current, next);
    }

    /// <summary>取指定频道的节目列表（供完整节目单弹窗使用）。</summary>
    public async Task<IReadOnlyList<EpgProgram>> GetProgramsAsync(
        string? epgUrl, string channelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelId) || !_isOnline())
            return Array.Empty<EpgProgram>();

        // 配置了 EPG API Key 时优先走 Flask API；未配置/401/429 时静默回退原有 XMLTV 流程。
        if (_api is not null)
        {
            var response = await _api.GetAsync<EpgApiProgramsResponse>("api/epg", new Dictionary<string, string>
            {
                ["channel"] = channelId,
                ["date"] = DateTime.Now.ToString("yyyy-MM-dd")
            }, cancellationToken).ConfigureAwait(false);
            if (response?.Items is { Count: > 0 })
                return response.Items.Select(p => new EpgProgram(p.Title, p.Start, p.End, p.Description)).ToList();
        }

        if (string.IsNullOrWhiteSpace(epgUrl))
            return Array.Empty<EpgProgram>();
        var index = await GetIndexAsync(epgUrl, cancellationToken).ConfigureAwait(false);
        return index is not null && index.TryGetValue(channelId, out var programs)
            ? programs
            : Array.Empty<EpgProgram>();
    }

    /// <summary>
    /// 频道详情节目单：只从 EPG API（服务端数据库）读取，不回退 XMLTV。
    /// 频道标识使用 channel.Key（如 CCTV10.cn@SD），与 API 的 m3u_key 一致。
    /// </summary>
    public async Task<IReadOnlyList<EpgProgram>> GetProgramsFromApiAsync(
        string channelKey, CancellationToken cancellationToken = default)
    {
        if (_api is null || string.IsNullOrWhiteSpace(channelKey) || !_isOnline())
            return Array.Empty<EpgProgram>();
        var response = await _api.GetAsync<EpgApiProgramsResponse>("api/epg", new Dictionary<string, string>
        {
            ["channel"] = channelKey,
            ["date"] = DateTime.Now.ToString("yyyy-MM-dd")
        }, cancellationToken).ConfigureAwait(false);
        return response?.Items is { Count: > 0 }
            ? response.Items.Select(p => new EpgProgram(p.Title, p.Start, p.End, p.Description, p.Category)).ToList()
            : Array.Empty<EpgProgram>();
    }

    private Task<Dictionary<string, List<EpgProgram>>?> GetIndexAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<Dictionary<string, List<EpgProgram>>?>? running = null;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(url, out var cached) && DateTimeOffset.UtcNow - cached.Fetched <= CacheTtl)
                return Task.FromResult<Dictionary<string, List<EpgProgram>>?>(cached.Index);
            // 并发换台时同一 EPG URL 只拉一次。
            if (!_inFlight.TryGetValue(url, out running))
            {
                running = FetchIndexAsync(url);
                _inFlight[url] = running;
                _ = running.ContinueWith(_ =>
                {
                    lock (_cacheLock)
                        _inFlight.Remove(url);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        // 换台只取消当前调用者的等待，其他频道仍可复用同一次下载。
        return running.WaitAsync(ct);
    }

    private async Task<Dictionary<string, List<EpgProgram>>?> FetchIndexAsync(string url)
    {
        if (!_isOnline())
            return null;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "IptvDesktop/1.0");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var raw = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var isGzip = string.Equals(response.Content.Headers.ContentEncoding.FirstOrDefault(), "gzip",
                StringComparison.OrdinalIgnoreCase);
            Stream stream = isGzip ? new GZipStream(raw, CompressionMode.Decompress) : raw;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var doc = await XDocument.LoadAsync(reader, LoadOptions.None, token).ConfigureAwait(false);

            var index = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in doc.Descendants("programme"))
            {
                var id = (string?)node.Attribute("channel");
                var start = ParseXmltvDate((string?)node.Attribute("start"));
                if (string.IsNullOrWhiteSpace(id) || start is null)
                    continue;
                var end = ParseXmltvDate((string?)node.Attribute("stop")) ?? start.Value.AddHours(1);
                var title = node.Element("title")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(title))
                    continue;
                var desc = node.Element("desc")?.Value.Trim();
                if (!index.TryGetValue(id, out var list))
                    index[id] = list = new List<EpgProgram>();
                list.Add(new EpgProgram(title, start.Value, end, desc));
            }
            foreach (var list in index.Values)
                list.Sort((a, b) => a.Start.CompareTo(b.Start));

            lock (_cacheLock)
                _cache[url] = (DateTimeOffset.UtcNow, index);
            return index;
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? ParseXmltvDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var match = System.Text.RegularExpressions.Regex.Match(
            value, @"^\s*(\d{14})\s*([+-]\d{4})?");
        if (!match.Success)
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed : null;

        if (!DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;
        var offset = TimeSpan.Zero;
        if (match.Groups[2].Success)
        {
            var raw = match.Groups[2].Value; // +0800 / -0500
            var sign = raw[0] == '-' ? -1 : 1;
            if (int.TryParse(raw.AsSpan(1, 2), out var hours) && int.TryParse(raw.AsSpan(3, 2), out var minutes))
                offset = new TimeSpan(sign * hours, sign * minutes, 0);
        }
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private sealed class EpgApiProgramsResponse
    {
        public string Channel { get; set; } = string.Empty;
        public string Date { get; set; } = string.Empty;
        public List<EpgApiProgram> Items { get; set; } = new();
    }

    private sealed class EpgApiProgram
    {
        public string Title { get; set; } = string.Empty;
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
    }
}
