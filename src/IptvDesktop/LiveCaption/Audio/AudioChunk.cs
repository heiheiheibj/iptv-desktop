namespace IptvDesktop.LiveCaption.Audio;

/// <summary>16 kHz mono float32 audio with a monotonic capture timestamp.</summary>
public sealed class AudioChunk
{
    public AudioChunk(float[] samples, int sampleRate, int channels, long timestamp, int sampleCount)
    {
        Samples = samples;
        SampleRate = sampleRate;
        Channels = channels;
        Timestamp = timestamp;
        SampleCount = sampleCount;
    }

    public float[] Samples { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public long Timestamp { get; }
    public int SampleCount { get; }
    public double DurationSeconds => SampleCount / (double)SampleRate;
}
