using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public enum TimeShiftFailureKind
{
    None,
    Timeout,
    Http5xx,
    Http429,
    Network,
    Parse,
    Blocked
}

public sealed class TimeShiftProbeResult
{
    public TimeShiftStatus Status { get; set; } = TimeShiftStatus.Unknown;
    public TimeShiftEvidence Evidence { get; set; } = new();
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public TimeShiftFailureKind FailureKind { get; set; }
    /// <summary>只有 URL 特征、manifest 未能解析时为真，用于 1 小时短 TTL。</summary>
    public bool UrlHintOnly { get; set; }

    public static TimeShiftProbeResult FromEvidence(TimeShiftEvidence evidence, TimeShiftStatus status)
    {
        evidence.Finish();
        return new TimeShiftProbeResult { Status = status, Evidence = evidence };
    }
}

public sealed class TimeShiftCacheEntry
{
    public string Key { get; set; } = string.Empty;
    public int SchemaVersion { get; set; }
    public int RulesetVersion { get; set; }
    public TimeShiftProbeResult Result { get; set; } = new();
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

public sealed class TimeShiftCacheFile
{
    public int SchemaVersion { get; set; }
    public int RulesetVersion { get; set; }
    public Dictionary<string, TimeShiftCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// timeshift.json：与 checks.json 分离的时移能力缓存。包含 URL 级 SingleFlight、独立并发信号量、
/// 原子替换写盘、损坏丢弃与分级 TTL。
/// </summary>
public sealed class TimeShiftCache
{
    public const string FileName = "timeshift.json";
    public const int SchemaVersion = 1;
    public const int RulesetVersion = 4;
    public const int MaxConcurrency = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _file;
    private readonly object _gate = new();
    private readonly Dictionary<string, TimeShiftCacheEntry> _entries;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<string, Lazy<Task<TimeShiftProbeResult>>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public TimeShiftCache(string? file = null, int maxConcurrency = MaxConcurrency)
    {
        _file = string.IsNullOrWhiteSpace(file) ? CacheStore.PathFor(FileName) : file;
        _slots = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 32), Math.Clamp(maxConcurrency, 1, 32));
        _entries = LoadEntries();
    }

    private Dictionary<string, TimeShiftCacheEntry> LoadEntries()
    {
        try
        {
            if (!File.Exists(_file))
                return new Dictionary<string, TimeShiftCacheEntry>(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(_file, Encoding.UTF8);
            var file = JsonSerializer.Deserialize<TimeShiftCacheFile>(json, JsonOptions);
            if (file is null || file.SchemaVersion != SchemaVersion || file.RulesetVersion != RulesetVersion)
            {
                AppLog.Warn("[TimeShiftCache] 版本不匹配或内容为空，丢弃缓存");
                return new Dictionary<string, TimeShiftCacheEntry>(StringComparer.OrdinalIgnoreCase);
            }
            return file.Entries ?? new Dictionary<string, TimeShiftCacheEntry>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[TimeShiftCache] 缓存损坏，已丢弃：{ex.Message}");
            return new Dictionary<string, TimeShiftCacheEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string BuildKey(Uri uri, IReadOnlyDictionary<string, string>? headers)
    {
        // Uri.AbsoluteUri 会规范化 scheme/host 大小写，但不会排序、删除或重新编码查询串。
        var normalized = uri.AbsoluteUri;
        var auth = new StringBuilder();
        foreach (var name in new[] { "User-Agent", "Referer", "Authorization" })
        {
            if (headers is not null && headers.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value))
                auth.Append(name).Append('=').Append(value).Append('\n');
        }
        var bytes = Encoding.UTF8.GetBytes("v4\n" + normalized + "\n" + auth);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    public TimeShiftProbeResult? TryGet(string key, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry) || entry.ExpiresAtUtc <= current)
                return null;
            return entry.Result;
        }
    }

    public void Put(string key, TimeShiftProbeResult result, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var entry = new TimeShiftCacheEntry
        {
            Key = key,
            SchemaVersion = SchemaVersion,
            RulesetVersion = RulesetVersion,
            Result = result,
            ExpiresAtUtc = current.Add(TtlFor(result))
        };
        lock (_gate)
        {
            _entries[key] = entry;
            SaveFileLocked();
        }
    }

    public void Invalidate(string key)
    {
        lock (_gate)
        {
            if (_entries.Remove(key))
                SaveFileLocked();
        }
    }

    public async Task<TimeShiftProbeResult> GetOrProbeAsync(
        string key,
        Func<CancellationToken, Task<TimeShiftProbeResult>> factory,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (force)
            Invalidate(key);
        else if (TryGet(key) is { } cached)
            return cached;

        var lazy = _inFlight.GetOrAdd(key, _ => new Lazy<Task<TimeShiftProbeResult>>(
            async () =>
            {
                await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var result = await factory(cancellationToken).ConfigureAwait(false);
                    Put(key, result);
                    return result;
                }
                finally
                {
                    _slots.Release();
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    internal static TimeSpan TtlFor(TimeShiftProbeResult result)
    {
        if (result.FailureKind != TimeShiftFailureKind.None)
        {
            return result.FailureKind is TimeShiftFailureKind.Http429 or TimeShiftFailureKind.Timeout
                ? TimeSpan.FromMinutes(5)
                : TimeSpan.FromMinutes(15);
        }
        if (result.Evidence.HistoricalPlaylistConfirmed)
            return TimeSpan.FromHours(24);
        if (result.UrlHintOnly)
            return TimeSpan.FromHours(1);
        if (result.Status == TimeShiftStatus.Possible)
            return TimeSpan.FromHours(12);
        return TimeSpan.FromHours(6);
    }

    private void SaveFileLocked()
    {
        try
        {
            var payload = new TimeShiftCacheFile
            {
                SchemaVersion = SchemaVersion,
                RulesetVersion = RulesetVersion,
                Entries = _entries
            };
            var directory = Path.GetDirectoryName(_file);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                    JsonSerializer.Serialize(stream, payload, JsonOptions);
                File.Move(tmp, _file, overwrite: true);
            }
            catch
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
                throw;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[TimeShiftCache] 写盘失败，本次结果仅保留在内存：{ex.Message}");
        }
    }
}
