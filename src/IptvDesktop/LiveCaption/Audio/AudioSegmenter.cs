using System.Diagnostics;

namespace IptvDesktop.LiveCaption.Audio;

/// <summary>Produces overlapping rolling windows from a 16 kHz mono stream at a fixed step.</summary>
public sealed class AudioSegmenter
{
    private readonly AudioRingBuffer _buffer;
    private readonly int _windowSamples;
    private readonly int _stepSamples;
    private readonly double _ticksPerSample;
    private int _sinceLastWindow;

    public AudioSegmenter(int windowSeconds = 6, int stepSeconds = 2, int capacitySeconds = 30)
    {
        _windowSamples = Math.Max(1, windowSeconds) * 16000;
        _stepSamples = Math.Max(1, stepSeconds) * 16000;
        _buffer = new AudioRingBuffer(Math.Max(capacitySeconds, windowSeconds + 1), 16000);
        _ticksPerSample = Stopwatch.Frequency / 16000.0;
    }

    public bool TryTakeWindow(float[] chunk, long timestamp, out float[] window, out long windowStartTimestamp)
    {
        window = Array.Empty<float>();
        windowStartTimestamp = 0;
        _buffer.Write(chunk, timestamp);
        _sinceLastWindow += chunk.Length;
        if (_sinceLastWindow < _stepSamples) return false;
        _sinceLastWindow -= _stepSamples;

        var (all, firstTimestamp) = _buffer.ReadAll();
        if (all.Length < _windowSamples) return false;
        window = all[^_windowSamples..];
        int skippedSamples = all.Length - _windowSamples;
        windowStartTimestamp = firstTimestamp + (long)(skippedSamples * _ticksPerSample);
        return true;
    }

    public void Reset()
    {
        _buffer.Clear();
        _sinceLastWindow = 0;
    }
}
