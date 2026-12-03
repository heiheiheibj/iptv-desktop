namespace IptvDesktop.LiveCaption.Audio;

/// <summary>Bounded ring buffer for 16 kHz mono float samples. Oldest data is dropped on overflow.</summary>
public sealed class AudioRingBuffer
{
    private readonly object _gate = new();
    private readonly Queue<(float[] Samples, long Timestamp)> _blocks = new();
    private readonly int _capacitySamples;
    private int _bufferedSamples;

    public AudioRingBuffer(int capacitySeconds = 30, int sampleRate = 16000)
    {
        _capacitySamples = Math.Max(1, capacitySeconds) * Math.Max(1, sampleRate);
    }

    public int BufferedSamples { get { lock (_gate) return _bufferedSamples; } }
    public long TotalDroppedSamples { get; private set; }

    public void Write(float[] samples, long timestamp)
    {
        if (samples.Length == 0) return;
        lock (_gate)
        {
            while (_bufferedSamples + samples.Length > _capacitySamples && _blocks.Count > 0)
            {
                var old = _blocks.Dequeue();
                _bufferedSamples -= old.Samples.Length;
                TotalDroppedSamples += old.Samples.Length;
            }
            if (samples.Length > _capacitySamples)
            {
                TotalDroppedSamples += samples.Length - _capacitySamples;
                samples = samples[^_capacitySamples..];
            }
            _blocks.Enqueue((samples, timestamp));
            _bufferedSamples += samples.Length;
        }
    }

    public (float[] Samples, long FirstTimestamp) ReadAll()
    {
        lock (_gate)
        {
            var result = new float[_bufferedSamples];
            int offset = 0;
            long first = 0;
            bool firstSet = false;
            foreach (var block in _blocks)
            {
                if (!firstSet) { first = block.Timestamp; firstSet = true; }
                block.Samples.CopyTo(result, offset);
                offset += block.Samples.Length;
            }
            return (result, first);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _blocks.Clear();
            _bufferedSamples = 0;
        }
    }
}
