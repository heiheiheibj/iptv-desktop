using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>管理预约定时录制任务的持久化、时间区间冲突检查与到点调度队列。</summary>
public sealed class ScheduledRecordStore
{
    private const string DefaultFileName = "scheduled-records.json";
    private readonly string _fileName;
    private readonly object _gate = new();
    private List<ScheduledRecordTask> _tasks = new();
    private DateTimeOffset _lastPopPersistWarningUtc;

    private bool _needsFlush;
    private string RecoveryFile => _fileName + ".outcome.json";
    private sealed record Outcome(string AttemptId, ScheduledRecordTask? Replacement);

    public ScheduledRecordStore() : this(DefaultFileName) { }

    internal ScheduledRecordStore(string fileName)
    {
        _fileName = string.IsNullOrWhiteSpace(fileName) ? DefaultFileName : fileName;
    }

    public IReadOnlyList<ScheduledRecordTask> GetAllSnapshot()
    {
        lock (_gate)
            return _tasks.Select(CopyTask).ToList();
    }

    public int Count
    {
        get
        {
            lock (_gate) return _tasks.Count;
        }
    }

    public void Load(DateTime? nowLocal = null)
    {
        var list = CacheStore.ReadJson<List<ScheduledRecordTask>>(_fileName) ?? new List<ScheduledRecordTask>();
        var now = nowLocal ?? DateTime.Now;
        var outcome = CacheStore.ReadJson<Outcome>(RecoveryFile);
        lock (_gate)
        {
            _tasks.Clear();
            _needsFlush = false;
            foreach (var entry in list)
            {
                if (entry?.Channel is null || string.IsNullOrWhiteSpace(entry.Channel.Url))
                    continue;
                var t = CopyTask(entry);
                if (t.State == ScheduledRecordState.Starting)
                {
                    _needsFlush = true;
                    if (outcome is not null && outcome.AttemptId == t.AttemptId)
                    {
                        if (outcome.Replacement is null)
                            continue;
                        t = outcome.Replacement;
                    }
                    else
                    {
                        SetFailure(t, "上次启动录制时程序中断，未确认开录", now, null);
                    }
                }
                if (t.IsPending && new DateTimeOffset(now) >= t.PlannedEndUtc)
                {
                    if (t.FailureCount == 0)
                        SetFailure(t, "应用未运行期间错过预约", now, null);
                    else
                    {
                        t.State = ScheduledRecordState.Failed;
                        t.NextAttemptUtc = null;
                    }
                    _needsFlush = true;
                }
                _tasks.Add(t);
            }
            _tasks.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            FlushPending();
        }
    }

