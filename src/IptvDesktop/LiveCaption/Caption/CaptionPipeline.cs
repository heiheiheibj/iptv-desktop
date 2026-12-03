using System.Diagnostics;
using IptvDesktop.LiveCaption.Recognition;
using IptvDesktop.LiveCaption.Translation;

namespace IptvDesktop.LiveCaption.Caption;

/// <summary>Joins ASR output, translation and subtitle display under one generation token.</summary>
public sealed class CaptionPipeline
{
    private readonly IWhisperService _whisper;
    private readonly TranslationService _translation;
    private readonly SubtitleManager _subtitles;
    private readonly CaptionDeduplicator _deduplicator = new();
    private readonly CaptionSentenceBuffer _buffer;
    private long _generation;
    private bool _paused;

    public CaptionPipeline(
        IWhisperService whisper,
        TranslationService translation,
        SubtitleManager subtitles,
        int maxWaitMilliseconds = 1500,
        int maxCharacters = 300)
    {
        _whisper = whisper;
        _translation = translation;
        _subtitles = subtitles;
        _buffer = new CaptionSentenceBuffer(maxWaitMilliseconds, maxCharacters);
        GenerationId = Interlocked.Increment(ref _generation);
        _subtitles.SetGeneration(GenerationId);
    }

    public long GenerationId { get; private set; }
    public bool IsPaused => _paused;
    public event Action<string>? Error;
    public event Action<CaptionSegment>? SegmentSubmitted;

    public long NextGeneration()
    {
        GenerationId = Interlocked.Increment(ref _generation);
        _deduplicator.Reset();
        _buffer.Reset();
        _translation.SetGeneration(GenerationId);
        _subtitles.SetGeneration(GenerationId);
        return GenerationId;
    }

    public void SetPaused(bool paused) => _paused = paused;

    public async Task ProcessWindowAsync(float[] window, string? language, CancellationToken cancellationToken)
    {
        if (_paused) return;
        var result = await _whisper.RecognizeAsync(window, language, cancellationToken);
        if (_paused || string.IsNullOrWhiteSpace(result.Text)) return;
        string delta = _deduplicator.Append(result.Text);
        var segment = _buffer.Append(delta, result, GenerationId, Stopwatch.GetTimestamp());
        if (segment == null) return;

        SegmentSubmitted?.Invoke(segment);
        if (IsChinese(segment.SourceLanguage))
        {
            segment.TranslatedText = segment.SourceText;
            _subtitles.Enqueue(segment);
            return;
        }

        long generation = GenerationId;
        _ = Task.Run(async () =>
        {
            try
            {
                var translated = await _translation.EnqueueAsync(segment.SourceText, segment.SourceLanguage, generation);
                if (generation != GenerationId || translated.Expired || !string.IsNullOrEmpty(translated.Error)) return;
                segment.TranslatedText = translated.Text;
                _subtitles.Enqueue(segment);
            }
            catch (Exception ex)
            {
                Error?.Invoke(ex.Message);
            }
        }, cancellationToken);
    }

    private static bool IsChinese(string language) =>
        language.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
        language.Contains("中文", StringComparison.Ordinal) ||
        language.Contains("chinese", StringComparison.OrdinalIgnoreCase);
}
