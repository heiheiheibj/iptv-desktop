namespace IptvDesktop.Models;

public enum CheckStatus
{
    Unknown,
    Online,
    HttpError,
    Timeout,
    NetworkError,
    InvalidUrl,
    InvalidContent
}

/// <summary>时移能力证据等级。语义由 v0.4 开发文档第 4、8、9 节定义。</summary>
public enum TimeShiftStatus
{
    Unknown,
    NotApplicable,
    No,
    Possible,
    Limited,
    Yes,
    Vod
}

/// <summary>结构化时移证据：判定规则只读取这里的事实，不重新解释 manifest。</summary>
public sealed class TimeShiftEvidence
{
    public string Protocol { get; set; } = "none";
    public List<string> Features { get; set; } = new();
    public bool HasDvrUrlHint { get; set; }
    public bool HasTimeParameterHint { get; set; }
    public long? DeclaredWindowSeconds { get; set; }
    public long? VerifiedWindowSeconds { get; set; }
    public long? WindowSeconds { get; set; }
    public bool HistoricalPlaylistConfirmed { get; set; }
    public bool HistoricalSegmentVerified { get; set; }
    public bool ManifestReadTruncated { get; set; }
    public string Summary { get; set; } = string.Empty;

    public void AddFeature(string feature)
    {
        if (!Features.Contains(feature, StringComparer.Ordinal))
            Features.Add(feature);
    }

    public void Finish()
    {
        WindowSeconds = DeclaredWindowSeconds;
        Summary = Features.Count == 0 ? Protocol : string.Join(",", Features);
    }
}

public sealed class CheckResult
{
    private TimeShiftEvidence? _timeShiftEvidence = new();

    public CheckStatus Status { get; set; } = CheckStatus.Unknown;
    public long LatencyMs { get; set; }
    public int? HttpCode { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public TimeShiftStatus TimeShiftStatus { get; set; } = TimeShiftStatus.Unknown;
    public long? TimeShiftWindowSeconds { get; set; }
    public TimeShiftEvidence TimeShiftEvidence
    {
        get => _timeShiftEvidence ??= new();
        set => _timeShiftEvidence = value ?? new();
    }
    public DateTimeOffset? TimeShiftCheckedAtUtc { get; set; }

    public bool IsOnline => Status == CheckStatus.Online;

    public bool IsFresh(TimeSpan ttl) => DateTimeOffset.UtcNow - CheckedAtUtc <= ttl;

    public string StatusText => Status switch
    {
        CheckStatus.Online => "在线",
        CheckStatus.HttpError => $"HTTP {HttpCode}",
        CheckStatus.InvalidContent => "内容无效",
        CheckStatus.Timeout => "超时",
        CheckStatus.NetworkError => "网络错误",
        CheckStatus.InvalidUrl => "地址无效",
        _ => "未检测"
    };

    public string TimeShiftText => TimeShiftStatus switch
    {
        TimeShiftStatus.NotApplicable => "不适用",
        TimeShiftStatus.No => "未检测到时移",
        TimeShiftStatus.Possible => "疑似时移（未证实）",
        TimeShiftStatus.Limited => $"有限时移证据（约 {FormatWindow(TimeShiftWindowSeconds)}，历史媒体未验证）",
        TimeShiftStatus.Yes => $"已验证历史媒体可访问（约 {FormatWindow(TimeShiftWindowSeconds)}）",
        TimeShiftStatus.Vod => TimeShiftEvidence.Protocol == "dash" ? "静态播放列表（非动态）" : "点播",
        _ => "未确认时移"
    };

    private static string FormatWindow(long? seconds)
    {
        if (seconds is not > 0)
            return "-";
        var value = seconds.Value;
        if (value >= 3600)
            return value % 3600 == 0 ? $"{value / 3600} 小时" : $"{value / 3600.0:0.0} 小时";
        return $"{value / 60} 分钟";
    }
}
