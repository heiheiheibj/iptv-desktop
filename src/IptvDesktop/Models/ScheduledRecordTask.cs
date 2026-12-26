using System.Text.Json.Serialization;

namespace IptvDesktop.Models;

public enum ScheduledPostAction
{
    None = 0,
    CloseApp = 1,
    ShutdownPc = 2
}

public enum ScheduledRecordState
{
    Pending = 0,
    Failed = 1,
    Starting = 2
}

/// <summary>一条预约定时录制任务，存于缓存目录 scheduled-records.json。</summary>
public sealed class ScheduledRecordTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public Channel Channel { get; set; } = new();
    public DateTime StartAtLocal { get; set; }
    public int DurationMinutes { get; set; } = 30;
    public ScheduledPostAction PostAction { get; set; } = ScheduledPostAction.None;
    /// <summary>预约是否仍可自动执行。错过的任务保留为 Failed，避免启动时静默丢失。</summary>
    public ScheduledRecordState State { get; set; } = ScheduledRecordState.Pending;
    public int FailureCount { get; set; }
    public DateTime? LastFailureAtLocal { get; set; }
    public string LastFailureReason { get; set; } = string.Empty;

    public DateTimeOffset? NextAttemptUtc { get; set; }
    public string? AttemptId { get; set; }

    // 先转换为绝对时刻再加实际录制时长，跨午夜和夏令时均使用同一结束点。
    [JsonIgnore]
    public DateTimeOffset StartUtc => new DateTimeOffset(StartAtLocal).ToUniversalTime();
    [JsonIgnore]
    public DateTimeOffset PlannedEndUtc => StartUtc.AddMinutes(Math.Clamp(DurationMinutes, 1, 600));
    [JsonIgnore]
    public bool IsPending => State == ScheduledRecordState.Pending;

    public static string FormatPostAction(ScheduledPostAction action) => action switch
    {
        ScheduledPostAction.CloseApp => "录完关闭软件",
        ScheduledPostAction.ShutdownPc => "录完关闭电脑",
        _ => "不关闭（保持运行）"
    };
}
