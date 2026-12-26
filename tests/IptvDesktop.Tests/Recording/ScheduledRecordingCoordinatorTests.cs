using IptvDesktop.Controllers;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public sealed class ScheduledRecordingCoordinatorTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"schedule-{Guid.NewGuid():N}.json");
    private readonly ScheduledRecordStore _store;
    private readonly DateTime _start = new(2026, 12, 1, 23, 55, 0, DateTimeKind.Local);
    private DateTime _now;
    private readonly List<string> _messages = [];
    private static ScheduledRecordTask TaskAt(DateTime start) => new()
    {
        StartAtLocal = start,
        Channel = new Channel { Name = "预约台", Url = "https://example.test/live" },
        DurationMinutes = 10
    };

    public ScheduledRecordingCoordinatorTests()
    {
        _now = _start;
        _store = new ScheduledRecordStore(_path);
        _store.AddOrUpdate(TaskAt(_start));
    }

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + ".outcome.json");
    }

    private ScheduledRecordStore Reload()
    {
        var store = new ScheduledRecordStore(_path);
        store.Load(_now);
        return store;
    }

    [Theory]
    [InlineData("播放失败")]
    [InlineData("异步出错")]
    [InlineData("录像启动失败")]
    [InlineData("录像异常")]
    public async Task LaunchFailure_RetriesWithinOriginalWindow_ThenReportsFinalReason(string reason)
    {
        _store.AddOrUpdate(TaskAt(_start.AddMinutes(10)));
        ScheduledRecordingCoordinator scheduler = null!;
        scheduler = new(_store, c =>
        {
            if (reason == "播放失败")
                return Task.FromResult(false);
            scheduler.PlaybackOutcome(c, reason == "异步出错" ? reason : null);
            return Task.FromResult(true);
        }, _ => reason == "录像异常" ? throw new IOException(reason) : Task.FromResult<string?>(reason),
        (m, _) => _messages.Add(m), () => _now);

        await scheduler.TickAsync();
        var retry = Reload().GetAllSnapshot()[0];
        Assert.Equal(ScheduledRecordState.Pending, retry.State);
        Assert.Equal(_start, retry.StartAtLocal);
        Assert.Equal(_start.AddMinutes(10), retry.PlannedEndUtc.LocalDateTime);
        Assert.Equal(_start.AddMinutes(1), retry.NextAttemptUtc!.Value.LocalDateTime);
        Assert.Contains(reason, retry.LastFailureReason);
        Assert.Contains(reason, _messages.Last());
        Assert.Null(_store.PopNextDue(_start.AddSeconds(59)));

        _now = _start.AddMinutes(9);
        await scheduler.TickAsync();
        var list = Reload().GetAllSnapshot();
        Assert.Equal(2, list.Count);
        Assert.Equal(ScheduledRecordState.Failed, list[0].State);
        Assert.Equal(2, list[0].FailureCount);
        Assert.Equal(_now, list[0].LastFailureAtLocal);
        Assert.Contains(reason, list[0].LastFailureReason);
        Assert.True(list[1].IsPending);
        Assert.False(scheduler.HasDueRecording());
        _now = _start.AddMinutes(10);
        Assert.True(scheduler.HasDueRecording());
        Assert.Equal(list[1].Id, _store.PopNextDue(_now)!.Id);
    }

    [Fact]
    public async Task Wakeup_UsesRemainingWindow_AndOnlyAcknowledgesAfterRecordingStarts()
    {
        _now = _start.AddMinutes(7);
        var ready = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ScheduledRecordingCoordinator scheduler = null!;
        scheduler = new(_store, c =>
        {
            scheduler.PlaybackOutcome(c, null);
            return Task.FromResult(true);
        }, task =>
        {
            Assert.Equal(TimeSpan.FromMinutes(3), task.PlannedEndUtc - new DateTimeOffset(_now));
            return ready.Task;
        }, (_, _) => { }, () => _now);
        var running = scheduler.TickAsync();
        await scheduler.TickAsync();
        var claimed = Assert.Single(_store.GetAllSnapshot());
        Assert.Equal(ScheduledRecordState.Starting, claimed.State);
        Assert.False(_store.Remove(claimed.Id));
        Assert.False(_store.TryAddOrUpdate(TaskAt(_start), out _));
        ready.SetResult(null);
        await running;
        Assert.Empty(Reload().GetAllSnapshot());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredBeforeOrDuringPlayback_PreservesFailureAndSkipsRecording(bool before)
    {
        var plays = 0;
        var starts = 0;
        if (before) _now = _start.AddMinutes(10);
        var scheduler = new ScheduledRecordingCoordinator(_store, _ =>
        {
            plays++;
            _now = _start.AddMinutes(10);
            return Task.FromResult(true);
        }, _ => { starts++; return Task.FromResult<string?>(null); }, (_, _) => { }, () => _now);
        await scheduler.TickAsync();
        Assert.Equal(before ? 0 : 1, plays);
        Assert.Equal(0, starts);
        Assert.Equal(ScheduledRecordState.Failed, Assert.Single(Reload().GetAllSnapshot()).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LockedAfterClaim_ReplaysOnlyThisAttemptOnRestart(bool success)
    {
        var task = _store.PopNextDue(_now)!;
        using (File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(success ? _store.CompleteStarted(task) : _store.MarkFailed(task, "开录时磁盘不足", _now));
            Assert.Null(_store.PopNextDue(_now));
        }
        var saved = Reload().GetAllSnapshot();
        if (success)
            Assert.Empty(saved);
        else
        {
            var failed = Assert.Single(saved);
            Assert.Equal(ScheduledRecordState.Failed, failed.State);
            Assert.Equal("开录时磁盘不足", failed.LastFailureReason);
        }
        Assert.False(File.Exists(_path + ".outcome.json"));
    }

    [Fact]
    public void CrashDuringLaunch_RetainsFailureInsteadOfLaunchingTwice()
    {
        var claimed = _store.PopNextDue(_now)!;
        var restarted = Reload();
        var failed = Assert.Single(restarted.GetAllSnapshot());
        Assert.Equal(claimed.Id, failed.Id);
        Assert.Equal(ScheduledRecordState.Failed, failed.State);
        Assert.Contains("中断", failed.LastFailureReason);
        Assert.Null(restarted.PopNextDue(_now));
    }

    [Fact]
    public void ManualTimer_ConsumesPresetOnceAndChangesRelativeToNow()
    {
        var timer = new RecordingStopTimer();
        timer.SetManual(15, null);
        timer.StartManual();
        Assert.Equal(TimeSpan.FromMinutes(15), timer.Duration);
        timer.SetManual(15, TimeSpan.FromMinutes(20));
        Assert.Equal(TimeSpan.FromMinutes(14), timer.Remaining(TimeSpan.FromMinutes(21), _now));
        timer.SetManual(0, TimeSpan.FromMinutes(22));
        Assert.Null(timer.Remaining(TimeSpan.FromMinutes(23), _now));
        timer.Clear();
        timer.StartManual();
        Assert.Null(timer.Duration);
    }

    [Fact]
    public void ScheduledTimer_KeepsDeadlineEvenWhenElapsedClockStops()
    {
        var timer = new RecordingStopTimer();
        timer.SetSchedule(_now.AddMinutes(10), TimeSpan.FromMinutes(10));
        timer.SetManual(0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, timer.Remaining(TimeSpan.Zero, _now.AddMinutes(10)));
        timer.Clear();
        Assert.Null(timer.PlannedEndUtc);
        timer.SetManual(30, null);
        timer.StartManual();
        Assert.Equal(TimeSpan.FromMinutes(30), timer.Duration);
    }

    [Fact]
    public void Resume_UsesAbsoluteDeadlineAcrossOffsetChange()
    {
        var start = new DateTimeOffset(2026, 11, 1, 1, 45, 0, TimeSpan.FromHours(-4));
        var session = new RecordingSessionState { PlannedEndUtc = start.AddMinutes(45).ToUniversalTime() };
        var later = new DateTimeOffset(2026, 11, 1, 1, 15, 0, TimeSpan.FromHours(-5));
        Assert.Equal(TimeSpan.FromMinutes(15), session.GetRemainingPlannedDuration(later));
        Assert.Null(session.GetRemainingPlannedDuration(later.AddMinutes(15)));
    }
}
