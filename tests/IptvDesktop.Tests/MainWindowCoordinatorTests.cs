using IptvDesktop.Controllers;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public sealed class MainWindowCoordinatorTests
{
    private static Channel Line(string suffix, string id = "same", string country = "CN") =>
        new() { Id = id, Url = $"https://example.test/{suffix}", Name = "News", CountryCode = country };

    [Fact]
    public async Task List_MutuallyExclusiveScopesAndSortingUseTheExactLine()
    {
        var a = Line("a");
        var b = Line("b");
        b.IsCustomImported = true;
        b.Name = "Alternate";
        var state = new ChannelListState();
        Task<ChannelListPage?> Refresh() => state.RefreshAsync([a, b], new Dictionary<string, CheckResult>(),
            new FilterCriteria(), [b.LineKey], [a.LineKey], _ => 0);
        state.ToggleFavorites();
        Assert.Same(b, Assert.Single((await Refresh())!.Rows));
        state.ToggleRecent();
        Assert.False(state.Favorites);
        Assert.Same(a, Assert.Single((await Refresh())!.Rows));
        state.ToggleCustom();
        Assert.False(state.Recent);
        Assert.Same(b, Assert.Single((await Refresh())!.Rows));
        state.Reset();
        state.SetSort("Name", true);
        Assert.Equal(new[] { b, a }, (await Refresh())!.Rows);
        Assert.Equal(0, state.NextIndex(a, 1));
        Assert.Equal(1, state.NextIndex(b, -1));
    }

    [Theory]
    [InlineData(5000, false)]
    [InlineData(5001, true)]
    public async Task List_TruncationUsesMatchedCount(int matches, bool truncated)
    {
        var lines = Enumerable.Range(0, matches + 1).Select(n => Line(n.ToString())).ToList();
        lines[^1].Name = "Sports";
        var page = await new ChannelListState().RefreshAsync(lines, new Dictionary<string, CheckResult>(),
            new FilterCriteria { Query = "News" }, [], [], _ => 0);
        Assert.Equal(matches, page!.Matched);
        Assert.Equal(5000, page.Rows.Count);
        Assert.Equal(truncated, page.Truncated);
    }

    [Fact]
    public async Task Playlist_ImportUpdatesStatisticsAndExportRoundTripsSelectedLine()
    {
        var file = Path.Combine(Path.GetTempPath(), $"playlist-{Guid.NewGuid():N}.m3u");
        try
        {
            var a = Line("a");
            var b = Line("b");
            b.Headers["User-Agent"] = "test";
            using var http = new HttpClient();
            var service = new CatalogService(http, () => true, () => null, _ => true);
            var catalog = new CatalogController(service, () => false, (_, _, _) => { });
            catalog.SetInitialCatalog(new Catalog { Channels = [a] });
            var changes = 0;
            var playlist = new PlaylistCoordinator(catalog, _ => changes++, (_, _) => { });
            playlist.Export(file, [b]);
            var restored = Assert.Single(M3uParser.Parse(File.ReadAllText(file)).Channels);
            Assert.Equal(b.LineKey, restored.LineKey);
            Assert.Equal(1, await playlist.ImportAsync(file));
            Assert.Equal(0, await playlist.ImportAsync(file));
            Assert.Equal(1, changes);
            Assert.Contains("频道总数：2", playlist.BuildSummary([]));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Failover_EarlyErrorDuringSwitchStillTriesNextLine()
    {
        var file = $"test-switch-{Guid.NewGuid():N}.json";
        using var http = new HttpClient();
        var checks = new CheckController(new ChannelChecker(http, checkFile: file), () => false, (_, _, _) => { });
        try
        {
            var playback = new PlaybackFailoverCoordinator(checks);
            Channel[] lines = [Line("1"), Line("2"), Line("3")];
            playback.Begin(lines[0], false);
            playback.Failed("第一条线路失败");
            async Task<bool> Play(Channel line)
            {
                playback.Begin(line, true);
                if (line == lines[1])
                {
                    playback.Failed("VLC 已接受请求，但随即报错");
                    await playback.TrySwitchAsync(lines, () => false, Play);
                }
                return true;
            }
            await playback.TrySwitchAsync(lines, () => false, Play);
            Assert.Same(lines[2], playback.Current);
        }
        finally
        {
            checks.FlushPendingSave();
            File.Delete(CacheStore.PathFor(file));
        }
    }

    [Fact]
    public async Task Failover_RespectsRecordingAndAttemptLimit_AndDoesNotPenalizeOtherLines()
    {
        var file = $"test-switch-{Guid.NewGuid():N}.json";
        try
        {
            using var http = new HttpClient();
            var checks = new CheckController(new ChannelChecker(http, checkFile: file), () => false, (_, _, _) => { });
            var playback = new PlaybackFailoverCoordinator(checks);
            var primary = Line("a");
            var offline = Line("b");
            var online = Line("c");
            online.Name = "News backup";
            var extra = Line("d");
            var foreign = Line("e", "other", "US");
            Channel[] channels = [primary, offline, foreign, online, extra];
            checks.UpdateSingleResult(offline, new() { Status = CheckStatus.Timeout });
            checks.UpdateSingleResult(online, new() { Status = CheckStatus.Online });
            playback.Begin(primary, false);
            playback.Failed("中断");
            Assert.True(playback.Penalty(primary) > 0);
            Assert.Equal(0, playback.Penalty(online));
            var attempted = new List<Channel>();
            Task<bool> Play(Channel ch)
            {
                attempted.Add(ch);
                playback.Begin(ch, true);
                return Task.FromResult(false);
            }
            await playback.TrySwitchAsync(channels, () => true, Play);
            Assert.Empty(attempted);
            await playback.TrySwitchAsync(channels, () => false, Play);
            Assert.Equal(new[] { online, extra }, attempted);
            Assert.Null(CatalogService.FindAlternateSource([foreign], primary, new HashSet<string>()));
            playback.Started(primary);
            Assert.Equal(CheckStatus.NetworkError, checks.TryGetResult(primary)!.Status);
            checks.FlushPendingSave();
        }
        finally { File.Delete(CacheStore.PathFor(file)); }
    }
}
