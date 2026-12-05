using IptvDesktop.Config;

namespace IptvDesktop.Audio;

public sealed record SpeechChunk(
    float[] Samples,
    long GenerationId,
    int DurationMs,
    bool IsPartial = false,
    long UtteranceSeq = 0);

/// <summary>
/// Segments 16kHz mono Float32 PCM into speech chunks using 20ms frame RMS energy detection.
/// Supports both classic sentence-boundary splitting and low-latency streaming partial chunks.
/// </summary>
public sealed class SpeechChunker
{
    public const int SampleRate = 16000;
    public const int FrameSamples = SampleRate * 20 / 1000; // 20ms = 320 samples
    private const int PreRollFrames = 5; // 100ms pre-roll before speech onset
    private const int StandaloneShortUtteranceMinMs = 350;
    private const int StandaloneLongSilenceMs = 2000;
    private const int MinSpeechBeforePartialMs = 700;

    private readonly SubtitleOptions.SpeechOptions _options;
    private readonly List<float> _frameRemainder = new(FrameSamples);
    private readonly Queue<float[]> _preRoll = new(PreRollFrames + 1);
    private readonly List<float> _chunkSamples = new(SampleRate * 9);

    private bool _inSpeech;
    private int _speechSamples;
    private int _trailingSilenceSamples;
    private int _samplesSincePartial;
    private long _utteranceSeq = 1;
    private float _noiseFloorRms;

    public SpeechChunker(SubtitleOptions.SpeechOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _noiseFloorRms = options.RmsSpeechThreshold * 0.5f;
    }

    public void Reset()
    {
        _frameRemainder.Clear();
        _preRoll.Clear();
        _chunkSamples.Clear();
        _inSpeech = false;
        _speechSamples = 0;
        _trailingSilenceSamples = 0;
        _samplesSincePartial = 0;
        _utteranceSeq++;
        _noiseFloorRms = _options.RmsSpeechThreshold * 0.5f;
    }

    public List<SpeechChunk> PushSamples(ReadOnlySpan<float> mono16k, long generationId)
    {
        var emitted = new List<SpeechChunk>();
        if (mono16k.IsEmpty)
            return emitted;

        int pos = 0;
        if (_frameRemainder.Count > 0)
        {
            int needed = FrameSamples - _frameRemainder.Count;
            int take = Math.Min(needed, mono16k.Length);
            for (int i = 0; i < take; i++)
                _frameRemainder.Add(mono16k[i]);
            pos += take;

            if (_frameRemainder.Count == FrameSamples)
            {
                var frame = _frameRemainder.ToArray();
                _frameRemainder.Clear();
                ProcessFrame(frame, generationId, emitted);
            }
        }

        while (pos + FrameSamples <= mono16k.Length)
        {
            ProcessFrame(mono16k.Slice(pos, FrameSamples), generationId, emitted);
            pos += FrameSamples;
        }

        if (pos < mono16k.Length)
        {
            for (int i = pos; i < mono16k.Length; i++)
                _frameRemainder.Add(mono16k[i]);
        }

        return emitted;
    }

