namespace IptvDesktop.Models;

/// <summary>跨启动保留的用户设置（音量等），存于缓存目录 settings.json。</summary>
public sealed class AppSettings
{
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; }
    /// <summary>内置主题 id：light / dark / black。</summary>
    public string ThemeId { get; set; } = "light";
    /// <summary>自定义主题文件名（相对 themes\ 或绝对路径）；非空时优先于 ThemeId。</summary>
    public string? ThemeFile { get; set; }
    /// <summary>是否已弹过首次测活引导（避免每次启动都提示）。</summary>
    public bool FirstScanPrompted { get; set; }
    /// <summary>测活并发数与超时秒数（用户可调，重启后保留）。</summary>
    public int CheckConcurrency { get; set; } = 16;
    public int CheckTimeoutSeconds { get; set; } = 6;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
