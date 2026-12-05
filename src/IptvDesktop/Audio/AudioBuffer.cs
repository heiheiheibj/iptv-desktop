namespace IptvDesktop.Audio;

/// <summary>
/// Thread-safe bounded ring buffer of interleaved Float32 PCM samples for the speech branch.
/// Never blocks writers; overwrites oldest unread samples when capacity is exceeded.
/// </summary>
public sealed class AudioBuffer
{
    private readonly float[] _buffer;
    private readonly object _gate = new();
    private int _head;
    private int _tail;
    private int _count;
    private long _droppedSamples;

    public AudioBuffer(int capacitySamples)
    {
        if (capacitySamples <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacitySamples));
        _buffer = new float[capacitySamples];
    }

    public int Capacity => _buffer.Length;

    public int Count
    {
        get
        {
            lock (_gate) return _count;
        }
    }

    public long DroppedSamples
    {
        get
        {
            lock (_gate) return _droppedSamples;
        }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return;

        lock (_gate)
        {
            var cap = _buffer.Length;
            if (samples.Length >= cap)
            {
                _droppedSamples += _count + (samples.Length - cap);
                samples = samples[^cap..];
                samples.CopyTo(_buffer);
                _head = 0;
                _tail = 0;
                _count = cap;
                return;
            }

            var overflow = _count + samples.Length - cap;
            if (overflow > 0)
            {
                _head = (_head + overflow) % cap;
                _count -= overflow;
                _droppedSamples += overflow;
            }

            var firstPart = Math.Min(samples.Length, cap - _tail);
            samples[..firstPart].CopyTo(_buffer.AsSpan(_tail, firstPart));
            var remaining = samples.Length - firstPart;
            if (remaining > 0)
                samples[firstPart..].CopyTo(_buffer.AsSpan(0, remaining));

            _tail = (_tail + samples.Length) % cap;
            _count += samples.Length;
        }
    }

    public int Read(float[] destination, int offset, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (offset < 0 || maxCount < 0 || offset + maxCount > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(maxCount));
        if (maxCount == 0)
            return 0;

        lock (_gate)
        {
            var toRead = Math.Min(maxCount, _count);
            if (toRead == 0)
                return 0;

            var cap = _buffer.Length;
            var firstPart = Math.Min(toRead, cap - _head);
            Array.Copy(_buffer, _head, destination, offset, firstPart);
            var remaining = toRead - firstPart;
            if (remaining > 0)
                Array.Copy(_buffer, 0, destination, offset + firstPart, remaining);

            _head = (_head + toRead) % cap;
            _count -= toRead;
            return toRead;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _head = 0;
            _tail = 0;
            _count = 0;
        }
    }
}
