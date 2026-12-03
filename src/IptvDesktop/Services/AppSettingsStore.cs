using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// settings.json 的统一读写入口：所有修改走 Update（读-改-写带锁），
/// 避免多处分散用 new AppSettings 整体覆盖导致字段丢失。
/// </summary>
public static class AppSettingsStore
{
    public const string FileName = "settings.json";
    private static readonly object Gate = new();

    public static AppSettings Load()
    {
        lock (Gate)
            return CacheStore.ReadJson<AppSettings>(FileName) ?? new AppSettings();
    }

    /// <summary>在锁内对当前设置做增量修改并立即写盘。</summary>
    public static void Update(Action<AppSettings> mutate)
    {
        lock (Gate)
        {
            var settings = CacheStore.ReadJson<AppSettings>(FileName) ?? new AppSettings();
            mutate(settings);
            settings.UpdatedAtUtc = DateTimeOffset.UtcNow;
            CacheStore.WriteJson(FileName, settings);
        }
    }
}
