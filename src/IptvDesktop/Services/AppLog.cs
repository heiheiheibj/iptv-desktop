using System.Text;
using System.Threading.Channels;

namespace IptvDesktop.Services;

/// <summary>
/// 轻量异步文件日志：%LOCALAPPDATA%\IptvDesktop\v1\logs\app-yyyyMMdd.log。
/// 使用后台单消费者通道与复用 StreamWriter，避免业务/UI 线程同步写盘与每行扫描目录；
/// 环形保留最近 5 个文件；所有写入自兜底，日志失败绝不影响主流程。
/// </summary>
public static class AppLog
{
    private const int MaxFiles = 5;

    /// <summary>是否在日志中落盘完整语音识别原文和译文（默认 false，仅记录长度与耗时以保护隐私并控制日志体积）。</summary>
    public static volatile bool VerboseTranscriptLogging;

    private readonly record struct LogEntry(string Dir, string DateKey, string Line, TaskCompletionSource? FlushTcs = null);

    private static readonly Channel<LogEntry> Queue = System.Threading.Channels.Channel.CreateBounded<LogEntry>(
        new BoundedChannelOptions(8192)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    private static string? _currentPath;
    private static StreamWriter? _writer;
    private static string? _lastTrimmedDir;
    private static string? _lastTrimmedDate;

    static AppLog()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(500);
        _ = Task.Factory.StartNew(
            ProcessQueueAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public static void Info(string message) => Write("INFO", message, exception: null);
    public static void Warn(string message) => Write("WARN", message, exception: null);
    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    /// <summary>刷新日志队列，确保调用前已入队的日志落盘（退出或诊断前调用）。</summary>
    public static void Flush(int timeoutMs = 1500)
    {
        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Queue.Writer.TryWrite(new LogEntry(string.Empty, string.Empty, string.Empty, tcs)))
                return;
            tcs.Task.Wait(Math.Clamp(timeoutMs, 50, 5000));
        }
        catch
        {
            // 刷新失败静默忽略。
        }
    }

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var now = DateTime.Now;
            var dir = Path.Combine(CacheStore.CacheDirectory, "logs");
            var dateKey = now.ToString("yyyyMMdd");
            var line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            if (exception is not null)
                line += Environment.NewLine + exception;

            Queue.Writer.TryWrite(new LogEntry(dir, dateKey, line));
        }
        catch
        {
            // 日志入队失败时静默放弃，不抛出。
        }
    }

    private static async Task ProcessQueueAsync()
    {
        var reader = Queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var entry))
            {
                if (entry.FlushTcs is { } tcs)
                {
                    try { _writer?.Flush(); } catch { }
                    tcs.TrySetResult();
                    continue;
                }

                WriteEntry(entry);
            }

            try
            {
                _writer?.Flush();
            }
            catch
            {
                CloseWriter();
            }
        }
    }

    private static void WriteEntry(LogEntry entry)
    {
        try
        {
            var targetPath = Path.Combine(entry.Dir, $"app-{entry.DateKey}.log");
            if (!string.Equals(_currentPath, targetPath, StringComparison.OrdinalIgnoreCase) || _writer is null)
            {
                CloseWriter();
                Directory.CreateDirectory(entry.Dir);
                var stream = new FileStream(targetPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 8192);
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                _currentPath = targetPath;

                if (!string.Equals(_lastTrimmedDir, entry.Dir, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(_lastTrimmedDate, entry.DateKey, StringComparison.Ordinal))
                {
                    _lastTrimmedDir = entry.Dir;
                    _lastTrimmedDate = entry.DateKey;
                    TrimOldFiles(entry.Dir);
                }
            }

            _writer.WriteLine(entry.Line);
        }
        catch
        {
            CloseWriter();
        }
    }

    private static void CloseWriter()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        _currentPath = null;
    }

    private static void TrimOldFiles(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir)
                .GetFiles("app-*.log")
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var file in files.Skip(MaxFiles))
                file.Delete();
        }
        catch
        {
            // 清理失败无碍。
        }
    }
}
