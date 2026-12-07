using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// 轻量级时移能力初筛器：只读取 manifest 前 256 KB，不下载视频分片。
/// 判定规则严格按开发文档 v0.4 第 8、9 节；所有规则集中在此文件。
/// </summary>
public sealed class TimeShiftProbeService : IDisposable
{
    public const int MaxManifestBytes = 262144;
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(4);
    private const int MaxRedirects = 5;

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TimeShiftCache _cache;
    private readonly AppSettings _settings;

    /// <summary>仅用于单元测试注入本地服务器；生产默认关闭以防 SSRF。</summary>
    internal bool AllowLoopback { get; init; }

    public TimeShiftProbeService(
        HttpClient? httpClient,
        TimeShiftCache cache,
        AppSettings settings,
        bool allowLoopback = false)
    {
        _cache = cache;
        _settings = settings;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = RemoteUriGuard.CreateGuardedHttpHandler(
                allowPrivateNetwork: settings.TimeShiftAllowPrivateNetworks,
                allowLoopback: allowLoopback);
            // AllowAutoRedirect=false 已完全关闭自动跟随；重定向由 FetchManifestAsync 手动逐跳校验。
            // 不要设置 MaxAutomaticRedirections=0：该属性要求 >0，0 会在构造时抛 ArgumentOutOfRangeException。
            handler.AllowAutoRedirect = false;
            _http = new HttpClient(handler) { Timeout = TotalBudget };
            _ownsHttpClient = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    /// <param name="force">为真时使旧缓存失效，但仍受 SingleFlight 与并发上限约束。</param>
    public Task<TimeShiftProbeResult> ProbeAsync(Channel channel, bool force = false, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(channel.Url?.Trim(), UriKind.Absolute, out var uri))
            return Task.FromResult(TimeShiftProbeResult.FromEvidence(
                new TimeShiftEvidence { Protocol = "url" }, TimeShiftStatus.NotApplicable));
        var key = TimeShiftCache.BuildKey(uri, channel.Headers);
        return _cache.GetOrProbeAsync(key, ct => ProbeCoreAsync(channel, ct), force, cancellationToken);
    }

    internal static string CacheKey(Uri uri, IReadOnlyDictionary<string, string>? headers) =>
        TimeShiftCache.BuildKey(uri, headers);

