using NAudio.Wave;

namespace IptvDesktop.LiveCaption.Audio;

/// <summary>Converts arbitrary WASAPI capture formats to 16 kHz mono float32 and optionally writes WAV evidence.</summary>
public sealed class AudioPipeline : IDisposable
{
    public const int TargetSampleRate = 16000;
    private readonly object _gate = new();
    private WaveFileWriter? _writer;
    private bool _disposed;

    public event Action<AudioChunk>? AudioReceived;

    public string? LastSourceFormat { get; private set; }
    public long DroppedFrames { get; private set; }

    public void StartWavRecording(string path)
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(TargetSampleRate, 1));
        }
    }

    public void Process(byte[] raw, WaveFormat format, long timestamp)
    {
        if (_disposed || raw.Length == 0) return;
        LastSourceFormat = $"{format.Encoding}/{format.SampleRate}Hz/{format.Channels}ch/{format.BitsPerSample}bit";
        float[] mono = DownmixToMono(raw, format);
        if (mono.Length == 0) { DroppedFrames++; return; }
        float[] converted = AudioResampler.ResampleMono(mono, format.SampleRate, TargetSampleRate);
        var chunk = new AudioChunk(converted, TargetSampleRate, 1, timestamp, converted.Length);
        AudioReceived?.Invoke(chunk);
        lock (_gate)
        {
            if (_writer != null)
            {
                byte[] bytes = new byte[converted.Length * 4];
                Buffer.BlockCopy(converted, 0, bytes, 0, bytes.Length);
                _writer.Write(bytes, 0, bytes.Length);
            }
        }
    }

    private static float[] DownmixToMono(byte[] raw, WaveFormat format)
    {
        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        int frameBytes = bytesPerSample * channels;
        int frames = raw.Length / frameBytes;
        if (frames == 0) return Array.Empty<float>();
        var mono = new float[frames];

        for (int frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            int baseOffset = frame * frameBytes;
            for (int ch = 0; ch < channels; ch++)
            {
                int offset = baseOffset + ch * bytesPerSample;
                sum += ReadSample(raw, offset, format.Encoding, format.BitsPerSample);
            }
            mono[frame] = (float)(sum / channels);
        }
        return mono;
    }

    private static float ReadSample(byte[] raw, int offset, WaveFormatEncoding encoding, int bits)
    {
        if (encoding == WaveFormatEncoding.IeeeFloat && bits == 32)
            return BitConverter.ToSingle(raw, offset);
        if (encoding == WaveFormatEncoding.Pcm)
        {
            return bits switch
            {
                16 => BitConverter.ToInt16(raw, offset) / 32768f,
                24 => Read24(raw, offset) / 8388608f,
                32 => BitConverter.ToInt32(raw, offset) / 2147483648f,
                8 => (raw[offset] - 128) / 128f,
                _ => 0f,
            };
        }
        return 0f;
    }

    private static int Read24(byte[] raw, int offset)
    {
        int value = raw[offset] | (raw[offset + 1] << 8) | (raw[offset + 2] << 16);
        return (value & 0x800000) != 0 ? value | unchecked((int)0xFF000000) : value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
