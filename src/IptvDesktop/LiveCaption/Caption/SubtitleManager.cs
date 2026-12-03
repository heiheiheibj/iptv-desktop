using System.Diagnostics;

namespace IptvDesktop.LiveCaption.Caption;

/// <summary>Holds subtitles until their display time, discarding stale generations.</summary>
public sealed class SubtitleManager
{
    private readonly object _gate = new();
    private readonly List<Pending> _pending = new();
    private readonly int _displayMilliseconds;
    private int _delayMilliseconds;

    public SubtitleManager(int displayMilliseconds = 5000, int delayMilliseconds = 0)
    {
        _displayMilliseconds = displayMilliseconds;
        _delayMilliseconds = delayMilliseconds;
    }

    public long GenerationId { get; private set; }
    public event Action<CaptionSegment>? SubtitleReady;

    public void SetDelayMilliseconds(int delayMilliseconds) => _delayMilliseconds = delayMilliseconds;

    public void SetGeneration(long generation)
    {
        lock (_gate)
        {
            GenerationId = generation;
            _pending.Clear();
        }
    }

    public void Enqueue(CaptionSegment segment)
    {
        if (segment.GenerationId != GenerationId) return;
        long now = Stopwatch.GetTimestamp();
        var item = new Pending(segment, now + (long)((_delayMilliseconds + _displayMilliseconds) / 1000.0 * Stopwatch.Frequency));
        lock (_gate)
        {
            if (segment.GenerationId != GenerationId) return;
            _pending.Add(item);
        }
        Pump();
    }

    public void Pump()
    {
        CaptionSegment? ready = null;
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            int index = _pending.FindIndex(p => p.DisplayAtTicks <= now);
            if (index >= 0)
            {
                ready = _pending[index].Segment;
                _pending.RemoveAt(index);
            }
        }
        if (ready != null) SubtitleReady?.Invoke(ready);
    }

    private sealed record Pending(CaptionSegment Segment, long DisplayAtTicks);
}