    private async Task<TimeShiftProbeResult> ProbeCoreAsync(Channel channel, CancellationToken outerToken)
    {
        if (!RemoteUriGuard.TryValidateHttpUri(
                channel.Url,
                out var uri,
                out _,
                allowPrivateNetwork: _settings.TimeShiftAllowPrivateNetworks,
                allowLoopback: AllowLoopback)
            || uri is null)
        {
            return TimeShiftProbeResult.FromEvidence(new TimeShiftEvidence { Protocol = "url" }, TimeShiftStatus.NotApplicable);
        }

        var hints = AnalyzeHints(uri);
        var evidence = new TimeShiftEvidence
        {
            HasDvrUrlHint = hints.HasDvr,
            HasTimeParameterHint = hints.HasTime
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        linked.CancelAfter(TotalBudget);

        try
        {
            var manifest = await FetchManifestAsync(uri, channel.Headers, linked.Token).ConfigureAwait(false);
            evidence.ManifestReadTruncated = manifest.Truncated;
            if (manifest.Truncated)
                evidence.AddFeature("manifest-truncated");

            if (manifest.Text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                evidence.Protocol = "hls";
                return await ProbeHlsAsync(manifest, channel, evidence, hints, linked.Token).ConfigureAwait(false);
            }

            if (IsMpd(manifest.Text))
            {
                evidence.Protocol = "dash";
                return ProbeDash(manifest.Text, evidence, hints);
            }

            evidence.AddFeature("parse-failed");
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                urlHintOnly: hints.HasDvr || hints.HasTime, TimeShiftFailureKind.Parse);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            evidence.AddFeature("budget-exhausted");
            return Finish(evidence, TimeShiftStatus.Unknown, failure: TimeShiftFailureKind.Timeout);
        }
        catch (Exception ex)
        {
            if (ex is HttpRequestException && ex.Message.Contains("安全策略", StringComparison.Ordinal))
            {
                evidence.AddFeature("blocked-by-policy");
                return Finish(evidence, TimeShiftStatus.Unknown, failure: TimeShiftFailureKind.Blocked);
            }
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                urlHintOnly: hints.HasDvr || hints.HasTime, failure: TimeShiftFailureKind.Network);
        }
    }

    private static TimeShiftProbeResult Finish(
        TimeShiftEvidence evidence,
        TimeShiftStatus status,
        bool urlHintOnly = false,
        TimeShiftFailureKind failure = TimeShiftFailureKind.None)
    {
        evidence.Finish();
        return new TimeShiftProbeResult
        {
            Status = status,
            Evidence = evidence,
            UrlHintOnly = urlHintOnly,
            FailureKind = failure
        };
    }

    private static bool IsMpd(string text)
    {
        var start = text.IndexOf("<MPD", StringComparison.OrdinalIgnoreCase);
        return start >= 0 && start < 512;
    }

    private sealed record ManifestReadResult(string Text, Uri FinalUri, bool Truncated, HttpStatusCode Status);

    private async Task<ManifestReadResult> FetchManifestAsync(
        Uri startUri,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        var current = startUri;
        for (var hop = 0; ; hop++)
        {
            ValidateTarget(current);
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.TryAddWithoutValidation("Range", $"bytes=0-{MaxManifestBytes - 1}");
            if (headers is not null)
            {
                foreach (var pair in headers)
                {
                    if (pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && hop > 0)
                        continue;
                    request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                }
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (hop >= MaxRedirects)
                    throw new HttpRequestException("重定向次数超过上限");
                var next = new Uri(current, location);
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                    throw new HttpRequestException("安全策略禁止 HTTPS 降级为 HTTP");
                current = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                return new ManifestReadResult(string.Empty, current, false, response.StatusCode);

            var (text, truncated) = await ReadLimitedAsync(response, ct).ConfigureAwait(false);
            return new ManifestReadResult(text, response.RequestMessage?.RequestUri ?? current, truncated, response.StatusCode);
        }
    }

    private void ValidateTarget(Uri uri)
    {
        if (!RemoteUriGuard.TryValidateHttpUri(
                uri.AbsoluteUri,
                out _,
                out var error,
                allowPrivateNetwork: _settings.TimeShiftAllowPrivateNetworks,
                allowLoopback: AllowLoopback))
        {
            throw new HttpRequestException($"安全策略拒绝目标：{error}");
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var raw = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bufferStream = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        var truncated = false;
        while (true)
        {
            var read = await raw.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (total + read > MaxManifestBytes)
            {
                bufferStream.Write(buffer, 0, MaxManifestBytes - total);
                total = MaxManifestBytes;
                truncated = true;
                break;
            }
            bufferStream.Write(buffer, 0, read);
            total += read;
        }
        if (!truncated && total == MaxManifestBytes)
        {
            var probe = new byte[1];
            if (await raw.ReadAsync(probe, ct).ConfigureAwait(false) > 0)
                truncated = true;
        }
        return (Encoding.UTF8.GetString(bufferStream.ToArray()), truncated);
    }

    private static DvrHints AnalyzeHints(Uri uri)
    {
        var dvr = false;
        var time = false;
        foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Contains("dvr", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("timeshift", StringComparison.OrdinalIgnoreCase))
                dvr = true;
        }
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = pair.Split('=')[0];
            if (name.Contains("dvr", StringComparison.OrdinalIgnoreCase)
                || name.Contains("timeshift", StringComparison.OrdinalIgnoreCase))
                dvr = true;
            if (name.Equals("starttime", StringComparison.OrdinalIgnoreCase)
                || name.Equals("endtime", StringComparison.OrdinalIgnoreCase)
                || name.Equals("start", StringComparison.OrdinalIgnoreCase)
                || name.Equals("end", StringComparison.OrdinalIgnoreCase))
                time = true;
        }
        return new DvrHints(dvr, time);
    }

    private readonly record struct DvrHints(bool HasDvr, bool HasTime);

    private async Task<TimeShiftProbeResult> ProbeHlsAsync(
        ManifestReadResult manifest,
        Channel channel,
        TimeShiftEvidence evidence,
        DvrHints hints,
        CancellationToken ct)
    {
        var lines = manifest.Text.Split('\n').Select(l => l.Trim('\r', '\n')).ToList();
        if (lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase)))
        {
            evidence.AddFeature("m3u8-master-variant");
            var attempts = 0;
            foreach (var variantUri in SelectVariants(lines, manifest.FinalUri))
            {
                if (++attempts > 2)
                    break;
                ManifestReadResult variant;
                try
                {
                    variant = await FetchManifestAsync(variantUri, channel.Headers, ct).ConfigureAwait(false);
                }
                catch
                {
                    continue;
                }
                if (!variant.Text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (variant.Text.Contains("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                    continue;
                evidence.ManifestReadTruncated |= variant.Truncated;
                if (variant.Truncated)
                    evidence.AddFeature("manifest-truncated");
                return await ParseHlsMediaAsync(variant.Text, evidence, hints, ct).ConfigureAwait(false);
            }
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                urlHintOnly: hints.HasDvr || hints.HasTime, TimeShiftFailureKind.Parse);
        }

        return await ParseHlsMediaAsync(manifest.Text, evidence, hints, ct).ConfigureAwait(false);
    }

    private static IEnumerable<Uri> SelectVariants(List<string> lines, Uri baseUri)
    {
        for (var i = 0; i < lines.Count - 1; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;
            var uriLine = lines[i + 1];
            if (string.IsNullOrWhiteSpace(uriLine) || uriLine.StartsWith('#'))
                continue;
            if (Uri.TryCreate(baseUri, uriLine, out var resolved))
                yield return resolved;
        }
    }

    private async Task<TimeShiftProbeResult> ParseHlsMediaAsync(
        string text, TimeShiftEvidence evidence, DvrHints hints, CancellationToken ct)
    {
        evidence.AddFeature("m3u8-media-playlist");
        var lines = text.Split('\n').Select(l => l.Trim('\r', '\n')).ToList();
        double seconds = 0;
        string? playlistType = null;
        var hasEndList = false;
        var hasProgramDateTime = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["#EXTINF:".Length..].Split(',')[0].Trim();
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) && duration > 0)
                    seconds += duration;
            }
            else if (line.StartsWith("#EXT-X-PLAYLIST-TYPE:", StringComparison.OrdinalIgnoreCase))
                playlistType = line["#EXT-X-PLAYLIST-TYPE:".Length..].Trim();
            else if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
                hasEndList = true;
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.OrdinalIgnoreCase))
                hasProgramDateTime = true;
        }
        evidence.DeclaredWindowSeconds = (long)Math.Floor(seconds);
        evidence.AddFeature("hls-window");
        if (hasProgramDateTime)
            evidence.AddFeature("program-date-time");
        if (hasEndList)
            evidence.AddFeature("endlist");

        if (playlistType?.Equals("VOD", StringComparison.OrdinalIgnoreCase) == true)
        {
            evidence.AddFeature("playlist-type-vod");
            return Finish(evidence, TimeShiftStatus.Vod);
        }
        if (playlistType?.Equals("EVENT", StringComparison.OrdinalIgnoreCase) == true)
            evidence.AddFeature("playlist-type-event");
        if (hasEndList && playlistType is null)
        {
            evidence.AddFeature("ended-live");
            return Finish(evidence, TimeShiftStatus.Unknown);
        }

        var status = hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown;
        if (evidence.ManifestReadTruncated)
            return Finish(evidence, status, urlHintOnly: status == TimeShiftStatus.Possible);

        if (!string.IsNullOrWhiteSpace(_settings.TimeShiftHistoryUrlTemplate) && hints.HasTime)
        {
            var verified = await VerifyHistoricalHlsAsync(evidence, ct).ConfigureAwait(false);
            if (verified)
                return Finish(evidence, TimeShiftStatus.Limited);
        }

        return Finish(evidence, status, urlHintOnly: status == TimeShiftStatus.Possible);
    }

    /// <summary>
    /// 历史播放列表验证只在用户显式配置 URL 模板时执行；参数来自模板，不由程序猜测。
    /// 必须能从 #EXT-X-PROGRAM-DATE-TIME 核对绝对时间范围。
    /// </summary>
    private async Task<bool> VerifyHistoricalHlsAsync(TimeShiftEvidence evidence, CancellationToken ct)
    {
        var template = _settings.TimeShiftHistoryUrlTemplate;
        var end = DateTimeOffset.UtcNow.AddMinutes(-10);
        var start = end.AddHours(-1);
        var url = template
            .Replace("{start}", start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{end}", end.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{startUnix}", start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{endUnix}", end.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{startCompact}", start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{endCompact}", end.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var historyUri))
            return false;

        try
        {
            var manifest = await FetchManifestAsync(historyUri, null, ct).ConfigureAwait(false);
            if (manifest.Truncated || !manifest.Text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                return false;
            var stamps = new List<DateTimeOffset>();
            foreach (var line in manifest.Text.Split('\n'))
            {
                var trimmed = line.Trim('\r', '\n');
                if (!trimmed.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var raw = trimmed["#EXT-X-PROGRAM-DATE-TIME:".Length..].Trim();
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
                    stamps.Add(stamp);
            }
            if (stamps.Count == 0)
                return false;
            var min = stamps.Min();
            var max = stamps.Max();
            var tolerance = TimeSpan.FromMinutes(5);
            if (min > start.Add(tolerance) || max < end.Subtract(tolerance))
                return false;
            evidence.HistoricalPlaylistConfirmed = true;
            evidence.VerifiedWindowSeconds = (long)Math.Max(0, (max - min).TotalSeconds);
            evidence.AddFeature("historical-playlist-confirmed");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TimeShiftProbeResult ProbeDash(string text, TimeShiftEvidence evidence, DvrHints hints)
    {
        evidence.AddFeature("mpd-dynamic");
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxManifestBytes
            });
            doc = XDocument.Load(reader);
        }
        catch
        {
            evidence.AddFeature("parse-failed");
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                urlHintOnly: hints.HasDvr || hints.HasTime, TimeShiftFailureKind.Parse);
        }

        var root = doc.Root;
        if (root is null || !root.Name.LocalName.Equals("MPD", StringComparison.OrdinalIgnoreCase))
        {
            evidence.AddFeature("parse-failed");
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                urlHintOnly: hints.HasDvr || hints.HasTime, TimeShiftFailureKind.Parse);
        }

        var type = root.Attribute("type")?.Value ?? string.Empty;
        if (type.Equals("static", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Features.Remove("mpd-dynamic");
            evidence.AddFeature("mpd-static");
            return Finish(evidence, TimeShiftStatus.Vod);
        }
        if (!type.Equals("dynamic", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Features.Remove("mpd-dynamic");
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown);
        }

        var depthRaw = root.Attribute("timeShiftBufferDepth")?.Value;
        if (string.IsNullOrWhiteSpace(depthRaw))
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown);

        TimeSpan depth;
        try
        {
            depth = XmlConvert.ToTimeSpan(depthRaw);
        }
        catch
        {
            return Finish(evidence, hints.HasDvr || hints.HasTime ? TimeShiftStatus.Possible : TimeShiftStatus.Unknown,
                failure: TimeShiftFailureKind.Parse);
        }
        evidence.DeclaredWindowSeconds = (long)Math.Max(0, depth.TotalSeconds);
        evidence.AddFeature("mpd-timeShiftBufferDepth");
        if (depth <= TimeSpan.Zero)
        {
            evidence.AddFeature("negative-declaration");
            return Finish(evidence, TimeShiftStatus.No);
        }

        var elements = doc.Descendants().Select(e => e.Name.LocalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasTemplate = elements.Contains("SegmentTemplate");
        var hasTimeline = elements.Contains("SegmentTimeline");
        var hasList = elements.Contains("SegmentList");
        var hasBase = elements.Contains("SegmentBase");
        var templateHasDuration = doc.Descendants()
            .Any(e => e.Name.LocalName.Equals("SegmentTemplate", StringComparison.OrdinalIgnoreCase)
                      && e.Attribute("duration") is not null);
        var covered = (hasTemplate && (hasTimeline || templateHasDuration)) || hasList;
        if (covered)
        {
            evidence.AddFeature("mpd-segments-present");
            evidence.AddFeature("mpd-segment-addressing-supported");
            return Finish(evidence, TimeShiftStatus.Limited);
        }
        evidence.AddFeature(hasBase ? "mpd-segment-addressing-unsupported" : "mpd-segments-present");
        // v0.4 §9.3：dynamic + timeShiftBufferDepth 本身即为 Possible，与 URL 提示无关。
        return Finish(evidence, TimeShiftStatus.Possible);
    }
}
