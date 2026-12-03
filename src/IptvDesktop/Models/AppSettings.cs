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
    /// <summary>上次关闭时的窗口边界（X/Y/宽/高），空串表示未记忆（居中默认）。</summary>
    public string WindowBounds { get; set; } = string.Empty;
    /// <summary>上次关闭时的窗口状态（FormWindowState 的 int 值）。</summary>
    public int WindowStateSaved { get; set; } = (int)FormWindowState.Normal;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
