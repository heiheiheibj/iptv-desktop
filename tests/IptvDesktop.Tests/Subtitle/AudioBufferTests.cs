using IptvDesktop.Audio;

namespace IptvDesktop.Tests.Subtitle;

public class AudioBufferTests
{
    [Fact]
    public void WriteAndRead_PreservesFifoOrderAcrossWrapAround()
    {
        var buffer = new AudioBuffer(capacitySamples: 6);
        buffer.Write([1f, 2f, 3f, 4f]);

        var firstRead = new float[2];
        Assert.Equal(2, buffer.Read(firstRead, 0, 2));
        Assert.Equal([1f, 2f], firstRead);

        // Wrap around tail
        buffer.Write([5f, 6f, 7f, 8f]);
        Assert.Equal(6, buffer.Count);

        var all = new float[6];
        Assert.Equal(6, buffer.Read(all, 0, 6));
        Assert.Equal([3f, 4f, 5f, 6f, 7f, 8f], all);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void Write_WhenOverflowing_DropsOldestAndKeepsLatest()
    {
        var buffer = new AudioBuffer(capacitySamples: 4);
        buffer.Write([1f, 2f, 3f]);
        buffer.Write([4f, 5f, 6f]);

        Assert.Equal(4, buffer.Count);
        Assert.Equal(2, buffer.DroppedSamples);

        var outBuf = new float[4];
        Assert.Equal(4, buffer.Read(outBuf, 0, 4));
        Assert.Equal([3f, 4f, 5f, 6f], outBuf);
    }

    [Fact]
    public void Write_LargerThanCapacity_KeepsTailSamples()
    {
        var buffer = new AudioBuffer(capacitySamples: 3);
        buffer.Write([10f, 20f, 30f, 40f, 50f]);

        Assert.Equal(3, buffer.Count);
        var outBuf = new float[3];
        Assert.Equal(3, buffer.Read(outBuf, 0, 3));
        Assert.Equal([30f, 40f, 50f], outBuf);
    }

    [Fact]
    public void Clear_ResetsCountToZero()
    {
        var buffer = new AudioBuffer(capacitySamples: 8);
        buffer.Write([1f, 2f, 3f]);
        buffer.Clear();
        Assert.Equal(0, buffer.Count);

        var outBuf = new float[4];
        Assert.Equal(0, buffer.Read(outBuf, 0, 4));
    }
}
