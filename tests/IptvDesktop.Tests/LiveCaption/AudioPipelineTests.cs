using IptvDesktop.LiveCaption.Audio;
using Xunit;

namespace IptvDesktop.Tests.LiveCaption;

public class AudioPipelineTests
{
    [Fact]
    public void Resample_SameRate_ReturnsCopy()
    {
        float[] input = [0.1f, 0.2f, -0.3f];
        float[] output = AudioResampler.ResampleMono(input, 16000, 16000);
        Assert.Equal(input, output);
        Assert.NotSame(input, output);
    }

    [Fact]
    public void Resample_Downsample_UsesRealInterpolation()
    {
        float[] input = [0f, 1f, 0f];
        float[] output = AudioResampler.ResampleMono(input, 4, 2);
        Assert.Equal(2, output.Length);
        Assert.Equal(0f, output[0], 4);
        Assert.Equal(0f, output[1], 4);
    }

    [Fact]
    public void RingBuffer_DropsOldestOnOverflow()
    {
        var buffer = new AudioRingBuffer(capacitySeconds: 1, sampleRate: 10);
        buffer.Write(new float[8], 1);
        buffer.Write(new float[5], 2);
        Assert.Equal(5, buffer.BufferedSamples);
        Assert.Equal(8, buffer.TotalDroppedSamples);
        var all = buffer.ReadAll();
        Assert.Equal(5, all.Samples.Length);
        Assert.Equal(2, all.FirstTimestamp);
    }
}
