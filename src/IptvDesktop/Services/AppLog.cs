namespace IptvDesktop.Services;

/// <summary>
/// 轻量文件日志：%LOCALAPPDATA%\IptvDesktop\v1\logs\app-yyyyMMdd.log。
/// 环形保留最近 5 个文件；所有写入自兜底，日志失败绝不影响主流程。
/// </summary>
public static class AppLog
{
    private const int MaxFiles = 5;
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message, exception: null);
    public static void Warn(string message) => Write("WARN", message, exception: null);
    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var dir = Path.Combine(CacheStore.CacheDirectory, "logs");
            var path = Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log");
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            if (exception is not null)
                line += Environment.NewLine + exception;

            lock (Gate)
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(path, line + Environment.NewLine);
                TrimOldFiles(dir);
            }
        }
        catch
        {
            // 日志写入失败时静默放弃，不抛出。
        }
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
