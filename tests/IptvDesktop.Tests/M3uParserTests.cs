using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class M3uParserTests
{
    private static readonly string Fixture = File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "index-sample.m3u"));

    [Fact]
    public void ExportAndReimport_PreservesRawNameMultipleGroupsAndRequestHeaders()
    {
        var channel = M3uParser.Parse(Fixture).Channels.Single(c => c.Categories.Count == 3);
        channel.RawName = "News, Live (1080p)";
        channel.Name = "News, Live";
        channel.Headers["User-Agent"] = "Player \"Desktop\" & Media";
        channel.Headers["Referer"] = "https://example.test/?a=1&b=2";

        var lines = PlaylistExportService.BuildM3uLines([channel]);
        var restored = Assert.Single(M3uParser.Parse(string.Join("\n", lines)).Channels);
        Assert.Equal(channel.Categories, restored.Categories);
        Assert.Equal(channel.RawName, restored.RawName);
        Assert.Equal(channel.Name, restored.Name);
        Assert.Equal(channel.Headers["User-Agent"], restored.Headers["User-Agent"]);
        Assert.Equal(channel.Headers["Referer"], restored.Headers["Referer"]);
        Assert.Equal(channel.Url, restored.Url);
    }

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
    public void Parse_AcceptsVlcRefererSpellingAndKeepsHeadersCaseInsensitiveAfterReload()
    {
        var channels = M3uParser.Parse("""
            #EXTM3U
            #EXTINF:-1 http-referer="https://a.example/",Radio A
            https://example.test/live
            #EXTINF:-1,Radio B
            #EXTVLCOPT:http-referer=https://b.example/
            https://example.test/live
            """).Channels;
        Assert.NotEqual(channels[0].LineKey, channels[1].LineKey);
        Assert.Equal("https://a.example/", channels[0].Headers["Referer"]);
        Assert.Equal("https://b.example/", channels[1].Headers["Referer"]);

        var saved = System.Text.Json.JsonSerializer.Serialize(channels[0]).Replace("Referer", "referer");
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<IptvDesktop.Models.Channel>(saved)!;
        Assert.Equal("https://a.example/", reloaded.Headers["Referer"]);
        Assert.Equal(channels[0].LineKey, reloaded.LineKey);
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
