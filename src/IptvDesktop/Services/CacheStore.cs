using System.Text.Json;
using System.Text.Json.Serialization;

namespace IptvDesktop.Services;

public static class CacheStore
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static bool IsUsingFallbackTempDirectory { get; private set; }

    public static string CacheDirectory { get; } = ResolveCacheDirectory();

    private static string ResolveCacheDirectory()
    {
        var primary = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IptvDesktop",
            "v1");
        if (TryPrepare(primary))
        {
            IsUsingFallbackTempDirectory = false;
            return primary;
        }

        var fallback = Path.Combine(Path.GetTempPath(), "IptvDesktop", "v1");
        if (TryPrepare(fallback))
        {
            IsUsingFallbackTempDirectory = true;
            return fallback;
        }

        IsUsingFallbackTempDirectory = false;
        // 仍失败时保留原路径，后续读写 try/catch 会记录告警并安全降级。
        return primary;
    }

    private static bool TryPrepare(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".write-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string PathFor(string fileName) => Path.Combine(CacheDirectory, fileName);

    public static T? ReadJson<T>(string fileName) where T : class
    {
        try
        {
            var path = PathFor(fileName);
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            return JsonSerializer.Deserialize<T>(stream, ReadOptions);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[CacheStore] 读取 JSON 失败 ({fileName}): {ex.Message}");
            return null;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> WriteLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static void WriteJson<T>(string fileName, T value) => TryWriteJson(fileName, value);

    public static bool TryWriteJson<T>(string fileName, T value)
    {
        var path = PathFor(fileName);
        var gate = WriteLocks.GetOrAdd(fileName, _ => new object());
        lock (gate)
        {
            // 唯一临时文件名 + 按文件串行写，避免并发写互相覆盖或占用 .tmp。
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    JsonSerializer.Serialize(stream, value, WriteOptions);
                }
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[CacheStore] 写入 JSON 失败 ({fileName}): {ex.Message}");
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }
    }

    public static string? ReadText(string fileName)
    {
        try
        {
            var path = PathFor(fileName);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[CacheStore] 读取文本失败 ({fileName}): {ex.Message}");
            return null;
        }
    }

    public static void WriteText(string fileName, string content)
    {
        var path = PathFor(fileName);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[CacheStore] 写入文本失败 ({fileName}): {ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
