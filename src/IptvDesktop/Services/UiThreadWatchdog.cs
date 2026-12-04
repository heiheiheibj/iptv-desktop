namespace IptvDesktop.Services;

/// <summary>
/// UI 线程看门狗：检测消息循环停摆（白屏无响应）并把现场写入日志。
/// 原理：UI 线程上的 WinForms Timer 每 500ms 打点；后台 Timer 每 1s 检查打点年龄，
/// 超过阈值记 WARN（含停摆时长与上下文描述），恢复时补一条 INFO 便于对时间线。
/// WinForms Timer 依赖消息循环，消息泵被卡死时它必然停摆，与白屏症状一一对应。
/// </summary>
public sealed class UiThreadWatchdog : IDisposable
{
    /// <summary>超过该停摆时长判定为 UI 卡死（毫秒）。</summary>
    private const int FreezeThresholdMs = 3000;

    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly System.Threading.Timer _watchTimer;
    private readonly Func<string>? _context;
    private long _lastUiTickUtcTicks;
    private bool _freezeReported;
    private bool _disposed;

    public UiThreadWatchdog(Func<string>? context = null)
    {
        _context = context;
        _lastUiTickUtcTicks = DateTime.UtcNow.Ticks;
        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += (_, _) => Volatile.Write(ref _lastUiTickUtcTicks, DateTime.UtcNow.Ticks);
        _uiTimer.Start();
        _watchTimer = new System.Threading.Timer(OnWatchTick, null, 1000, 1000);
    }

    private void OnWatchTick(object? state)
    {
        if (_disposed)
            return;
        var stalledMs = (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastUiTickUtcTicks)) / TimeSpan.TicksPerMillisecond;
        if (stalledMs >= FreezeThresholdMs)
        {
            if (_freezeReported)
                return;
            _freezeReported = true;
            var context = _context is null ? string.Empty : $" 上下文：{_context()}";
            AppLog.Warn($"UI 线程停摆 {stalledMs}ms，疑似白屏无响应{context}");
        }
        else if (_freezeReported)
        {
            _freezeReported = false;
            AppLog.Info($"UI 线程恢复响应（停摆约 {stalledMs}ms 后回到消息循环）");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _uiTimer.Dispose();
        _watchTimer.Dispose();
    }
}
