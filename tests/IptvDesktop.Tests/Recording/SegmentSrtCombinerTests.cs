using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public class SegmentSrtCombinerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iptv-srt-test-" + Guid.NewGuid().ToString("N"));

    public SegmentSrtCombinerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private string WriteSrt(string name, params (string Start, string End, string Text)[] entries)
    {
        var path = Path.Combine(_dir, name);
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < entries.Length; i++)
        {
            sb.Append(i + 1).Append('\n').Append(entries[i].Start).Append(" --> ").Append(entries[i].End)
              .Append('\n').Append(entries[i].Text).Append("\n\n");
        }
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [Fact]
    public void Combine_SingleSegment_NoOffset()
    {
        var srt = WriteSrt("a.srt", ("00:00:01,000", "00:00:03,000", "hello"));
        var result = SegmentSrtCombiner.Combine(new (string?, long)[] { (srt, 10_000L) });
        Assert.Contains("00:00:01,000 --> 00:00:03,000", result);
        Assert.Contains("hello", result);
    }

    [Fact]
    public void Combine_TwoSegments_SecondOffsetByFirstVideoDuration()
    {
        var a = WriteSrt("a.srt", ("00:00:00,000", "00:00:02,000", "first"));
        var b = WriteSrt("b.srt", ("00:00:00,000", "00:00:02,000", "second"));
        var result = SegmentSrtCombiner.Combine(new (string?, long)[] { (a, 6_500L), (b, 2_000L) });
        Assert.Contains("00:00:00,000 --> 00:00:02,000", result);
        Assert.Contains("00:00:06,500 --> 00:00:08,500", result);
        Assert.Contains("first", result);
        Assert.Contains("second", result);
    }

    [Fact]
    public void Combine_MissingSegmentFile_SkipsButStillAdvancesOffset()
    {
        var b = WriteSrt("b.srt", ("00:00:00,000", "00:00:01,000", "second"));
        var result = SegmentSrtCombiner.Combine(new[] { ((string?)null, 5_000L), (b, 1_000L) });
        Assert.Contains("00:00:05,000 --> 00:00:06,000", result);
    }

    [Fact]
    public void Parse_MultiLineText_KeepNewlines()
    {
        var entries = SegmentSrtCombiner.Parse("1\n00:00:01,000 --> 00:00:02,000\nline1\nline2\n\n");
        Assert.Single(entries);
        Assert.Equal("line1\nline2", entries[0].Text);
    }
}
