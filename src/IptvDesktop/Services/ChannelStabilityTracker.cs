using System.Collections.Concurrent;

namespace IptvDesktop.Services;

/// <summary>
/// 记录会话期各播放地址的实时稳定性（起播成功、卡顿、断流），
/// 让自动切源与排序优先避开近期频繁卡顿/失败的源；惩罚分随时间自然衰减。
/// </summary>
public sealed class ChannelStabilityTracker
{
    private const int MaxPenalty = 12;
    private static readonly TimeSpan DecayStep = TimeSpan.FromMinutes(3);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Entry(int RawPenalty, DateTime UpdatedUtc);

    public void RecordSuccess(string? url, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        var now = utcNow ?? DateTime.UtcNow;
        var key = url.Trim();
        _entries.AddOrUpdate(
            key,
            _ => new Entry(0, now),
            (_, existing) =>
            {
                var current = ComputeEffectivePenalty(existing, now);
                return new Entry(Math.Max(0, current - 2), now);
            });
    }

    public void RecordStall(string? url, DateTime? utcNow = null) =>
        AddPenalty(url, delta: 1, utcNow);

    public void RecordFailure(string? url, DateTime? utcNow = null) =>
        AddPenalty(url, delta: 3, utcNow);

    public int GetPenalty(string? url, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return 0;

        if (!_entries.TryGetValue(url.Trim(), out var entry))
            return 0;

        return ComputeEffectivePenalty(entry, utcNow ?? DateTime.UtcNow);
    }

    public void Clear() => _entries.Clear();

    private void AddPenalty(string? url, int delta, DateTime? utcNow)
    {
        if (string.IsNullOrWhiteSpace(url) || delta <= 0)
            return;

        var now = utcNow ?? DateTime.UtcNow;
        var key = url.Trim();
        _entries.AddOrUpdate(
            key,
            _ => new Entry(Math.Min(MaxPenalty, delta), now),
            (_, existing) =>
            {
                var current = ComputeEffectivePenalty(existing, now);
                return new Entry(Math.Min(MaxPenalty, current + delta), now);
            });
    }

    private static int ComputeEffectivePenalty(Entry entry, DateTime now)
    {
        if (entry.RawPenalty <= 0)
            return 0;
        var elapsed = now - entry.UpdatedUtc;
        if (elapsed <= TimeSpan.Zero)
            return entry.RawPenalty;

        var decay = (int)(elapsed.Ticks / DecayStep.Ticks);
        return Math.Max(0, entry.RawPenalty - decay);
    }
}
