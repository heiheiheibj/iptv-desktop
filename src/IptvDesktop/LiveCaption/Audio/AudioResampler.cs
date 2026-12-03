namespace IptvDesktop.LiveCaption.Audio;

/// <summary>Linear-interpolation real sample-rate conversion for mono float32 audio.</summary>
public static class AudioResampler
{
    public static float[] ResampleMono(float[] input, int sourceRate, int targetRate)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (sourceRate <= 0 || targetRate <= 0) throw new ArgumentOutOfRangeException(nameof(sourceRate));
        if (input.Length == 0) return Array.Empty<float>();
        if (sourceRate == targetRate) return (float[])input.Clone();

        int outputLength = (int)Math.Floor((input.Length - 1) * (double)targetRate / sourceRate) + 1;
        var output = new float[outputLength];
        double step = (double)sourceRate / targetRate;
        for (int i = 0; i < outputLength; i++)
        {
            double pos = i * step;
            int i0 = (int)Math.Floor(pos);
            int i1 = Math.Min(i0 + 1, input.Length - 1);
            float frac = (float)(pos - i0);
            output[i] = input[i0] + (input[i1] - input[i0]) * frac;
        }
        return output;
    }
}
