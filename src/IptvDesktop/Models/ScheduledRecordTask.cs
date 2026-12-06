namespace IptvDesktop.Models;

public enum ScheduledPostAction
{
    None = 0,
    CloseApp = 1,
    ShutdownPc = 2
}

/// <summary>一条预约定时录制任务，存于缓存目录 scheduled-records.json。</summary>
public sealed class ScheduledRecordTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public Channel Channel { get; set; } = new();
    public DateTime StartAtLocal { get; set; }
    public int DurationMinutes { get; set; } = 30;
    public ScheduledPostAction PostAction { get; set; } = ScheduledPostAction.None;

    public static string FormatPostAction(ScheduledPostAction action) => action switch
    {
        ScheduledPostAction.CloseApp => "录完关闭软件",
        ScheduledPostAction.ShutdownPc => "录完关闭电脑",
        _ => "不关闭（保持运行）"
    };
}
