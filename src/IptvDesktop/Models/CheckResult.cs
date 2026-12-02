namespace IptvDesktop.Models;

public enum CheckStatus
{
    Unknown,
    Online,
    HttpError,
    Timeout,
    NetworkError,
    InvalidUrl
}

public sealed class CheckResult
{
    public CheckStatus Status { get; set; } = CheckStatus.Unknown;
    public long LatencyMs { get; set; }
    public int? HttpCode { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsOnline => Status == CheckStatus.Online;

    public bool IsFresh(TimeSpan ttl) => DateTimeOffset.UtcNow - CheckedAtUtc <= ttl;

    public string StatusText => Status switch
    {
        CheckStatus.Online => "在线",
        CheckStatus.HttpError => $"HTTP {HttpCode}",
        CheckStatus.Timeout => "超时",
        CheckStatus.NetworkError => "网络错误",
        CheckStatus.InvalidUrl => "地址无效",
        _ => "未检测"
    };
}
