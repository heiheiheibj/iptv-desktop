using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>管理预约定时录制任务的持久化、时间校验与到点调度队列。</summary>
public sealed class ScheduledRecordStore
{
    private const string FileName = "scheduled-records.json";
    private readonly object _gate = new();
    private readonly List<ScheduledRecordTask> _tasks = new();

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
        var list = CacheStore.ReadJson<List<ScheduledRecordTask>>(FileName) ?? new List<ScheduledRecordTask>();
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

    public void AddOrUpdate(ScheduledRecordTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        task.DurationMinutes = Math.Clamp(task.DurationMinutes, 1, 600);
        lock (_gate)
        {
            var idx = _tasks.FindIndex(t => string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                _tasks[idx] = task;
            else
                _tasks.Add(task);
            _tasks.Sort((a, b) => a.StartAtLocal.CompareTo(b.StartAtLocal));
            SaveLocked();
        }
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
            SaveLocked();
            return first;
        }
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

    private void SaveLocked() => CacheStore.WriteJson(FileName, _tasks);
}
