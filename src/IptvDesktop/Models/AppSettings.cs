namespace IptvDesktop.Models;

/// <summary>跨启动保留的用户设置（音量等），存于缓存目录 settings.json。</summary>
public sealed class AppSettings
{
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
