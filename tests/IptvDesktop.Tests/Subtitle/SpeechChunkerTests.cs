using IptvDesktop.Audio;
using IptvDesktop.Config;

namespace IptvDesktop.Tests.Subtitle;

public class SpeechChunkerTests
{
    private static float[] MakeTone(int ms, float amplitude)
    {
        int count = SpeechChunker.SampleRate * ms / 1000;
        var buf = new float[count];
        for (int i = 0; i < count; i++)
            buf[i] = amplitude * MathF.Sin(2f * MathF.PI * 300f * i / SpeechChunker.SampleRate);
        return buf;
    }

    private static float[] MakeSilence(int ms) => new float[SpeechChunker.SampleRate * ms / 1000];

    [Fact]
    public void PushSamples_DropsPureSilence()
    {
        var chunker = new SpeechChunker(new SubtitleOptions.SpeechOptions());
        var chunks = chunker.PushSamples(MakeSilence(4000), generationId: 1);
        Assert.Empty(chunks);
    }

    [Fact]
    public void PushSamples_StitchesShortPauseUnder1800ms_ThenSplitsAfter500msSilence()
    {
        var chunker = new SpeechChunker(new SubtitleOptions.SpeechOptions
        {
            MinSpeechMs = 1800,
            SilenceSplitMs = 500,
            MaxChunkMs = 8000,
            OverlapMs = 300,
            RmsSpeechThreshold = 0.015f
        });

        // 1.0s speech + 600ms silence (< 1.8s total speech -> must NOT split on 500ms pause alone; 600ms < 2000ms long silence)
        Assert.Empty(chunker.PushSamples(MakeTone(1000, 0.2f), 1));
        Assert.Empty(chunker.PushSamples(MakeSilence(600), 1));

        // Add another 1.0s speech (total speech = 2.0s >= 1.8s), then 520ms silence -> must emit!
        Assert.Empty(chunker.PushSamples(MakeTone(1000, 0.2f), 1));
        var emitted = chunker.PushSamples(MakeSilence(520), 1);

        Assert.Single(emitted);
        Assert.Equal(1, emitted[0].GenerationId);
        Assert.InRange(emitted[0].DurationMs, 3000, 3400);
    }

    [Fact]
    public void PushSamples_ContinuousSpeechOver8s_ForcesSplitWith300msOverlap()
    {
        var chunker = new SpeechChunker(new SubtitleOptions.SpeechOptions
        {
            MinSpeechMs = 1800,
            SilenceSplitMs = 500,
            MaxChunkMs = 8000,
            OverlapMs = 300,
            RmsSpeechThreshold = 0.015f
        });

        var first = chunker.PushSamples(MakeTone(8200, 0.2f), 7);
        Assert.Single(first);
        Assert.Equal(7, first[0].GenerationId);
        Assert.InRange(first[0].DurationMs, 7950, 8100);

        // Next 2 seconds of speech + 500ms silence should include the 300ms overlap
        var next = new List<SpeechChunk>();
        next.AddRange(chunker.PushSamples(MakeTone(2000, 0.2f), 7));
        next.AddRange(chunker.PushSamples(MakeSilence(520), 7));
        Assert.Single(next);
        Assert.InRange(next[0].DurationMs, 2600, 3100);
    }

    [Fact]
    public void PushSamples_AdaptsToSteadyBackgroundNoise_AndSplitsWhenSpeakerPauses()
    {
        var chunker = new SpeechChunker(new SubtitleOptions.SpeechOptions
        {
            MinSpeechMs = 1800,
            SilenceSplitMs = 380,
            MaxChunkMs = 6000,
            OverlapMs = 300,
            RmsSpeechThreshold = 0.015f
        });

        // 1.5s of steady 0.022 RMS background noise (above base 0.015, adapts noise floor)
        Assert.Empty(chunker.PushSamples(MakeTone(1500, 0.031f), 2));
        // 2.0s speech at 0.25 amplitude
        Assert.Empty(chunker.PushSamples(MakeTone(2000, 0.25f), 2));
        // 420ms pause returning to 0.022 background noise -> adaptive floor allows split!
        var emitted = chunker.PushSamples(MakeTone(420, 0.031f), 2);
        Assert.Single(emitted);
    }

    [Fact]
    public void PushSamples_StreamingPreview_EmitsPartialBeforeFinalUtterance()
    {
        var chunker = new SpeechChunker(new SubtitleOptions.SpeechOptions
        {
            MinSpeechMs = 950,
            SilenceSplitMs = 260,
            MaxChunkMs = 3800,
            OverlapMs = 250,
            RmsSpeechThreshold = 0.015f,
            StreamingPreview = true,
            StreamingIntervalMs = 800
        });

        var partials = chunker.PushSamples(MakeTone(1600, 0.25f), 5);
        Assert.Contains(partials, c => c.IsPartial);
        Assert.All(partials, c => Assert.True(c.IsPartial));

        var finals = chunker.PushSamples(new float[16000 * 300 / 1000], 5);
        Assert.Single(finals);
        Assert.False(finals[0].IsPartial);
        Assert.Equal(partials[0].UtteranceSeq, finals[0].UtteranceSeq);
    }
}