    public ScheduledRecordTask? FindOverlappingTask(ScheduledRecordTask candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_gate)
            return FindOverlappingTaskLocked(candidate);
    }

    /// <summary>返回 false 且无冲突任务时表示保存失败，原队列保持不变。</summary>
    public bool TryAddOrUpdate(ScheduledRecordTask task, out ScheduledRecordTask? conflictingTask)
    {
        ArgumentNullException.ThrowIfNull(task);
        task = CopyTask(task);
        lock (_gate)
        {
            conflictingTask = _tasks.FirstOrDefault(t => t.State == ScheduledRecordState.Starting &&
                string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase)) is { } busy
                ? CopyTask(busy) : FindOverlappingTaskLocked(task);
            if (conflictingTask is not null)
                return false;

            var updated = _tasks.Where(t => !string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            updated.Add(task);
            updated.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            return TryCommitLocked(updated);
        }
    }

    public void AddOrUpdate(ScheduledRecordTask task)
    {
        if (TryAddOrUpdate(task, out var conflict))
            return;
        if (conflict is not null)
            throw new InvalidOperationException($"定时任务时间段与现有任务冲突：{conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm}）");
        throw new IOException("定时任务保存失败，请检查缓存目录权限和磁盘空间。");
    }

    public bool Remove(string taskId)
    {
        lock (_gate)
        {
            var updated = _tasks.Where(t => t.State == ScheduledRecordState.Starting || !string.Equals(t.Id, taskId, StringComparison.OrdinalIgnoreCase)).ToList();
            return updated.Count != _tasks.Count && TryCommitLocked(updated);
        }
    }

    /// <summary>先持久化 Starting，确认开录才删除。失败与重试均更新同一条预约。</summary>
    public ScheduledRecordTask? PopNextDue(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!FlushPending() || _tasks.Any(t => t.State == ScheduledRecordState.Starting))
                return null;
            var index = _tasks.FindIndex(t => t.IsPending && t.StartUtc <= now &&
                (t.NextAttemptUtc is null || t.NextAttemptUtc <= now));
            if (index < 0)
                return null;

            var updated = _tasks.ToList();
            var task = updated[index] = CopyTask(_tasks[index]);
            task.State = ScheduledRecordState.Starting;
            task.AttemptId = Guid.NewGuid().ToString("N");
            task.NextAttemptUtc = null;
            if (!TryCommitLocked(updated))
            {
                WarnPersistFailure();
                return null;
            }
            return CopyTask(task);
        }
    }

    public bool CompleteStarted(ScheduledRecordTask task) => Finish(task, null);

    public bool MarkFailed(ScheduledRecordTask task, string reason, DateTime? failedAtLocal = null)
    {
        var failed = CopyTask(task);
        SetFailure(failed, reason, failedAtLocal ?? DateTime.Now, null);
        return Finish(task, failed);
    }

    public bool TryRequeueAfterFailure(ScheduledRecordTask task, DateTimeOffset nextAttempt,
        string reason, out ScheduledRecordTask? conflictingTask, DateTime? failedAtLocal = null)
    {
        lock (_gate)
        {
            conflictingTask = FindOverlappingTaskLocked(task);
            if (conflictingTask is not null || nextAttempt >= task.PlannedEndUtc)
                return false;
            var retry = CopyTask(task);
            SetFailure(retry, reason, failedAtLocal ?? DateTime.Now, nextAttempt.ToUniversalTime());
            return Finish(task, retry);
        }
    }

    private static void SetFailure(ScheduledRecordTask task, string reason, DateTime when, DateTimeOffset? retry)
    {
        task.State = retry.HasValue ? ScheduledRecordState.Pending : ScheduledRecordState.Failed;
        task.NextAttemptUtc = retry;
        task.AttemptId = null;
        task.FailureCount++;
        task.LastFailureAtLocal = when;
        task.LastFailureReason = string.IsNullOrWhiteSpace(reason) ? "预约执行失败" : reason.Trim();
    }

    private bool Finish(ScheduledRecordTask task, ScheduledRecordTask? replacement)
    {
        lock (_gate)
        {
            var index = _tasks.FindIndex(t => t.Id == task.Id && t.AttemptId == task.AttemptId && t.State == task.State);
            if (index < 0 || (replacement is null && task.State != ScheduledRecordState.Starting))
                return false;
            var updated = _tasks.ToList();
            if (replacement is null)
                updated.RemoveAt(index);
            else
                updated[index] = replacement;
            if (TryCommitLocked(updated))
                return true;
            if (task.AttemptId is null)
                return false;

            // 目标文件可能在异步启动期间被占用。保留内存结果，并用本次尝试的 ID 防止重放旧回执。
            _tasks = updated;
            _needsFlush = true;
            WarnPersistFailure();
            return CacheStore.TryWriteJson(RecoveryFile, new Outcome(task.AttemptId, replacement));
        }
    }

    public bool FlushPending()
    {
        lock (_gate)
        {
            if (!_needsFlush || TryCommitLocked(_tasks))
                return true;
            WarnPersistFailure();
            return false;
        }
    }

    private void WarnPersistFailure()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastPopPersistWarningUtc < TimeSpan.FromSeconds(30))
            return;
        _lastPopPersistWarningUtc = now;
        AppLog.Warn("[Schedule] 无法写入预约队列，已保留任务状态，稍后重试。");
    }

    private ScheduledRecordTask? FindOverlappingTaskLocked(ScheduledRecordTask candidate)
    {
        var candidateStart = candidate.StartUtc;
        var candidateEnd = candidate.PlannedEndUtc;

        foreach (var existing in _tasks)
        {
            if (existing.State == ScheduledRecordState.Failed)
                continue;
            if (string.Equals(existing.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            var existingStart = existing.StartUtc;
            var existingEnd = existing.PlannedEndUtc;
            if (candidateStart < existingEnd && existingStart < candidateEnd)
                return CopyTask(existing);
        }
        return null;
    }

    public static bool TryValidateStartTime(DateTime startAtLocal, DateTime nowLocal, out string error)
    {
        if (TimeZoneInfo.Local.IsInvalidTime(startAtLocal))
        {
            error = "所选时间因夏令时切换不存在，请重新选择。";
            return false;
        }
        if (new DateTimeOffset(startAtLocal) <= new DateTimeOffset(nowLocal))
        {
            error = "开始时间必须比当前时间晚，请重新选择将来的时间。";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private bool TryCommitLocked(List<ScheduledRecordTask> updated)
    {
        if (!CacheStore.TryWriteJson(_fileName, updated))
            return false;
        _tasks = updated;
        if (_needsFlush)
        {
            _needsFlush = false;
            try { File.Delete(CacheStore.PathFor(RecoveryFile)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return true;
    }

    private static ScheduledRecordTask CopyTask(ScheduledRecordTask task) => new()
    {
        Id = task.Id,
        Channel = task.Channel,
        StartAtLocal = task.StartAtLocal,
        DurationMinutes = Math.Clamp(task.DurationMinutes, 1, 600),
        PostAction = task.PostAction,
        State = task.State,
        NextAttemptUtc = task.NextAttemptUtc,
        AttemptId = task.AttemptId,
        FailureCount = Math.Max(0, task.FailureCount),
        LastFailureAtLocal = task.LastFailureAtLocal,
        LastFailureReason = task.LastFailureReason ?? string.Empty
    };
}
