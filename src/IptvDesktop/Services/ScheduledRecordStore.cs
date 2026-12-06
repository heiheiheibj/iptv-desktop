using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>管理预约定时录制任务的持久化、时间区间冲突检查与到点调度队列。</summary>
public sealed class ScheduledRecordStore
{
    private const string DefaultFileName = "scheduled-records.json";
    private readonly string _fileName;
    private readonly object _gate = new();
    private readonly List<ScheduledRecordTask> _tasks = new();

    public ScheduledRecordStore() : this(DefaultFileName) { }

    internal ScheduledRecordStore(string fileName)
    {
        _fileName = string.IsNullOrWhiteSpace(fileName) ? DefaultFileName : fileName;
    }

    public IReadOnlyList<ScheduledRecordTask> GetAllSnapshot()
    {
        lock (_gate)
            return _tasks.OrderBy(t => t.StartAtLocal).ToList();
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
        var cutoff = (nowLocal ?? DateTime.Now).AddMinutes(-1);
        lock (_gate)
        {
            _tasks.Clear();
            foreach (var t in list)
            {
                if (t is null || t.Channel is null || string.IsNullOrWhiteSpace(t.Channel.Url))
                    continue;
                if (t.StartAtLocal < cutoff)
                    continue;
                t.DurationMinutes = Math.Clamp(t.DurationMinutes, 1, 600);
                _tasks.Add(t);
            }
            _tasks.Sort((a, b) => a.StartAtLocal.CompareTo(b.StartAtLocal));
        }
    }

    public ScheduledRecordTask? FindOverlappingTask(ScheduledRecordTask candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_gate)
            return FindOverlappingTaskLocked(candidate);
    }

    public bool TryAddOrUpdate(ScheduledRecordTask task, out ScheduledRecordTask? conflictingTask)
    {
        ArgumentNullException.ThrowIfNull(task);
        task.DurationMinutes = Math.Clamp(task.DurationMinutes, 1, 600);
        lock (_gate)
        {
            conflictingTask = FindOverlappingTaskLocked(task);
            if (conflictingTask is not null)
                return false;

            var idx = _tasks.FindIndex(t => string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                _tasks[idx] = task;
            else
                _tasks.Add(task);
            _tasks.Sort((a, b) => a.StartAtLocal.CompareTo(b.StartAtLocal));
            SaveLocked();
            return true;
        }
    }

    public void AddOrUpdate(ScheduledRecordTask task)
    {
        if (!TryAddOrUpdate(task, out var conflict) && conflict is not null)
            throw new InvalidOperationException($"定时任务时间段与现有任务冲突：{conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm}）");
    }

    public bool Remove(string taskId)
    {
        lock (_gate)
        {
            var removed = _tasks.RemoveAll(t => string.Equals(t.Id, taskId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                SaveLocked();
            return removed;
        }
    }

    public ScheduledRecordTask? PopNextDue(DateTime nowLocal)
    {
        lock (_gate)
        {
            if (_tasks.Count == 0)
                return null;

            _tasks.Sort((a, b) => a.StartAtLocal.CompareTo(b.StartAtLocal));
            var first = _tasks[0];
            if (first.StartAtLocal > nowLocal)
                return null;

            _tasks.RemoveAt(0);
            if (!SaveLocked())
                AppLog.Warn($"[Schedule] 定时录制任务 {first.Id}（{first.Channel.Name}）已出队执行，但持久化更新失败。");
            return first;
        }
    }

    private ScheduledRecordTask? FindOverlappingTaskLocked(ScheduledRecordTask candidate)
    {
        var candidateDuration = Math.Clamp(candidate.DurationMinutes, 1, 600);
        var candidateStart = candidate.StartAtLocal;
        var candidateEnd = candidateStart.AddMinutes(candidateDuration);

        foreach (var existing in _tasks)
        {
            if (string.Equals(existing.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            var existingStart = existing.StartAtLocal;
            var existingEnd = existingStart.AddMinutes(Math.Clamp(existing.DurationMinutes, 1, 600));
            if (candidateStart < existingEnd && existingStart < candidateEnd)
                return existing;
        }
        return null;
    }

    public static bool TryValidateStartTime(DateTime startAtLocal, DateTime nowLocal, out string error)
    {
        if (startAtLocal <= nowLocal)
        {
            error = "开始时间必须比当前时间晚，请重新选择将来的时间。";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private bool SaveLocked() => CacheStore.TryWriteJson(_fileName, _tasks);
}
