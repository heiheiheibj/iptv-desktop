using System.Diagnostics;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Controllers;

/// <summary>同一次播放最多尝试三条不同线路。起播、卡顿与故障只计入对应线路。</summary>
internal sealed class PlaybackFailoverCoordinator(CheckController checks)
{
    private const int MaxAttempts = 3;
    private readonly HashSet<string> _tried = new(StringComparer.OrdinalIgnoreCase);
    private readonly ChannelStabilityTracker _stability = new();
    private Stopwatch? _connecting;
    private int? _switchingGeneration;
    private int _failureCount;
    private int _generation;

    public Channel? Current { get; private set; }
    public bool HasFault { get; private set; }
    public bool Active { get; private set; }

    public void Begin(Channel channel, bool isFailover)
    {
        if (!isFailover)
        {
            _generation++;
            _tried.Clear();
        }
        _tried.Add(channel.LineKey);
        Current = channel;
        _connecting = Stopwatch.StartNew();
        HasFault = false;
        Active = true;
    }

    public void Stop()
    {
        _generation++;
        Current = null;
        _connecting = null;
        HasFault = Active = false;
    }

    public int Penalty(Channel channel) => _stability.GetPenalty(channel.LineKey);

    public void Started(Channel channel)
    {
        if (!ReferenceEquals(channel, Current))
            return;
        _stability.RecordSuccess(channel.LineKey);
        checks.RecordPlaybackOutcome(channel, CheckStatus.Online, _connecting?.ElapsedMilliseconds);
        _connecting = null;
        HasFault = false;
    }

    public void Observe(PlaybackStatusInfo info)
    {
        HasFault = info.IsFault;
        Active = info.State != PlaybackHealthState.Idle;
        if (info.State == PlaybackHealthState.Stalled && Current is { } stalled)
            _stability.RecordStall(stalled.LineKey);
    }

    public void Failed(string message)
    {
        _failureCount++;
        HasFault = true;
        _connecting = null;
        if (Current is not { } channel)
            return;
        _stability.RecordFailure(channel.LineKey);
        checks.RecordPlaybackOutcome(channel, CheckStatus.NetworkError, error: message);
    }

    public async Task TrySwitchAsync(IReadOnlyList<Channel>? channels, Func<bool> blocked, Func<Channel, Task<bool>> play)
    {
        if (_switchingGeneration == _generation || Current is not { } original || channels is not { Count: > 0 })
            return;
        var generation = _generation;
        _switchingGeneration = generation;
        try
        {
            while (generation == _generation && _tried.Count < MaxAttempts && !blocked())
            {
                var next = CatalogService.FindAlternateSource(channels, original, _tried, checks.TryGetResult,
                    stabilityChannelPenaltyProvider: Penalty);
                if (next is null || !_tried.Add(next.LineKey))
                    return;
                // VLC 可能在 PlayAsync 返回前已经报错，此时嵌套切换会被上面的重入保护拦下。
                var failures = _failureCount;
                if (await play(next) && failures == _failureCount)
                    return;
            }
        }
        finally
        {
            if (_switchingGeneration == generation)
                _switchingGeneration = null;
        }
    }
}
