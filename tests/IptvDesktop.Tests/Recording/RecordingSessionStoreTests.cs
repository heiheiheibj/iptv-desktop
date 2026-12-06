using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public class RecordingSessionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iptv-session-test-" + Guid.NewGuid().ToString("N"));

    public RecordingSessionStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void CreateSession_PersistsChannelSnapshotAndBothPostActions()
    {
        var channel = new Channel { Id = "bbc", Name = "BBC World", Url = "http://example.com/live" };
        channel.Headers["User-Agent"] = "Mozilla/5.0";
        var sessionDir = RecordingSessionStore.CreateSession(
            _dir, channel, RecordingSessionState.ComputeChannelKey(channel),
            Path.Combine(_dir, "out.ts"), DateTime.Now,
            ScheduledPostAction.ShutdownPc, "task-1");

        var state = RecordingSessionStore.Load(sessionDir);
        Assert.NotNull(state);
        Assert.Equal(2, state!.SchemaVersion);
        Assert.Equal("BBC World", state.Channel.Name);
        Assert.Equal("http://example.com/live", state.Channel.Url);
        Assert.Equal("Mozilla/5.0", state.Channel.Headers["User-Agent"]);
        Assert.Equal(ScheduledPostAction.ShutdownPc, state.OriginalPostAction);
        Assert.Equal(ScheduledPostAction.ShutdownPc, state.PostAction);
        Assert.Equal(RecordingSessionStatus.Recording, state.Status);
    }

    [Fact]
    public void TrySave_AtomicWrite_NoTmpLeftBehind()
    {
        var sessionDir = RecordingSessionStore.CreateSession(
            _dir, new Channel { Name = "x", Url = "http://x" }, "key", Path.Combine(_dir, "x.ts"), DateTime.Now,
            ScheduledPostAction.None, null);
        var state = RecordingSessionStore.Load(sessionDir)!;
        state.Status = RecordingSessionStatus.Interrupted;
        Assert.True(RecordingSessionStore.TrySave(sessionDir, state));

        Assert.Equal(RecordingSessionStatus.Interrupted, RecordingSessionStore.Load(sessionDir)!.Status);
        Assert.Empty(Directory.GetFiles(sessionDir, "*.tmp"));
    }

    [Fact]
    public void Lock_AcquireThenProbe_DetectsHolder()
    {
        var sessionDir = RecordingSessionStore.CreateSession(
            _dir, new Channel { Name = "x", Url = "http://x" }, "key", Path.Combine(_dir, "x.ts"), DateTime.Now,
            ScheduledPostAction.None, null);
        using var handle = RecordingSessionStore.TryAcquireLock(sessionDir);
        Assert.NotNull(handle);
        Assert.True(RecordingSessionStore.IsLockHeld(sessionDir));
    }

    [Fact]
    public void Lock_AfterRelease_CanBeOpened()
    {
        var sessionDir = RecordingSessionStore.CreateSession(
            _dir, new Channel { Name = "x", Url = "http://x" }, "key", Path.Combine(_dir, "x.ts"), DateTime.Now,
            ScheduledPostAction.None, null);
        using (var handle = RecordingSessionStore.TryAcquireLock(sessionDir))
            Assert.NotNull(handle);
        Assert.False(RecordingSessionStore.IsLockHeld(sessionDir));
        using var again = RecordingSessionStore.TryAcquireLock(sessionDir);
        Assert.NotNull(again);
    }

    [Fact]
    public void ComputeChannelKey_StableAndHeadersSensitive()
    {
        var a = new Channel { Url = "http://x/live" };
        a.Headers["Referer"] = "r1";
        a.Headers["User-Agent"] = "ua";
        var b = new Channel { Url = "http://x/live" };
        b.Headers["User-Agent"] = "ua";
        b.Headers["Referer"] = "r1";

        Assert.Equal(RecordingSessionState.ComputeChannelKey(a), RecordingSessionState.ComputeChannelKey(b));
        b.Headers["Referer"] = "r2";
        Assert.NotEqual(RecordingSessionState.ComputeChannelKey(a), RecordingSessionState.ComputeChannelKey(b));
    }

    [Fact]
    public void ApplyResumeDecision_PreservesOriginalActionOnlyWhenChecked()
    {
        var state = new RecordingSessionState
        {
            OriginalPostAction = ScheduledPostAction.ShutdownPc,
            PostAction = ScheduledPostAction.None
        };

        state.ApplyResumeDecision(preservePostAction: true);
        Assert.Equal(ScheduledPostAction.ShutdownPc, state.PostAction);
        Assert.Equal(ScheduledPostAction.ShutdownPc, state.OriginalPostAction);

        state.ApplyResumeDecision(preservePostAction: false);
        Assert.Equal(ScheduledPostAction.None, state.PostAction);
        Assert.Equal(ScheduledPostAction.ShutdownPc, state.OriginalPostAction);
    }

    [Fact]
    public void GetRemainingPlannedDuration_UsesAllSegmentsAndClamps()
    {
        var state = new RecordingSessionState { PlannedDurationMinutes = 60 };
        state.Segments.Add(new RecordingSegmentInfo { File = "seg-001.ts", VideoDurationMs = 20 * 60_000 });
        state.Segments.Add(new RecordingSegmentInfo { File = "seg-002.ts", VideoDurationMs = 10 * 60_000 });

        Assert.Equal(TimeSpan.FromMinutes(30), state.GetRemainingPlannedDuration());

        state.PlannedDurationMinutes = 30;
        Assert.Null(state.GetRemainingPlannedDuration());

        state.PlannedDurationMinutes = null;
        Assert.Null(state.GetRemainingPlannedDuration());
    }

    [Fact]
    public void EnumerateSessionDirectories_OnlyTopLevelWithPrefix()
    {
        var good = RecordingSessionStore.CreateSession(
            _dir, new Channel { Name = "x", Url = "http://x" }, "key", Path.Combine(_dir, "x.ts"), DateTime.Now,
            ScheduledPostAction.None, null);
        Directory.CreateDirectory(Path.Combine(_dir, "other"));
        var found = RecordingSessionStore.EnumerateSessionDirectories(_dir).ToList();
        Assert.Single(found);
        Assert.Equal(good, found[0]);
    }
}
