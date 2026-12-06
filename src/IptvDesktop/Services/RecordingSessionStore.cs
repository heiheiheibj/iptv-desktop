using System.Text.Json;
using System.Text.Json.Serialization;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

/// <summary>
/// 会话目录创建、账本原子读写、独占锁持有与试开。锁文件只是 FileShare.None 的独占语义，
/// 进程崩溃时 OS 自动释放句柄，因此"能打开锁"即代表可恢复会话。
/// </summary>
public static class RecordingSessionStore
{
    public const string DirectoryPrefix = ".iptv-session-";
    public const string SchemaFileName = "state.json";
    public const string LockFileName = "session.lock";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string BuildSessionDirectoryName(string sessionId) => DirectoryPrefix + sessionId;

    public static string BuildStatePath(string sessionDir) => Path.Combine(sessionDir, SchemaFileName);

    public static string BuildLockPath(string sessionDir) => Path.Combine(sessionDir, LockFileName);

    public static IEnumerable<string> EnumerateSessionDirectories(string recordingsRoot)
    {
        if (string.IsNullOrWhiteSpace(recordingsRoot) || !Directory.Exists(recordingsRoot))
            return Enumerable.Empty<string>();
        return Directory.EnumerateDirectories(recordingsRoot, DirectoryPrefix + "*", SearchOption.TopDirectoryOnly);
    }

    public static RecordingSessionState? Load(string sessionDir)
    {
        try
        {
            var path = BuildStatePath(sessionDir);
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            return JsonSerializer.Deserialize<RecordingSessionState>(stream, Options);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 读取会话账本失败 ({sessionDir})：{ex.Message}");
            return null;
        }
    }

    public static bool TrySave(string sessionDir, RecordingSessionState state)
    {
        try
        {
            Directory.CreateDirectory(sessionDir);
            var path = BuildStatePath(sessionDir);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    JsonSerializer.Serialize(stream, state, Options);
                }
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 写入会话账本失败 ({sessionDir})：{ex.Message}");
            return false;
        }
    }

    /// <summary>创建会话目录并写入初始账本。返回会话目录绝对路径。</summary>
    public static string CreateSession(
        string recordingsRoot,
        Channel channel,
        string channelKey,
        string finalPath,
        DateTime startedAtLocal,
        ScheduledPostAction postAction,
        string? scheduledTaskId)
    {
        var state = new RecordingSessionState
        {
            Channel = channel,
            ChannelKey = channelKey,
            FinalPath = finalPath,
            StartedAtLocal = startedAtLocal,
            UpdatedAtLocal = startedAtLocal,
            PostAction = postAction,
            OriginalPostAction = postAction,
            ScheduledTaskId = scheduledTaskId
        };
        var dir = Path.Combine(recordingsRoot, BuildSessionDirectoryName(state.SessionId));
        Directory.CreateDirectory(dir);
        if (!TrySave(dir, state))
            throw new IOException("无法写入录像会话账本");
        return dir;
    }

    /// <summary>持有会话独占锁。返回 null 表示锁已被其它进程持有。</summary>
    public static FileStream? TryAcquireLock(string sessionDir)
    {
        try
        {
            var path = BuildLockPath(sessionDir);
            return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>试开锁判断会话是否活跃；打开成功立即释放并释放句柄。</summary>
    public static bool IsLockHeld(string sessionDir)
    {
        var path = BuildLockPath(sessionDir);
        if (!File.Exists(path))
            return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public static void DeleteSession(string sessionDir)
    {
        try
        {
            if (Directory.Exists(sessionDir))
                Directory.Delete(sessionDir, recursive: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 清理录像会话目录失败 ({sessionDir})：{ex.Message}");
        }
    }
}
