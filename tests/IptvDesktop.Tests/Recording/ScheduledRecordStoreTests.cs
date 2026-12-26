using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public sealed class ScheduledRecordStoreTests
{
    [Fact]
    public void FailedSave_DoesNotAddEditOrRemoveScheduledTasks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iptv-schedule-{Guid.NewGuid():N}.json");
        var now = new DateTime(2026, 12, 1, 12, 0, 0);
        try
        {
            var store = new ScheduledRecordStore(path);
            var original = new ScheduledRecordTask
            {
                StartAtLocal = now.AddHours(1),
                DurationMinutes = 30,
                Channel = new Channel { Url = "https://example.test/live" }
            };
            store.AddOrUpdate(original);
            // Windows 文件共享锁禁止替换目标文件，模拟写入失败。
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                original.DurationMinutes = 42;
                Assert.False(store.TryAddOrUpdate(original, out var conflict));
                Assert.Null(conflict);
                var other = new ScheduledRecordTask { StartAtLocal = now.AddHours(3), Channel = original.Channel };
                Assert.False(store.TryAddOrUpdate(other, out conflict));
                Assert.Null(conflict);
                Assert.False(store.Remove(original.Id));
                Assert.Equal(30, Assert.Single(store.GetAllSnapshot()).DurationMinutes);
            }
            store.Load(now);
            Assert.Equal(30, Assert.Single(store.GetAllSnapshot()).DurationMinutes);
            Assert.True(store.Remove(original.Id));
            Assert.Empty(store.GetAllSnapshot());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PopNextDue_FailedSave_KeepsTaskForRetry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iptv-schedule-{Guid.NewGuid():N}.json");
        var now = new DateTime(2026, 12, 1, 12, 0, 0);
        try
        {
            var store = new ScheduledRecordStore(path);
            var task = new ScheduledRecordTask
            {
                StartAtLocal = now.AddMinutes(-1),
                DurationMinutes = 15,
                Channel = new Channel { Name = "测试频道", Url = "https://example.test/live" }
            };
            store.AddOrUpdate(task);

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Null(store.PopNextDue(now));
                var kept = Assert.Single(store.GetAllSnapshot());
                Assert.Equal(task.Id, kept.Id);
            }

            var popped = store.PopNextDue(now);
            Assert.NotNull(popped);
            Assert.Equal(ScheduledRecordState.Starting, Assert.Single(store.GetAllSnapshot()).State);
            Assert.True(store.CompleteStarted(popped!));
            Assert.Empty(store.GetAllSnapshot());
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Load_MissedTask_IsRetainedAndMarkedFailed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iptv-schedule-{Guid.NewGuid():N}.json");
        var now = new DateTime(2026, 12, 1, 12, 0, 0);
        try
        {
            var original = new ScheduledRecordTask
            {
                StartAtLocal = now.AddHours(-2),
                DurationMinutes = 30,
                Channel = new Channel { Name = "错过频道", Url = "https://example.test/live" }
            };
            Assert.True(CacheStore.TryWriteJson(path, new List<ScheduledRecordTask> { original }));

            var store = new ScheduledRecordStore(path);
            store.Load(now);

            var kept = Assert.Single(store.GetAllSnapshot());
            Assert.Equal(ScheduledRecordState.Failed, kept.State);
            Assert.Equal("应用未运行期间错过预约", kept.LastFailureReason);
            Assert.NotNull(kept.LastFailureAtLocal);
            Assert.Null(store.PopNextDue(now));

            var persisted = CacheStore.ReadJson<List<ScheduledRecordTask>>(path);
            Assert.Equal(ScheduledRecordState.Failed, Assert.Single(persisted!).State);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Load_WakeupDuringRecordingWindow_KeepsTaskPending()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iptv-schedule-{Guid.NewGuid():N}.json");
        var now = new DateTime(2026, 12, 1, 12, 30, 0);
        try
        {
            var original = new ScheduledRecordTask
            {
                StartAtLocal = now.AddMinutes(-20),
                DurationMinutes = 60,
                Channel = new Channel { Name = "跨唤醒频道", Url = "https://example.test/live" }
            };
            Assert.True(CacheStore.TryWriteJson(path, new List<ScheduledRecordTask> { original }));

            var store = new ScheduledRecordStore(path);
            store.Load(now);

            var kept = Assert.Single(store.GetAllSnapshot());
            Assert.Equal(ScheduledRecordState.Pending, kept.State);
            var popped = store.PopNextDue(now);
            Assert.NotNull(popped);
            Assert.Equal(original.Id, popped!.Id);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void MarkFailed_AndRequeue_PersistFailureAuditAndRetryState()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iptv-schedule-{Guid.NewGuid():N}.json");
        var now = new DateTime(2026, 12, 1, 12, 0, 0);
        try
        {
            var store = new ScheduledRecordStore(path);
            var task = new ScheduledRecordTask
            {
                StartAtLocal = now.AddMinutes(-1),
                DurationMinutes = 15,
                Channel = new Channel { Name = "重试频道", Url = "https://example.test/live" }
            };
            store.AddOrUpdate(task);

            Assert.True(store.MarkFailed(task, "播放失败", now));
            var failed = Assert.Single(store.GetAllSnapshot());
            Assert.Equal(ScheduledRecordState.Failed, failed.State);
            Assert.Equal(1, failed.FailureCount);
            Assert.Equal("播放失败", failed.LastFailureReason);
            Assert.Null(store.PopNextDue(now.AddMinutes(1)));

            Assert.True(store.TryRequeueAfterFailure(failed, now.AddMinutes(2), "再次播放失败", out var conflict));
            Assert.Null(conflict);
            var retry = Assert.Single(store.GetAllSnapshot());
            Assert.Equal(ScheduledRecordState.Pending, retry.State);
            Assert.Equal(2, retry.FailureCount);
            Assert.Equal("再次播放失败", retry.LastFailureReason);
            var popped = store.PopNextDue(now.AddMinutes(3));
            Assert.NotNull(popped);
            Assert.Equal(task.Id, popped!.Id);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
