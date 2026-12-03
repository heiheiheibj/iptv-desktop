using System.Text;
using IptvDesktop.LiveCaption.Recognition;

namespace IptvDesktop.LiveCaption.Caption;

/// <summary>Merges short recognition deltas within bounded wait/length limits.</summary>
public sealed class CaptionSentenceBuffer
{
    private readonly int _maxWaitMilliseconds;
    private readonly int _maxCharacters;
    private readonly StringBuilder _text = new();
    private long _startTimestamp;
    private long _endTimestamp;
    private long _firstAppendTicks;

    public CaptionSentenceBuffer(int maxWaitMilliseconds = 1500, int maxCharacters = 300)
    {
        _maxWaitMilliseconds = maxWaitMilliseconds;
        _maxCharacters = Math.Max(1, maxCharacters);
    }

    public CaptionSegment? Append(string delta, RecognitionResult result, long generationId, long nowTicks)
    {
        if (string.IsNullOrWhiteSpace(delta)) return null;
        if (_text.Length == 0) _firstAppendTicks = nowTicks;
        if (_text.Length > 0) _text.Append(' ');
        _text.Append(delta.Trim());
        if (_text.Length == 0) _startTimestamp = result.StartTimestamp;
        _endTimestamp = result.EndTimestamp;

        bool expired = (nowTicks - _firstAppendTicks) / TimeSpan.TicksPerMillisecond >= _maxWaitMilliseconds;
        bool tooLong = _text.Length >= _maxCharacters;
        bool looksComplete = IsLikelyComplete(_text[^1]);
        if (!expired && !tooLong && !looksComplete) return null;

        var segment = new CaptionSegment
        {
            GenerationId = generationId,
            StartTimestamp = _startTimestamp,
            EndTimestamp = _endTimestamp,
            SourceLanguage = result.Language,
            SourceText = _text.ToString().Trim(),
            IsFinal = true,
        };
        _text.Clear();
        _firstAppendTicks = 0;
        return segment;
    }

    public void Reset()
    {
        _text.Clear();
        _firstAppendTicks = 0;
    }

    private static bool IsLikelyComplete(char c) => c is '。' or '！' or '？' or '.' or '!' or '?';
}
