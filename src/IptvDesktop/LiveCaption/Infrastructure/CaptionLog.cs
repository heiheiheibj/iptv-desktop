namespace IptvDesktop.LiveCaption.Infrastructure;

/// <summary>Independent rolling log for LiveCaption, kept separate from app-*.log.</summary>
public static class CaptionLog
{
    private static readonly object Gate = new();
    private const int KeepFiles = 5;

    public static void Write(string level, string message)
    {
        try
        {
            string dir = Path.Combine(CacheDirectory(), "logs");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"caption-{DateTime.Now:yyyyMMdd}.log");
            lock (Gate)
            {
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
                Trim(dir);
            }
        }
        catch
        {
            // Logging must never break captioning or playback.
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);
    public static void Debug(string message) => Write("DEBUG", message);

    private static void Trim(string dir)
    {
        var files = Directory.GetFiles(dir, "caption-*.log").OrderByDescending(p => p).Skip(KeepFiles);
        foreach (string file in files)
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static string CacheDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "IptvDesktop", "v1");
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return dir;
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "IptvDesktop", "v1");
        }
    }
}