    private void ProcessFrame(ReadOnlySpan<float> frame, long generationId, List<SpeechChunk> emitted)
    {
        float rms = ComputeRms(frame);
        float effectiveThreshold = Math.Clamp(
            Math.Max(_options.RmsSpeechThreshold, _noiseFloorRms * 2.1f),
            _options.RmsSpeechThreshold,
            Math.Max(_options.RmsSpeechThreshold, 0.055f));
        bool isVoice = rms >= effectiveThreshold;

        // 仅用低能量帧缓慢追踪节目背景底噪（防止带背景音的节目一直踩不到静音切分）
        if (!isVoice || rms < _options.RmsSpeechThreshold * 2.0f)
        {
            float clampedSample = Math.Min(rms, 0.04f);
            _noiseFloorRms = _noiseFloorRms * 0.96f + clampedSample * 0.04f;
        }

        if (!_inSpeech)
        {
            if (!isVoice)
            {
                if (_preRoll.Count >= PreRollFrames)
                    _preRoll.Dequeue();
                _preRoll.Enqueue(frame.ToArray());
                return;
            }

            _inSpeech = true;
            _speechSamples = 0;
            _trailingSilenceSamples = 0;
            _samplesSincePartial = 0;
            while (_preRoll.Count > 0)
            {
                var pre = _preRoll.Dequeue();
                _chunkSamples.AddRange(pre);
            }
        }

        for (int i = 0; i < frame.Length; i++)
            _chunkSamples.Add(frame[i]);
        _samplesSincePartial += frame.Length;

        if (isVoice)
        {
            _speechSamples += frame.Length;
            _trailingSilenceSamples = 0;
        }
        else
        {
            _trailingSilenceSamples += frame.Length;
        }

        int minSpeechSamples = _options.MinSpeechMs * SampleRate / 1000;
        int silenceSplitSamples = _options.SilenceSplitMs * SampleRate / 1000;
        int maxChunkSamples = _options.MaxChunkMs * SampleRate / 1000;
        int overlapSamples = _options.OverlapMs * SampleRate / 1000;
        int shortMinSamples = StandaloneShortUtteranceMinMs * SampleRate / 1000;
        int longSilenceSamples = StandaloneLongSilenceMs * SampleRate / 1000;

        if (_chunkSamples.Count >= maxChunkSamples)
        {
            var chunkData = _chunkSamples.ToArray();
            emitted.Add(new SpeechChunk(chunkData, generationId, chunkData.Length * 1000 / SampleRate, IsPartial: false, UtteranceSeq: _utteranceSeq));
            _utteranceSeq++;

            _chunkSamples.Clear();
            _samplesSincePartial = 0;
            int keepOverlap = Math.Min(overlapSamples, chunkData.Length);
            if (keepOverlap > 0)
            {
                _chunkSamples.AddRange(chunkData.AsSpan(chunkData.Length - keepOverlap, keepOverlap).ToArray());
                _inSpeech = true;
                _speechSamples = keepOverlap;
                _trailingSilenceSamples = 0;
            }
            else
            {
                _inSpeech = false;
                _speechSamples = 0;
                _trailingSilenceSamples = 0;
            }
            return;
        }

        if (_speechSamples >= minSpeechSamples && _trailingSilenceSamples >= silenceSplitSamples)
        {
            var chunkData = _chunkSamples.ToArray();
            emitted.Add(new SpeechChunk(chunkData, generationId, chunkData.Length * 1000 / SampleRate, IsPartial: false, UtteranceSeq: _utteranceSeq));
            _utteranceSeq++;
            ResetKeepingRemainder();
            return;
        }

        if (_trailingSilenceSamples >= longSilenceSamples)
        {
            if (_speechSamples >= shortMinSamples)
            {
                var chunkData = _chunkSamples.ToArray();
                emitted.Add(new SpeechChunk(chunkData, generationId, chunkData.Length * 1000 / SampleRate, IsPartial: false, UtteranceSeq: _utteranceSeq));
                _utteranceSeq++;
            }
            ResetKeepingRemainder();
            return;
        }

        if (_options.StreamingPreview)
        {
            int minPartialSpeech = MinSpeechBeforePartialMs * SampleRate / 1000;
            int partialInterval = Math.Clamp(_options.StreamingIntervalMs, 600, 3000) * SampleRate / 1000;
            if (_speechSamples >= minPartialSpeech && _samplesSincePartial >= partialInterval)
            {
                _samplesSincePartial = 0;
                var partialData = _chunkSamples.ToArray();
                emitted.Add(new SpeechChunk(partialData, generationId, partialData.Length * 1000 / SampleRate, IsPartial: true, UtteranceSeq: _utteranceSeq));
            }
        }
    }

    private void ResetKeepingRemainder()
    {
        _preRoll.Clear();
        _chunkSamples.Clear();
        _inSpeech = false;
        _speechSamples = 0;
        _trailingSilenceSamples = 0;
        _samplesSincePartial = 0;
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return 0f;
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }
        return (float)Math.Sqrt(sumSq / samples.Length);
    }
}
