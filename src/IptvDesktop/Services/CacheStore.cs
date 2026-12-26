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
            var probe = Path.Combine(path, $".write-test-{Guid.NewGuid():N}");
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
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
            return JsonSerializer.Deserialize<T>(stream, ReadOptions);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[CacheStore] 读取 JSON 失败 ({fileName}): {ex.Message}");
            return null;
        }
    }

    // 只在写入期间持有路径锁，避免把每个台标的路径永久留在字典里。
    private sealed class FileGate { public int Users; }
    private static readonly Dictionary<string, FileGate> WriteLocks = new(StringComparer.OrdinalIgnoreCase);

    public static void WriteJson<T>(string fileName, T value) => TryWriteJson(fileName, value);

    public static bool TryWriteJson<T>(string fileName, T value) =>
        TryWriteAtomic(PathFor(fileName), stream => JsonSerializer.Serialize(stream, value, WriteOptions));

    internal static bool TryWriteAtomic(string path, Action<Stream> write, bool overwrite = true)
    {
        try { path = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            AppLog.Warn($"[CacheStore] 无效缓存路径：{ex.Message}");
            return false;
        }
        FileGate gate;
        lock (WriteLocks)
        {
            if (!WriteLocks.TryGetValue(path, out gate!))
                WriteLocks.Add(path, gate = new FileGate());
            gate.Users++;
        }

        try
        {
            lock (gate)
            {
                if (!overwrite && File.Exists(path))
                    return false;
                var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                        write(stream);
                    File.Move(tmp, path, overwrite);
                    return true;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[CacheStore] 写入缓存失败 ({Path.GetFileName(path)}): {ex.Message}");
                    try { File.Delete(tmp); } catch { }
                    return false;
                }
            }
        }
        finally
        {
            lock (WriteLocks)
                if (--gate.Users == 0)
                    WriteLocks.Remove(path);
        }
    }

    public static string? ReadText(string fileName)
    {
        try
        {
            var path = PathFor(fileName);
            if (!File.Exists(path))
                return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[CacheStore] 读取文本失败 ({fileName}): {ex.Message}");
            return null;
        }
    }

    public static void WriteText(string fileName, string content) =>
        TryWriteAtomic(PathFor(fileName), stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(content);
        });
}
