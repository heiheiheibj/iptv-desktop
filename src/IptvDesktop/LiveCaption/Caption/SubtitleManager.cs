using System.Diagnostics;

namespace IptvDesktop.LiveCaption.Caption;

/// <summary>
/// 字幕显示管理：入队立即显示（可选延迟），显示 displayMilliseconds 后通知 UI 清空。
/// 切台/关闭时 SetGeneration 使旧代次全部失效。
/// </summary>
public sealed class SubtitleManager : IDisposable
{
    private readonly object _gate = new();
    private readonly List<Pending> _pending = new();
    private readonly int _displayMilliseconds;
    private readonly System.Threading.Timer _pumpTimer;
    private int _delayMilliseconds;
    private bool _disposed;

    public SubtitleManager(int displayMilliseconds = 5000, int delayMilliseconds = 0)
    {
        _displayMilliseconds = Math.Max(500, displayMilliseconds);
        _delayMilliseconds = delayMilliseconds;
        _pumpTimer = new System.Threading.Timer(_ => { try { Pump(); } catch { } }, null, 100, 100);
    }

    public long GenerationId { get; private set; }
    public event Action<CaptionSegment>? SubtitleReady;
    public event Action<CaptionSegment>? SubtitleExpired;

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
        long delay = Math.Max(0, _delayMilliseconds);
        var item = new Pending(
            segment,
            now + (long)(delay / 1000.0 * Stopwatch.Frequency),
            now + (long)((delay + _displayMilliseconds) / 1000.0 * Stopwatch.Frequency));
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
        CaptionSegment? expired = null;
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var item = _pending[i];
                if (item.ShowAtTicks <= now && !item.Shown)
                {
                    item.Shown = true;
                    ready = item.Segment;
                }
                if (item.HideAtTicks <= now)
                {
                    expired = item.Segment;
                    _pending.RemoveAt(i);
                }
            }
        }
        if (ready != null) SubtitleReady?.Invoke(ready);
        if (expired != null) SubtitleExpired?.Invoke(expired);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pumpTimer.Dispose();
        lock (_gate) _pending.Clear();
    }

    private sealed class Pending
    {
        public Pending(CaptionSegment segment, long showAtTicks, long hideAtTicks)
        {
            Segment = segment;
            ShowAtTicks = showAtTicks;
            HideAtTicks = hideAtTicks;
        }
        public CaptionSegment Segment { get; }
        public long ShowAtTicks { get; }
        public long HideAtTicks { get; }
        public bool Shown { get; set; }
    }
}
