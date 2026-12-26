using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Config;
using IptvDesktop.Controllers;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class PlaybackOptimizationTests
{
    [Fact]
    public void ChannelStabilityTracker_TracksStallsFailuresSuccessAndDecaysOverTime()
    {
        var tracker = new ChannelStabilityTracker();
        var t0 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        const string url = "https://example.com/live/cctv1.m3u8";

        Assert.Equal(0, tracker.GetPenalty(url, t0));

        tracker.RecordStall(url, t0);
        Assert.Equal(1, tracker.GetPenalty(url, t0));

        tracker.RecordFailure(url, t0.AddSeconds(10));
        Assert.Equal(4, tracker.GetPenalty(url, t0.AddSeconds(10)));

        tracker.RecordSuccess(url, t0.AddSeconds(20));
        Assert.Equal(2, tracker.GetPenalty(url, t0.AddSeconds(20)));

        // Decay step is 3 minutes per point.
        Assert.Equal(1, tracker.GetPenalty(url, t0.AddSeconds(20).AddMinutes(3)));
        Assert.Equal(0, tracker.GetPenalty(url, t0.AddSeconds(20).AddMinutes(6)));
    }

    [Fact]
    public void PlayerService_ComputeNextCachingMs_EscalatesAndClamps()
    {
        var c1 = PlayerService.ComputeNextCachingMs(3000, attempt: 1);
        var c2 = PlayerService.ComputeNextCachingMs(c1, attempt: 2);
        var c3 = PlayerService.ComputeNextCachingMs(c2, attempt: 3);
        var cMax = PlayerService.ComputeNextCachingMs(14000, attempt: 3);

        Assert.Equal(5000, c1);
        Assert.Equal(8000, c2);
        Assert.Equal(11000, c3);
        Assert.Equal(PlayerService.MaxNetworkCachingMs, cMax);
    }

    [Fact]
    public void CatalogService_FindAlternateSource_DemotesPenalizedOnlineMirror()
    {
        var primary = new Channel { Id = "c1", Name = "CCTV-1", Url = "https://a.example.com/1.m3u8" };
        var flakyFast = new Channel { Id = "c2", Name = "CCTV-1 HD", Url = "https://b.example.com/1.m3u8" };
        var stableOnline = new Channel { Id = "c3", Name = "CCTV-1 (Backup)", Url = "https://c.example.com/1.m3u8" };

        var results = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase)
        {
            [flakyFast.LineKey] = new() { Status = CheckStatus.Online, LatencyMs = 40 },
            [stableOnline.LineKey] = new() { Status = CheckStatus.Online, LatencyMs = 180 }
        };

        var tracker = new ChannelStabilityTracker();
        tracker.RecordFailure(flakyFast.Url);

        var picked = CatalogService.FindAlternateSource(
            new[] { primary, flakyFast, stableOnline },
            primary,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            c => results.GetValueOrDefault(c.LineKey),
            url => tracker.GetPenalty(url));

        Assert.NotNull(picked);
        Assert.Equal(stableOnline.Url, picked!.Url);
    }

    [Fact]
    public void CatalogService_FindAlternateSource_AllowsSameUrlWithDifferentHeaders()
    {
        var primary = new Channel
        {
            Id = "c1",
            Name = "CCTV-1",
            Url = "https://a.example.com/live",
            Headers = new Dictionary<string, string> { ["User-Agent"] = "one" }
        };
        var headerVariant = new Channel
        {
            Id = "c1",
            Name = "CCTV-1 HD",
            Url = primary.Url,
            Headers = new Dictionary<string, string> { ["User-Agent"] = "two" }
        };

        var picked = CatalogService.FindAlternateSource(
            new[] { primary, headerVariant }, primary,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary.Url },
            _ => new CheckResult { Status = CheckStatus.Online });

        Assert.Same(headerVariant, picked);
    }

    [Fact]
    public void SubtitleOptions_MaxAdaptiveResolution_NormalizesValidModes()
    {
        Assert.Equal("auto", SubtitleOptions.NormalizeMaxAdaptiveResolution(null));
        Assert.Equal("1080", SubtitleOptions.NormalizeMaxAdaptiveResolution("1080p"));
        Assert.Equal("720", SubtitleOptions.NormalizeMaxAdaptiveResolution("HD"));
        Assert.Equal("480", SubtitleOptions.NormalizeMaxAdaptiveResolution("low"));

        var opts = new SubtitleOptions();
        opts.Video.MaxAdaptiveResolution = "720p";
        opts.Normalize();
        Assert.Equal("720", opts.Video.MaxAdaptiveResolution);
    }

    [Fact]
    public void CheckController_RecordPlaybackOutcome_UpdatesStatusAndPreservesTimeShift()
    {
        var checkFile = $"test-outcome-{Guid.NewGuid():N}.json";
        var checkPath = CacheStore.PathFor(checkFile);
        try
        {
            using var http = new HttpClient();
            var checker = new ChannelChecker(http, checkFile: checkFile);
            var controller = new CheckController(checker, () => false, (_, _, _) => { });
            var channel = new Channel { Id = "cctv1", Name = "CCTV-1", Url = "https://example.com/1.m3u8" };
            controller.Results[channel.LineKey] = new CheckResult
            {
                Status = CheckStatus.Timeout,
                TimeShiftStatus = TimeShiftStatus.Limited,
                TimeShiftWindowSeconds = 7200
            };

            controller.RecordPlaybackOutcome(channel, CheckStatus.Online, latencyMs: 320);
            checker.FlushPendingSave();

            var updated = controller.TryGetResult(channel);
            Assert.NotNull(updated);
            Assert.Equal(CheckStatus.Online, updated!.Status);
            Assert.Equal(320, updated.LatencyMs);
            Assert.Equal(TimeShiftStatus.Limited, updated.TimeShiftStatus);
            Assert.Equal(7200, updated.TimeShiftWindowSeconds);
        }
        finally
        {
            if (File.Exists(checkPath))
                File.Delete(checkPath);
        }
    }

    [Fact]
    public void PlayerPanel_CacheMenu_IncludesTwelveSecondsPreset()
    {
        using var panel = new PlayerPanel();
        var menuField = typeof(PlayerPanel).GetField("_cacheMenu", BindingFlags.NonPublic | BindingFlags.Instance);
        var showMethod = typeof(PlayerPanel).GetMethod("ShowCacheMenu", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(menuField);
        Assert.NotNull(showMethod);

        var menu = Assert.IsType<ContextMenuStrip>(menuField!.GetValue(panel));
        menu.Opened += (_, _) => menu.Close();
        showMethod!.Invoke(panel, null);

        var labels = menu.Items.OfType<ToolStripMenuItem>().Select(i => i.Text ?? string.Empty).ToList();
        Assert.Contains(labels, t => t.Contains("12 秒"));
    }
}
