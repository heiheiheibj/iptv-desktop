using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.Controllers;

/// <summary>逐个领取到期任务，在原预约窗口内确认起播和开录。时钟与播放器均可替换。</summary>
internal sealed class ScheduledRecordingCoordinator(
    ScheduledRecordStore store,
    Func<Channel, Task<bool>> play,
    Func<ScheduledRecordTask, Task<string?>> startRecording,
    Action<string, AppStatusSeverity> report,
    Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private ScheduledRecordTask? _active;
    private TaskCompletionSource<string?>? _playback;
    private bool _closed;

    public event Action? Changed;
    public bool IsLaunching => _active is not null;

    public bool HasDueRecording()
    {
        var now = _now();
        return IsLaunching || store.GetAllSnapshot().Any(t => t.IsPending && t.StartUtc <= now && now < t.PlannedEndUtc);
    }

    public void PlaybackOutcome(Channel channel, string? error)
    {
        if (ReferenceEquals(channel, _active?.Channel))
            _playback?.TrySetResult(error);
    }

    public void Close()
    {
        _closed = true;
        _playback?.TrySetResult("程序关闭");
        if (_active is { } task)
            store.MarkFailed(task, "程序关闭，未确认开录", _now().LocalDateTime);
        store.FlushPending();
    }

    public async Task TickAsync()
    {
        if (_closed || IsLaunching || store.PopNextDue(_now()) is not { } task)
            return;
        _active = task;
        try
        {
            string? failure;
            try
            {
                Changed?.Invoke();
                failure = await LaunchAsync(task);
            }
            catch (Exception ex)
            {
                failure = $"预约启动失败：{ex.Message}";
            }
            if (_closed)
                return;
            if (failure is null)
            {
                if (!store.CompleteStarted(task))
                    report("已开始录像，但预约状态写入失败，正在重试保存", AppStatusSeverity.Warning);
                return;
            }

            var now = _now();
            var retry = now.AddMinutes(1);
            AppLog.Warn($"[Schedule] {task.Id} {failure}");
            if (retry < task.PlannedEndUtc && store.TryRequeueAfterFailure(
                task, retry, failure, out _, now.LocalDateTime))
            {
                report($"{failure} · {task.Channel.Name} 将于 {retry.LocalDateTime:HH:mm:ss} 重试", AppStatusSeverity.Warning);
                return;
            }

            var saved = store.MarkFailed(task, failure, now.LocalDateTime);
            report($"{failure} · {task.Channel.Name}" + (saved ? "，已保留失败记录" : "，写盘失败，正在重试保存"),
                saved ? AppStatusSeverity.Warning : AppStatusSeverity.Error);
        }
        finally
        {
            _playback = null;
            _active = null;
            if (!_closed) Changed?.Invoke();
        }
    }

    private async Task<string?> LaunchAsync(ScheduledRecordTask task)
    {
        if (_now() >= task.PlannedEndUtc)
            return $"已错过预约，计划结束时间 {task.PlannedEndUtc.LocalDateTime:MM-dd HH:mm:ss}";

        report($"定时录制到点启动：{task.Channel.Name}", AppStatusSeverity.Playing);
        _playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!await play(task.Channel))
            return _playback.Task.IsCompletedSuccessfully && _playback.Task.Result is { } detail
                ? $"播放失败：{detail}" : "播放失败，未能打开预约频道";

        // VLC 接受 Play 调用后仍可能异步报错，等到实际起播再开录。
        var remaining = task.PlannedEndUtc - _now();
        if (remaining <= TimeSpan.Zero)
            return "等待播放时已到计划结束时间";
        try
        {
            var error = await _playback.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(30, remaining.TotalSeconds)));
            if (error is not null)
                return $"播放失败：{error}";
        }
        catch (TimeoutException)
        {
            return "播放失败：等待预约频道起播超时";
        }

        if (_closed || _now() >= task.PlannedEndUtc)
            return "等待播放时已到计划结束时间";
        return await startRecording(task);
    }
}
