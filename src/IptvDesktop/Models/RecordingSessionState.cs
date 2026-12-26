using System.Security.Cryptography;
using System.Text;

namespace IptvDesktop.Models;

public enum RecordingSessionStatus
{
    Recording = 0,
    Interrupted = 1,
    Finalizing = 2,
    Completed = 3,
    Discarded = 4
}

/// <summary>断点续录会话账本。存于录像目录下的 .iptv-session-{guid}/state.json。</summary>
public sealed class RecordingSessionState
{
    public int SchemaVersion { get; set; } = 2;
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>完整频道快照：续录直接复用，不反查片源目录（改源/临时 M3U 后仍可续录）。</summary>
    public Channel Channel { get; set; } = new();

    public string ChannelKey { get; set; } = string.Empty;
    public DateTime StartedAtLocal { get; set; }
    public string FinalPath { get; set; } = string.Empty;
    public RecordingSessionStatus Status { get; set; } = RecordingSessionStatus.Recording;
    public List<RecordingSegmentInfo> Segments { get; set; } = new();

    /// <summary>来源定时任务 Id，仅用于展示/审计。</summary>
    public string? ScheduledTaskId { get; set; }

    /// <summary>定时任务计划总时长（分钟）；续录时据此扣除已录时长重建剩余定时停录。</summary>
    public int? PlannedDurationMinutes { get; set; }
    public DateTimeOffset? PlannedEndUtc { get; set; }

    /// <summary>可执行动作：仅"续录且用户显式勾选"时保持非 None，其余决策分支一律清零。</summary>
    public ScheduledPostAction PostAction { get; set; }

    /// <summary>只读来源字段：供恢复弹窗显示原定动作文案，永不执行。</summary>
    public ScheduledPostAction OriginalPostAction { get; set; }

    public DateTime UpdatedAtLocal { get; set; }

    /// <summary>用户决策时唯一改写可执行动作的位置：勾选续录时从只读来源重建，否则清零。</summary>
    public void ApplyResumeDecision(bool preservePostAction)
        => PostAction = preservePostAction ? OriginalPostAction : ScheduledPostAction.None;

    /// <summary>续录时应恢复的剩余定时时长；无计划时长或已录满时返回 null。</summary>
    public TimeSpan? GetRemainingPlannedDuration(DateTimeOffset? now = null)
    {
        if (PlannedEndUtc is { } end)
        {
            var left = end - (now ?? DateTimeOffset.UtcNow);
            return left > TimeSpan.Zero ? left : null;
        }
        if (PlannedDurationMinutes is not > 0)
            return null;
        var recordedMs = Segments.Sum(s => Math.Max(0L, s.VideoDurationMs));
        var remaining = TimeSpan.FromMinutes(PlannedDurationMinutes.Value) - TimeSpan.FromMilliseconds(recordedMs);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    public static string ComputeChannelKey(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var headers = channel.Headers is { Count: > 0 }
            ? string.Join(";", channel.Headers.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                .Select(k => $"{k.Key}={k.Value}"))
            : string.Empty;
        var raw = $"{channel.Url.Trim()}\n{headers}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }
}

public sealed class RecordingSegmentInfo
{
    public string File { get; set; } = string.Empty;
    public string? Srt { get; set; }
    public long Bytes { get; set; }
    public long PlayingOffsetMs { get; set; }
    public long WallDurationMs { get; set; }
    public long VideoDurationMs { get; set; }

    /// <summary>TS 首/末 PTS（90kHz，33-bit）；为 null 表示未解析到。</summary>
    public long? PtsStart { get; set; }
    public long? PtsEnd { get; set; }

    /// <summary>"TS" 表示 PTS 有效；"Fallback" 表示用了墙钟回退。</summary>
    public string PtsSource { get; set; } = "Fallback";

    public string SrtPath(string sessionDir) => Path.Combine(sessionDir, Srt ?? Path.ChangeExtension(File, ".srt"));
}
