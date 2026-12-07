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
    /// <summary>是否已执行过首次启动字幕与硬件（GPU/CPU/Ollama）自检。</summary>
    public bool FirstSubtitleCheckDone { get; set; }
    /// <summary>直播流网络缓冲时长（毫秒），默认 3000ms（3秒）抗网络抖动。</summary>
    public int NetworkCachingMs { get; set; } = 3000;
    /// <summary>自定义录像保存目录；为空时默认保存到「系统视频\IPTV录像」。</summary>
    public string RecordingDirectory { get; set; } = string.Empty;
    /// <summary>曾经使用过的录像目录，切换目录后仍能扫描到旧目录下的中断会话。</summary>
    public List<string> RecordingDirectoryHistory { get; set; } = new();
    /// <summary>录像结束后是否尝试使用本机 FFmpeg 无损转存为 MP4。</summary>
    public bool RecordConvertToMp4 { get; set; }
    /// <summary>上次播放的频道 Key（用于启动自动续播）。</summary>
    public string LastChannelKey { get; set; } = string.Empty;
    /// <summary>启动时是否自动续播上次观看的频道。</summary>
    public bool AutoResumeLastChannel { get; set; } = true;
    /// <summary>上次关闭时的窗口边界（X/Y/宽/高），空串表示未记忆（居中默认）。</summary>
    public string WindowBounds { get; set; } = string.Empty;
    /// <summary>上次关闭时的窗口状态（FormWindowState 的 int 值）。</summary>
    public int WindowStateSaved { get; set; } = (int)FormWindowState.Normal;
    /// <summary>启动时是否静默检查 GitHub 新版本。</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>用户选择跳过提示的版本号（如 "1.12.7"）。</summary>
    public string SkippedUpdateVersion { get; set; } = string.Empty;

    /// <summary>EPG Flask API 基址；普通客户端只使用 read Key。</summary>
    public string EpgApiBaseUrl { get; set; } = "https://iptvepg.8x86.com";
    /// <summary>EPG API Key（DPAPI 加密保存；历史明文值在读取时迁移）。</summary>
    public string EpgApiKey { get; set; } = string.Empty;
    /// <summary>是否启用 EPG API 请求；Key 为空时不发送任何请求。</summary>
    public bool EpgApiEnabled { get; set; } = true;

    /// <summary>是否在线测活后顺带做时移初筛。</summary>
    public bool TimeShiftProbeEnabled { get; set; } = true;
    /// <summary>是否允许时移探测访问 RFC1918 私有网段；默认禁止，局域网源需显式开启。</summary>
    public bool TimeShiftAllowPrivateNetworks { get; set; }
    /// <summary>
    /// 历史播放列表 URL 模板；只有明确配置时才发起历史请求。支持 {start}/{end}（ISO8601 UTC）、
    /// {startUnix}/{endUnix}（Unix 秒）、{startCompact}/{endCompact}（yyyyMMddHHmmss）。
    /// </summary>
    public string TimeShiftHistoryUrlTemplate { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
