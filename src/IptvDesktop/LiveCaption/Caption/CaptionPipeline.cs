using System.Diagnostics;
using IptvDesktop.LiveCaption.Infrastructure;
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
        if (string.IsNullOrWhiteSpace(result.Text))
        {
            CaptionLog.Info($"识别窗口无文字（lang={result.Language}）");
            return;
        }
        if (_paused) return;
        string delta = _deduplicator.Append(result.Text);
        if (string.IsNullOrWhiteSpace(delta)) return;
        var segment = _buffer.Append(delta, result, GenerationId, Stopwatch.GetTimestamp());
        if (segment == null) return;

        CaptionLog.Info($"识别字幕片段 [{result.Language}] {segment.SourceText}");
        SegmentSubmitted?.Invoke(segment);
        if (IsChinese(segment.SourceLanguage))
        {
            segment.TranslatedText = segment.SourceText;
            _subtitles.Enqueue(segment);
            return;
        }

        // 先立刻显示识别出的原文（英文），不等 Ollama 翻译，避免十几秒空白。
        segment.TranslatedText = segment.SourceText;
        _subtitles.Enqueue(segment);

        long generation = GenerationId;
        _ = Task.Run(async () =>
        {
            try
            {
                var translated = await _translation.EnqueueAsync(segment.SourceText, segment.SourceLanguage, generation);
                if (generation != GenerationId || translated.Expired || !string.IsNullOrEmpty(translated.Error))
                {
                    CaptionLog.Warn($"翻译被丢弃：gen={generation}/{GenerationId} expired={translated.Expired} error={translated.Error}");
                    return;
                }
                CaptionLog.Info($"翻译完成：{translated.Text}");
                // 原地更新字幕文本并重发显示事件（same segment → SubtitleManager 立即刷新）。
                segment.TranslatedText = translated.Text;
                _subtitles.Enqueue(segment);
            }
            catch (Exception ex)
            {
                CaptionLog.Error($"翻译异常：{ex}");
                Error?.Invoke(ex.Message);
            }
        }, CancellationToken.None); // 不用窗口取消令牌：关闭字幕由 generation 失效即可
    }

    private static bool IsChinese(string language) =>
        language.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
        language.Contains("中文", StringComparison.Ordinal) ||
        language.Contains("chinese", StringComparison.OrdinalIgnoreCase);
}
