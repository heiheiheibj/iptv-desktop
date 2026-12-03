using IptvDesktop.LiveCaption.Caption;
using Xunit;

namespace IptvDesktop.Tests.LiveCaption;

public class CaptionDeduplicatorTests
{
    [Fact]
    public void PrefixGrowth_EmitsOnlyNewSuffix()
    {
        var d = new CaptionDeduplicator();
        Assert.Equal("今天天气", d.Append("今天天气"));
        Assert.Equal("很好", d.Append("今天天气很好"));
        Assert.Equal("", d.Append("今天天气很好"));
    }

    [Fact]
    public void OverlapAlignment_EmitsOnlyNewSuffix()
    {
        var d = new CaptionDeduplicator();
        d.Append("新闻播报今天天气很好");
        Assert.Equal("明天多云", d.Append("今天天气很好明天多云"));
    }

    [Fact]
    public void Reset_ClearsHistory()
    {
        var d = new CaptionDeduplicator();
        d.Append("旧频道内容");
        d.Reset();
        Assert.Equal("新频道内容", d.Append("新频道内容"));
    }
}
