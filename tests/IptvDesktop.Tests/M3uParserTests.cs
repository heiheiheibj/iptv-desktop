using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class M3uParserTests
{
    private static readonly string Fixture = File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "index-sample.m3u"));

    [Fact]
    public void Parse_ReadsEpgAndSkipsInvalidUrl()
    {
        var result = M3uParser.Parse(Fixture);

        Assert.Equal("https://epg.kanya.io/us/guide.xml.gz", result.EpgUrl);
        Assert.Equal(5, result.Channels.Count);
        Assert.Equal(1, result.SkippedLines);
    }

    [Fact]
    public void Parse_ExtractsExtinfAttributesAndCountry()
    {
        var channel = M3uParser.Parse(Fixture).Channels.Single(c => c.Id == "00sReplay.us@SD");

        Assert.Equal("00s Replay", channel.Name);
        Assert.Equal("us", channel.CountryCode);
        Assert.Equal("美国", channel.Country);
        Assert.Equal("英语", channel.Language);
        Assert.Equal(new[] { "Movies" }, channel.Categories);
        Assert.Equal("https://images.pluto.tv/channels/00s/colorLogoPNG.png", channel.Logo);
    }

    [Fact]
    public void Parse_MergesExtvlcoptHeaders()
    {
        var channels = M3uParser.Parse(Fixture).Channels;

        var ukraine = channels.Single(c => c.Id == "1Plus1Ukraina.ua@SD");
        Assert.Equal("1+1 Ukraina", ukraine.Name);
        Assert.True(ukraine.Headers.ContainsKey("User-Agent"));
        Assert.Contains("Chrome/120", ukraine.Headers["User-Agent"]);

        var france = channels.Single(c => c.Id == "2MMonde.ma@Plus1");
        Assert.Equal("http://www.radio2m.ma/", france.Headers["Referer"]);
        Assert.Equal("Mozilla/5.0", france.Headers["User-Agent"]);
    }

    [Fact]
    public void Parse_SplitsMultipleGroups()
    {
        var channel = M3uParser.Parse(Fixture).Channels.Single(c => c.Id == "1KZNTV.za@SD");

        Assert.Equal(3, channel.Categories.Count);
        Assert.Contains("Entertainment", channel.Categories);
        Assert.Contains("Family", channel.Categories);
        Assert.Contains("General", channel.Categories);
    }

    [Fact]
    public void Parse_PrefersExplicitLanguage()
    {
        var channel = M3uParser.Parse(Fixture).Channels.Single(c => c.Id == "CCTV1.cn@HD");

        Assert.Equal("中文", channel.Language);
        Assert.Equal("中国大陆地区", channel.Country);
        Assert.Equal("cn", channel.CountryCode);
    }

    [Fact]
    public void CategoryText_TranslatesToChinese()
    {
        var movie = M3uParser.Parse(Fixture).Channels.Single(c => c.Id == "00sReplay.us@SD");
        Assert.Equal("电影", movie.CategoryText);

        var multi = M3uParser.Parse(Fixture).Channels.Single(c => c.Id == "1KZNTV.za@SD");
        Assert.Equal("娱乐 / 家庭 / 综合", multi.CategoryText);
    }
}
