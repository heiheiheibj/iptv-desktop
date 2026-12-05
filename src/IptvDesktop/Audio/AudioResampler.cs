using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace IptvDesktop.Audio;

/// <summary>
/// Converts 48kHz stereo Float32 PCM into 16kHz mono Float32 PCM for Whisper.
/// Mixes stereo to mono and uses NAudio's <see cref="WdlResamplingSampleProvider"/>
/// with preserved filter state across chunks to avoid boundary clicks.
/// </summary>
public sealed class AudioResampler
{
    public const int SourceSampleRate = 48000;
    public const int SourceChannels = 2;
    public const int TargetSampleRate = 16000;
    public const int TargetChannels = 1;

    private readonly MonoFeedProvider _feed;
    private WdlResamplingSampleProvider _resampler;
    private float[] _monoScratch = Array.Empty<float>();
    private float[] _outputScratch = Array.Empty<float>();

    public AudioResampler()
    {
        _feed = new MonoFeedProvider(SourceSampleRate);
        _resampler = new WdlResamplingSampleProvider(_feed, TargetSampleRate);
    }

    /// <summary>Resets internal resampler filter state (call on channel switch or stop).</summary>
    public void Reset()
    {
        _feed.Clear();
        _resampler = new WdlResamplingSampleProvider(_feed, TargetSampleRate);
    }

    /// <summary>
    /// Converts interleaved 48kHz stereo Float32 samples into 16kHz mono Float32 samples.
    /// </summary>
    public float[] ProcessStereo48kToMono16k(ReadOnlySpan<float> stereoInterleaved)
    {
        int frameCount = stereoInterleaved.Length / SourceChannels;
        if (frameCount <= 0)
            return Array.Empty<float>();

        if (_monoScratch.Length < frameCount)
            _monoScratch = new float[frameCount];

        for (int i = 0; i < frameCount; i++)
        {
            int idx = i * 2;
            _monoScratch[i] = 0.5f * (stereoInterleaved[idx] + stereoInterleaved[idx + 1]);
        }

        _feed.SetInput(_monoScratch, frameCount);

        int maxOut = (int)Math.Ceiling(frameCount * (double)TargetSampleRate / SourceSampleRate) + 32;
        if (_outputScratch.Length < maxOut)
            _outputScratch = new float[maxOut];

        int totalRead = 0;
        while (totalRead < maxOut)
        {
            int read = _resampler.Read(_outputScratch, totalRead, maxOut - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        if (totalRead == 0)
            return Array.Empty<float>();

        var result = new float[totalRead];
        Array.Copy(_outputScratch, 0, result, 0, totalRead);
        return result;
    }

    private sealed class MonoFeedProvider : ISampleProvider
    {
        private float[] _source = Array.Empty<float>();
        private int _length;
        private int _offset;

        public MonoFeedProvider(int sampleRate)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, TargetChannels);
        }

        public WaveFormat WaveFormat { get; }

        public void SetInput(float[] monoBuffer, int length)
        {
            _source = monoBuffer;
            _length = length;
            _offset = 0;
        }

        public void Clear()
        {
            _source = Array.Empty<float>();
            _length = 0;
            _offset = 0;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int available = _length - _offset;
            if (available <= 0)
                return 0;

            int toCopy = Math.Min(available, count);
            Array.Copy(_source, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
    }
}
