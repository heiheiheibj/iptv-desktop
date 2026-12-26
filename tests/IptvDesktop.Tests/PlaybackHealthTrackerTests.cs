using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class PlaybackHealthTrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NormalPlayback_DoesNotTriggerFault()
    {
        var tracker = new PlaybackHealthTracker();

        var start = tracker.BeginPlay("CCTV-1", T0);
        Assert.Equal(PlaybackHealthState.Connecting, start.State);
        Assert.False(start.IsFault);

        var playing = tracker.OnPlaying(T0.AddMilliseconds(300));
        Assert.NotNull(playing);
        Assert.Equal(PlaybackHealthState.Playing, playing.State);
        Assert.False(playing.IsFault);

        // 状态未变化时去重，不重复触发 UI 更新
        Assert.Null(tracker.OnTimeChanged(500, T0.AddMilliseconds(500)));

        var tick1 = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 1500, 100_000, 30, 20, 1.5f),
            T0.AddSeconds(2),
            isNetworkAvailable: true);
        Assert.Null(tick1);

        var tick2 = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 6500, 500_000, 150, 100, 1.5f),
            T0.AddSeconds(7),
            isNetworkAvailable: true);
        Assert.Null(tick2);
    }

    [Fact]
    public void BriefBuffering_UnderThreshold_DoesNotFlickerFault()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-1", T0);
        tracker.OnPlaying(T0.AddMilliseconds(200));
        tracker.OnTimeChanged(200, T0.AddMilliseconds(400));

        Assert.Null(tracker.OnBuffering(25f, T0.AddSeconds(2), isNetworkAvailable: true));
        Assert.Null(tracker.OnBuffering(60f, T0.AddSeconds(2.6), isNetworkAvailable: true));
        Assert.Null(tracker.OnBuffering(100f, T0.AddSeconds(2.9), isNetworkAvailable: true));
    }

    [Fact]
    public void SustainedBuffering_TriggersFaultAndRecovers()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-1", T0);
        tracker.OnPlaying(T0.AddMilliseconds(200));
        tracker.OnTimeChanged(200, T0.AddMilliseconds(400));

        Assert.Null(tracker.OnBuffering(35f, T0.AddSeconds(2), isNetworkAvailable: true));

        var buffering = tracker.OnBuffering(42f, T0.AddSeconds(3.5), isNetworkAvailable: true);
        Assert.NotNull(buffering);
        Assert.Equal(PlaybackHealthState.Buffering, buffering.State);
        Assert.True(buffering.IsFault);
        Assert.False(buffering.IsFatal);
        Assert.Contains("42%", buffering.Message);

        var stalled = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Buffering, 200, 10_000, 5, 5, 0f),
            T0.AddSeconds(9),
            isNetworkAvailable: true);
        Assert.NotNull(stalled);
        Assert.Equal(PlaybackHealthState.Stalled, stalled.State);
        Assert.True(stalled.IsFault);

        var recovered = tracker.OnTimeChanged(450, T0.AddSeconds(10));
        Assert.NotNull(recovered);
        Assert.Equal(PlaybackHealthState.Playing, recovered.State);
        Assert.False(recovered.IsFault);
    }

    [Fact]
    public void SilentFreeze_NoTimeOrFrameAdvance_TriggersNetworkStall()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-5", T0);
        tracker.OnPlaying(T0.AddMilliseconds(200));
        tracker.OnTimeChanged(1000, T0.AddSeconds(1));

        // Frame rendered at t=2s
        tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 2000, 200_000, 50, 40, 1.2f),
            T0.AddSeconds(2),
            isNetworkAvailable: true);

        // Frozen for 3s -> still within tolerance
        Assert.Null(tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 2000, 200_000, 50, 40, 0f),
            T0.AddSeconds(5),
            isNetworkAvailable: true));

        // Frozen for 4.5s -> triggers stall
        var stall = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 2000, 200_000, 50, 40, 0f),
            T0.AddSeconds(6.5),
            isNetworkAvailable: true);

        Assert.NotNull(stall);
        Assert.Equal(PlaybackHealthState.Stalled, stall.State);
        Assert.True(stall.IsFault);
        Assert.Contains("网络接收中断", stall.Message);
    }

    [Fact]
    public void SilentFreeze_WithIncomingBytes_TriggersDecoderStall()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-5", T0);
        tracker.OnPlaying(T0.AddMilliseconds(200));
        tracker.OnTimeChanged(1000, T0.AddSeconds(1));

        tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 2000, 200_000, 50, 40, 1.2f),
            T0.AddSeconds(2),
            isNetworkAvailable: true);

        var stall = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 2000, 260_000, 50, 40, 0.8f),
            T0.AddSeconds(6.5),
            isNetworkAvailable: true);

        Assert.NotNull(stall);
        Assert.Equal(PlaybackHealthState.Stalled, stall.State);
        Assert.True(stall.IsFault);
        Assert.Contains("码流解码卡顿", stall.Message);
    }

    [Fact]
    public void EndReached_And_EncounteredError_UseClassifiedLogDetails()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("HBO", T0);
        tracker.OnLogMessage(true, "http stream error: 403 Forbidden", T0.AddSeconds(1));

        var err = tracker.OnEncounteredError(T0.AddSeconds(2), isNetworkAvailable: true);
        Assert.NotNull(err);
        Assert.Equal(PlaybackHealthState.Error, err.State);
        Assert.True(err.IsFault);
        Assert.True(err.IsFatal);
        Assert.Contains("HTTP 403", err.Message);

        tracker.BeginPlay("CNN", T0.AddSeconds(5));
        tracker.OnLogMessage(true, "access: connection timed out", T0.AddSeconds(6));
        var ended = tracker.OnEndReached(T0.AddSeconds(8), isNetworkAvailable: true);
        Assert.NotNull(ended);
        Assert.Equal(PlaybackHealthState.Ended, ended.State);
        Assert.True(ended.IsFault);
        Assert.True(ended.IsFatal);
        Assert.Contains("超时", ended.Message);
    }

    [Fact]
    public void GnuTlsModuleNameAlone_DoesNotBecomeTlsFailure()
    {
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage("gnutls: warning: session cache is unavailable"));
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage("ssl: using default cipher list"));
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage(
            "gnutls: cannot load trusted Certificate Authorities from system: Error while reading file."));
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage("gnutls: TLS handshake: Success."));
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage("gnutls: Error in the pull function."));
        Assert.Null(PlaybackHealthTracker.ClassifyLogMessage("main: SOCKS handshake failed"));
        Assert.Equal("TLS/证书握手失败", PlaybackHealthTracker.ClassifyLogMessage(
            "gnutls: Certificate verification failure: The certificate is NOT trusted. The certificate issuer is unknown."));
        Assert.Equal("TLS/证书握手失败", PlaybackHealthTracker.ClassifyLogMessage("main: TLS session handshake error"));
        Assert.Equal(
            "TLS/证书握手失败",
            PlaybackHealthTracker.ClassifyLogMessage("gnutls: TLS handshake failed: certificate verify failed"));
    }

    [Fact]
    public void TrustStoreWarningDoesNotBecomeTheCauseOfALaterPlaybackFailure()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("BLTV", T0);
        tracker.OnLogMessage(true, "gnutls: cannot load trusted Certificate Authorities from system: Error while reading file.", T0);
        Assert.DoesNotContain("TLS", tracker.OnEncounteredError(T0.AddSeconds(1), true)!.Message);
    }

    [Fact]
    public void PlaybackProgressClearsFailedHandshakeFromEarlierAttempt()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("Radio", T0);
        tracker.OnLogMessage(true, "gnutls: TLS handshake failed", T0.AddSeconds(1));
        tracker.OnPlaying(T0.AddSeconds(2));
        tracker.OnTimeChanged(500, T0.AddSeconds(3));
        Assert.DoesNotContain("TLS", tracker.OnEndReached(T0.AddSeconds(4), true)!.Message);
    }

    [Theory]
    [InlineData("http: connection timed out after 5000 ms", "网络连接超时")]
    [InlineData("gnutls: TLS handshake failed for stream 40452", "TLS/证书握手失败")]
    [InlineData("http: HTTP/1.1 503 Service Unavailable", "源站服务异常 (HTTP 5xx)")]
    [InlineData("http: HTTP 404 error", "地址不存在 (HTTP 404)")]
    [InlineData("main: host not found", "网络连接失败或域名无法解析")]
    [InlineData("main: file caching 1500 ms", null)]
    public void LogClassification_UsesActualStatusCodes(string message, string? expected) =>
        Assert.Equal(expected, PlaybackHealthTracker.ClassifyLogMessage(message));

    [Fact]
    public void RestartSameStation_ResetsProgressAndConfirmsOnlyAfterPlayingOrPositiveTime()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("Radio", T0);
        Assert.NotNull(tracker.BeginPlay("Radio", T0.AddSeconds(1)));
        Assert.Null(tracker.OnTimeChanged(0, T0.AddSeconds(2)));
        Assert.False(tracker.PlaybackConfirmed);
        tracker.OnTimeChanged(200, T0.AddSeconds(3));
        Assert.True(tracker.PlaybackConfirmed);
        tracker.BeginPlay("Radio", T0.AddSeconds(4));
        Assert.False(tracker.PlaybackConfirmed);
        tracker.OnPlaying(T0.AddSeconds(5));
        Assert.True(tracker.PlaybackConfirmed);
        tracker.Stop();
        Assert.False(tracker.PlaybackConfirmed);
    }

    [Fact]
    public void TerminalPlayback_IgnoresLatePlayingAndDoesNotLoseError()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("Radio", T0);
        var failure = tracker.OnEncounteredError(T0.AddSeconds(1), true);
        Assert.Null(tracker.OnPlaying(T0.AddSeconds(2)));
        Assert.Same(failure, tracker.CurrentStatus);
    }

    [Fact]
    public void OfflineNetwork_ReportsLocalNetworkDisconnected()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-1", T0);
        tracker.OnPlaying(T0.AddMilliseconds(300));
        tracker.OnTimeChanged(500, T0.AddMilliseconds(600));

        var status = tracker.EvaluateHealth(
            new PlaybackSnapshot(PlaybackHealthState.Playing, 500, 1000, 10, 10, 0f),
            T0.AddSeconds(2),
            isNetworkAvailable: false);

        Assert.NotNull(status);
        Assert.True(status.IsFault);
        Assert.Contains("本地网络已断开", status.Message);
    }

    [Fact]
    public void Stop_ClearsChannelAndIgnoresLateEvents()
    {
        var tracker = new PlaybackHealthTracker();
        tracker.BeginPlay("CCTV-1", T0);

        var stopped = tracker.Stop();
        Assert.NotNull(stopped);
        Assert.Equal(PlaybackHealthState.Idle, stopped.State);
        Assert.False(stopped.IsFault);

        Assert.Null(tracker.OnEndReached(T0.AddSeconds(1), isNetworkAvailable: true));
        Assert.Null(tracker.OnEncounteredError(T0.AddSeconds(1), isNetworkAvailable: true));
    }
}
