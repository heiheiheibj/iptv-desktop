using System.Diagnostics;
using System.Text;
using IptvDesktop.Models;
using LibVLCSharp.Shared;

namespace IptvDesktop.Services;

public sealed record RecordingResult(
    string ChannelName,
    string VideoFilePath,
    string? SubtitleFilePath,
    TimeSpan Duration,
    long FileBytes,
    bool StoppedByError,
    string? ErrorMessage = null);

/// <summary>
/// 轻量后台录像器：通过独立无渲染 LibVLC Media 将当前频道原始 TS 流无转码落盘，
/// 画面零闪烁且不干扰音频回调与实时字幕。支持会话分段续录：录制中先写会话目录的 seg-NNN.ts，
/// 完结时逐段 trim / 对齐 / 合并后产出单一最终文件；若录制期间开启了中文字幕，
/// 每段独立写 SRT，最终按各段真实 PTS 时长合并为外挂字幕。
/// </summary>
public sealed class RecordingService : IDisposable
{
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly List<(TimeSpan Start, TimeSpan End, string Text)> _subtitles = new();

    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _media;
    private string? _channelName;
    private string? _outputPath;
    private string? _lastSubtitleText;
    private TimeSpan? _playingOffset;
    private volatile bool _isRecording;
    private volatile bool _disposed;

    private RecordingSessionState? _session;
    private string? _sessionDir;
    private string? _recordingsRoot;
    private FileStream? _sessionLock;
    private string? _segmentPath;
    private string? _segmentSrtPath;

    /// <summary>由 RecordingController.SetConvertToMp4 同步；决定多段 concat 的输出容器。</summary>
    public bool ConvertToMp4 { get; set; }

    /// <summary>外挂 SRT 每条字幕停留时长（毫秒），由字幕设置同步。</summary>
    public int SubtitleHoldMs { get; set; } = 4000;

    public bool IsRecording => _isRecording && !_disposed;
    public TimeSpan Elapsed => _isRecording ? _clock.Elapsed : TimeSpan.Zero;
    public string? CurrentFilePath => _outputPath;
    public string? CurrentChannelName => _channelName;
    public string? CurrentSessionDirectory => _sessionDir;

    public long CurrentFileBytes
    {
        get
        {
            var path = _outputPath;
            if (!_isRecording || string.IsNullOrEmpty(path))
                return 0;
            try
            {
                long total = 0;
                var current = File.Exists(path) ? new FileInfo(path).Length : 0;
                total += current;
                if (_session is not null && !string.IsNullOrEmpty(_sessionDir))
                {
                    foreach (var seg in _session.Segments)
                    {
                        if (string.Equals(seg.File, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                            continue;
                        var segPath = Path.Combine(_sessionDir, seg.File);
                        if (File.Exists(segPath))
                            total += new FileInfo(segPath).Length;
                    }
                }
                return total;
            }
            catch { return 0; }
        }
    }

    public event Action<RecordingResult>? RecordingEnded;

    public static string ResolveSaveDirectory(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
            return configuredDirectory.Trim();

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(videos))
            return Path.Combine(videos, "IPTV录像");

        return Path.Combine(AppContext.BaseDirectory, "Recordings");
    }

    public static string BuildOutputFilePath(string directory, string channelName, DateTime localNow)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(channelName.Length);
        foreach (var ch in channelName.Trim())
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        var safeName = sb.ToString().Trim();
        if (safeName.Length == 0)
            safeName = "channel";
        if (safeName.Length > 48)
            safeName = safeName[..48].TrimEnd();

        var baseName = $"{safeName}_{localNow:yyyyMMdd-HHmmss}";
        var candidate = Path.Combine(directory, $"{baseName}.ts");
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(directory, $"{baseName}_{i}.ts");
        return candidate;
    }

    public string Start(
        Channel channel,
        string? configuredDirectory,
        int networkCachingMs = PlayerService.DefaultNetworkCachingMs,
        ScheduledPostAction postAction = ScheduledPostAction.None,
        string? scheduledTaskId = null,
        int? plannedDurationMinutes = null,
        DateTimeOffset? plannedEndUtc = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_disposed)
            throw new ObjectDisposedException(nameof(RecordingService));

        if (_isRecording)
            Stop(stoppedByError: false, errorMessage: null);

        var dir = ResolveSaveDirectory(configuredDirectory);
        Directory.CreateDirectory(dir);

        lock (_gate)
        {
            _recordingsRoot = dir;
            if (_session is null || _sessionDir is null)
            {
                var finalPath = BuildOutputFilePath(dir, channel.Name, DateTime.Now);
                _sessionDir = RecordingSessionStore.CreateSession(
                    dir, channel, RecordingSessionState.ComputeChannelKey(channel),
                    finalPath, DateTime.Now, postAction, scheduledTaskId);
                _session = RecordingSessionStore.Load(_sessionDir)!;
                _session.PlannedDurationMinutes = plannedDurationMinutes;
                _session.PlannedEndUtc = plannedEndUtc;
                RecordingSessionStore.TrySave(_sessionDir, _session);
            }
            else if (!string.Equals(_session.ChannelKey, RecordingSessionState.ComputeChannelKey(channel), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("当前录像会话的频道与请求频道不一致，无法继续");
            }

            _sessionLock?.Dispose();
            _sessionLock = RecordingSessionStore.TryAcquireLock(_sessionDir);
            if (_sessionLock is null)
            {
                _session = null;
                _sessionDir = null;
                throw new IOException("另一个播放器实例正在录像同一会话，无法获取独占锁");
            }

            return StartSegmentLocked(channel, networkCachingMs);
        }
    }

    /// <summary>
    /// 从崩溃会话续录。SealRecoveredSegment 必须由调用方在调用前执行（或由本方法内执行）。
    /// </summary>
    public string StartResume(string sessionId, bool preservePostAction, int networkCachingMs = PlayerService.DefaultNetworkCachingMs)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RecordingService));
        if (_isRecording)
            Stop(stoppedByError: false, errorMessage: null);

        var sessionDir = FindSessionDirectory(sessionId);
        if (sessionDir is null)
            throw new DirectoryNotFoundException($"录像会话 {sessionId} 不存在");

        var state = RecordingSessionStore.Load(sessionDir)
            ?? throw new InvalidDataException("录像会话账本损坏");
        if (state.SchemaVersion != 2)
            throw new InvalidDataException("旧版本会话账本不支持续录");
        if (state.PlannedEndUtc <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("预约时段已结束，请保存已有片段");

        lock (_gate)
        {
            _sessionDir = sessionDir;
            _session = state;
            SealRecoveredSegment(sessionDir, state);

            // OriginalPostAction 是只读来源；勾选续录时据此重建可执行动作，
            // 这样上次未勾选导致 PostAction=None 后再次崩溃仍可重新勾选生效。
            state.ApplyResumeDecision(preservePostAction);
            RecordingSessionStore.TrySave(sessionDir, state);

            _sessionLock?.Dispose();
            _sessionLock = RecordingSessionStore.TryAcquireLock(sessionDir);
            if (_sessionLock is null)
            {
                _session = null;
                _sessionDir = null;
                throw new IOException("录像会话正被其它进程使用，无法续录");
            }

            state.Status = RecordingSessionStatus.Recording;
            state.UpdatedAtLocal = DateTime.Now;
            RecordingSessionStore.TrySave(sessionDir, state);

            return StartSegmentLocked(state.Channel, networkCachingMs);
        }
    }

    private string StartSegmentLocked(Channel channel, int networkCachingMs)
    {
        try
        {
            return OpenSegmentLocked(channel, networkCachingMs);
        }
        catch
        {
            // 启动中途失败时，保留磁盘上的可恢复分段，释放本次会话，避免阻塞相邻的其他频道。
            CleanupLocked();
            _session = null;
            _sessionDir = null;
            throw;
        }
    }

    private string OpenSegmentLocked(Channel channel, int networkCachingMs)
    {
        var sessionDir = _sessionDir!;
        var state = _session!;
        var index = state.Segments.Count + 1;
        var segmentName = $"seg-{index:000}.ts";
        var srtName = $"seg-{index:000}.srt";
        var segmentPath = Path.Combine(sessionDir, segmentName);

        EnsureLibVlc();
        var media = _media = new Media(_libVlc!, channel.Url, FromType.FromLocation);
        PlayerService.AddHttpOptions(media, channel);

        var clampedCache = Math.Clamp(networkCachingMs, PlayerService.MinNetworkCachingMs, PlayerService.MaxNetworkCachingMs);
        var normalizedDst = Path.GetFullPath(segmentPath).Replace('\\', '/').Replace("'", "\\'");
        media.AddOption($":network-caching={clampedCache}");
        media.AddOption($":live-caching={clampedCache}");
        media.AddOption(":http-reconnect");
        media.AddOption(":adaptive-logic=highest");
        media.AddOption(":sout-mux-caching=6000");
        media.AddOption($":sout=#standard{{access=file,mux=ts,dst='{normalizedDst}'}}");
        media.AddOption(":sout-keep");

        var player = _player = new MediaPlayer(_libVlc!);
        player.Playing += OnRecorderPlaying;
        player.EncounteredError += OnRecorderError;
        player.EndReached += OnRecorderEndReached;
        player.Media = media;

        var info = new RecordingSegmentInfo { File = segmentName, Srt = srtName };
        state.Segments.Add(info);
        state.UpdatedAtLocal = DateTime.Now;
        RecordingSessionStore.TrySave(sessionDir, state);

        _subtitles.Clear();
        _lastSubtitleText = null;
        _playingOffset = null;
        _subtitlesSinceFlush = 0;
        _lastSrtFlushTick = Environment.TickCount64;
        _channelName = channel.Name;
        _outputPath = segmentPath;
        _segmentPath = segmentPath;
        _segmentSrtPath = Path.Combine(sessionDir, srtName);
        _clock.Restart();
        _isRecording = true;

        if (!player.Play())
        {
            CleanupLocked();
            RollbackSegmentOnPlayFailure(sessionDir, info.File, state);
            throw new InvalidOperationException("无法启动录像推流连接");
        }

        AppLog.Info($"[Record] 开始录像：{channel.Name} -> {segmentPath}（会话 {state.SessionId}，第 {index} 段）");
        return segmentPath;
    }

    private long _lastHeartbeatTick;
    private long _lastSrtFlushTick;
    private int _subtitlesSinceFlush;

    /// <summary>由控制器 500ms UI Timer 驱动；每 5 秒把当前段字节数与墙钟时长落盘，崩溃恢复可读。</summary>
    public void HeartbeatIfNeeded()
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (now - _lastHeartbeatTick < 5000)
                return;
            _lastHeartbeatTick = now;
            var state = _session;
            var dir = _sessionDir;
            var path = _segmentPath;
            if (state is null || dir is null)
                return;
            var segment = state.Segments.LastOrDefault();
            if (segment is null)
                return;
            segment.WallDurationMs = (long)_clock.Elapsed.TotalMilliseconds;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { segment.Bytes = new FileInfo(path).Length; } catch { }
            }
            state.UpdatedAtLocal = DateTime.Now;
            RecordingSessionStore.TrySave(dir, state);
        }
        FlushSubtitlesIfNeeded(force: true);
    }

    /// <summary>每 3 秒或 20 条把当前段字幕落盘；崩溃时 seg-NNN.srt 已存在，不丢历史字幕。</summary>
    internal void FlushSubtitlesIfNeeded(bool force)
    {
        lock (_gate)
        {
            if (_subtitlesSinceFlush == 0)
                return;
            var now = Environment.TickCount64;
            if (!force && now - _lastSrtFlushTick < 3000 && _subtitlesSinceFlush < 20)
                return;
            _lastSrtFlushTick = now;
            _subtitlesSinceFlush = 0;
            var srtPath = _segmentSrtPath;
            if (string.IsNullOrEmpty(srtPath))
                return;
            if (_subtitles.Count > 0)
                TryWriteSrt(srtPath, new List<(TimeSpan, TimeSpan, string)>(_subtitles));
        }
    }

    public void AppendSubtitle(string? chineseText)
    {
        if (!_isRecording || _disposed)
            return;
        HeartbeatIfNeeded();

        if (string.IsNullOrWhiteSpace(chineseText))
        {
            FlushSubtitlesIfNeeded(force: false);
            return;
        }

        var clean = chineseText.Trim();
        lock (_gate)
        {
            if (!_isRecording || string.Equals(_lastSubtitleText, clean, StringComparison.Ordinal))
                return;

            var now = _clock.Elapsed;
            var offset = _playingOffset ?? TimeSpan.Zero;
            var relative = now > offset ? now - offset : TimeSpan.Zero;

            if (_subtitles.Count > 0)
            {
                var last = _subtitles[^1];
                if (relative < last.End)
                    _subtitles[^1] = (last.Start,
                        relative > last.Start ? relative : last.Start + TimeSpan.FromMilliseconds(200), last.Text);
            }

            var holdMs = Math.Clamp(SubtitleHoldMs, 1000, 15000);
            _subtitles.Add((relative, relative + TimeSpan.FromMilliseconds(holdMs), clean));
            _lastSubtitleText = clean;
            _subtitlesSinceFlush++;
        }
        FlushSubtitlesIfNeeded(force: false);
    }

    public RecordingResult? Stop() => Stop(stoppedByError: false, errorMessage: null);

    private RecordingResult? Stop(bool stoppedByError, string? errorMessage, object? expectedPlayer = null)
    {
        MediaPlayer? player;
        Media? media;
        string? channelName;
        string? outputPath;
        TimeSpan duration;
        RecordingSessionState? session;
        string? sessionDir;
        IDisposable? sessionLock;
        List<(TimeSpan Start, TimeSpan End, string Text)> subsSnapshot;

        lock (_gate)
        {
            if (!_isRecording || expectedPlayer is not null && !ReferenceEquals(expectedPlayer, _player))
                return null;

            _isRecording = false;
            _clock.Stop();
            duration = _clock.Elapsed;
            channelName = _channelName;
            outputPath = _outputPath;
            player = _player;
            media = _media;
            session = _session;
            sessionDir = _sessionDir;
            sessionLock = _sessionLock;
            _session = null;
            _sessionDir = null;
            _sessionLock = null;
            _segmentPath = null;
            _segmentSrtPath = null;
            subsSnapshot = new List<(TimeSpan, TimeSpan, string)>(_subtitles);
            _subtitles.Clear();
            _player = null;
            _media = null;
            _channelName = null;
            _outputPath = null;
            _lastSubtitleText = null;
            _playingOffset = null;
        }

        if (player is not null)
        {
            player.Playing -= OnRecorderPlaying;
            player.EncounteredError -= OnRecorderError;
            player.EndReached -= OnRecorderEndReached;
            try { player.Stop(); } catch { }
            try { player.Dispose(); } catch { }
        }
        try { media?.Dispose(); } catch { }

        // 等待 VLC 释放当前段文件句柄（不固定 sleep；最多 2 秒）
        using var closingSession = sessionLock;
        var segmentPath = outputPath;
        if (!string.IsNullOrEmpty(segmentPath) && File.Exists(segmentPath))
            WaitForFileRelease(segmentPath);

        if (sessionDir is not null && session is not null)
        {
            SealCurrentSegment(sessionDir, session, duration, subsSnapshot);
            session.Status = RecordingSessionStatus.Finalizing;
            session.UpdatedAtLocal = DateTime.Now;
            RecordingSessionStore.TrySave(sessionDir, session);

            var targetPath = MergeSession(sessionDir, session, out var finalSrtPath);
            var realDuration = TimeSpan.FromMilliseconds(session.Segments.Sum(s => Math.Max(0, s.VideoDurationMs)));
            var bytes = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;

            var result = new RecordingResult(
                channelName ?? string.Empty, targetPath, finalSrtPath,
                realDuration, bytes, stoppedByError, errorMessage);

            closingSession?.Dispose();
            RecordingSessionStore.DeleteSession(sessionDir);
            AppLog.Info($"[Record] 录像结束：{result.ChannelName} 时长={result.Duration:hh\\:mm\\:ss} 大小={result.FileBytes} 字节 -> {result.VideoFilePath}");
            return result;
        }

        // 兜底：无会话账本时按旧逻辑直接返回（不应发生，保留兼容）
        var path = outputPath ?? string.Empty;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            TrimLeadingAudioOnlyPrefix(path);
        var legacy = new RecordingResult(channelName ?? string.Empty, path, null, duration,
            File.Exists(path) ? new FileInfo(path).Length : 0, stoppedByError, errorMessage);
        AppLog.Info($"[Record] 录像结束（兼容路径）：{legacy.VideoFilePath}");
        return legacy;
    }

    private static void WaitForFileRelease(string path)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
        AppLog.Warn($"[Record] 段文件 2 秒内仍被占用，合并可能失败：{Path.GetFileName(path)}");
    }

    private static void SealCurrentSegment(
        string sessionDir,
        RecordingSessionState state,
        TimeSpan duration,
        List<(TimeSpan Start, TimeSpan End, string Text)> subs)
    {
        var segment = state.Segments.LastOrDefault();
        if (segment is null)
            return;
        var segmentPath = Path.Combine(sessionDir, segment.File);
        var segmentSrtPath = segment.SrtPath(sessionDir);

        // _playingOffset 已在 Stop 的锁内清空；Playing 事件和心跳已写入账本，不能在此覆盖为 0
        segment.WallDurationMs = (long)duration.TotalMilliseconds;
        // 无条件用磁盘真实长度刷新：心跳快照是 5 秒前的旧值，不能用于截断
        if (File.Exists(segmentPath))
            segment.Bytes = new FileInfo(segmentPath).Length;

        if (subs.Count > 0 && !string.IsNullOrEmpty(segmentSrtPath))
            TryWriteSrt(segmentSrtPath, subs);

        TsSegmentMerger.TruncatePhysical(segmentPath);
        if (File.Exists(segmentPath))
            segment.Bytes = new FileInfo(segmentPath).Length;

        TrimLeadingAudioOnlyPrefix(segmentPath);
        if (File.Exists(segmentPath))
            segment.Bytes = new FileInfo(segmentPath).Length;

        var range = TsPtsProbe.ReadRange(segmentPath);
        var (videoMs, source) = TsPtsProbe.ComputeVideoDurationMs(
            range?.Start, range?.End, segment.WallDurationMs, segment.PlayingOffsetMs);
        segment.VideoDurationMs = videoMs;
        segment.PtsSource = source;
        segment.PtsStart = range?.Start;
        segment.PtsEnd = range?.End;
        RecordingSessionStore.TrySave(sessionDir, state);
    }

    /// <summary>恢复流程的统一前置收敛：物理截断 → trim → PTS 探测 → SRT 检查 → 账本更新。</summary>
    public static void SealRecoveredSegment(string sessionDir, RecordingSessionState state)
    {
        var segment = state.Segments.LastOrDefault();
        if (segment is null)
            return;
        var path = Path.Combine(sessionDir, segment.File);
        if (!File.Exists(path))
            return;

        TsSegmentMerger.TruncatePhysical(path);
        segment.Bytes = new FileInfo(path).Length;

        TrimLeadingAudioOnlyPrefix(path);
        segment.Bytes = new FileInfo(path).Length;

        var range = TsPtsProbe.ReadRange(path);
        var (videoMs, source) = TsPtsProbe.ComputeVideoDurationMs(
            range?.Start, range?.End, segment.WallDurationMs, segment.PlayingOffsetMs);
        segment.VideoDurationMs = videoMs;
        segment.PtsSource = source;
        segment.PtsStart = range?.Start;
        segment.PtsEnd = range?.End;
        state.Status = RecordingSessionStatus.Interrupted;
        state.UpdatedAtLocal = DateTime.Now;
        RecordingSessionStore.TrySave(sessionDir, state);
    }

    /// <summary>恢复流程的"保存片段"分支：seal 后直接合并，不执行 postAction。</summary>
    public RecordingResult? SaveRecoveredSession(string sessionId)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RecordingService));
        var sessionDir = FindSessionDirectory(sessionId);
        if (sessionDir is null)
            return null;
        var state = RecordingSessionStore.Load(sessionDir) ?? throw new InvalidDataException("会话账本损坏");

        SealRecoveredSegment(sessionDir, state);
        state.PostAction = ScheduledPostAction.None;
        state.Status = RecordingSessionStatus.Finalizing;
        RecordingSessionStore.TrySave(sessionDir, state);

        try
        {
            var target = MergeSession(sessionDir, state, out var srtPath);
            var result = new RecordingResult(
                state.Channel.Name, target, srtPath,
                TimeSpan.FromMilliseconds(state.Segments.Sum(s => Math.Max(0, s.VideoDurationMs))),
                File.Exists(target) ? new FileInfo(target).Length : 0,
                StoppedByError: true, ErrorMessage: "录制中断，已保存已录制部分");

            RecordingSessionStore.DeleteSession(sessionDir);
            AppLog.Info($"[Record] 中断录像已保存：{target}");
            return result;
        }
        catch
        {
            // 合并失败保留会话现场，下次启动仍可恢复
            state.Status = RecordingSessionStatus.Interrupted;
            RecordingSessionStore.TrySave(sessionDir, state);
            throw;
        }
    }

    public void DiscardRecoveredSession(string sessionId)
    {
        var sessionDir = FindSessionDirectory(sessionId);
        if (sessionDir is null)
            return;
        RecordingSessionStore.DeleteSession(sessionDir);
        AppLog.Info($"[Record] 已丢弃中断录像会话：{sessionId}");
    }

    /// <summary>设置当前录像根目录（控制器在设置目录时调用；测试可注入临时目录）。</summary>
    public void SetRecordingRoot(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
            _recordingsRoot = ResolveSaveDirectory(directory);
    }

    /// <summary>恢复扫描：当前目录、默认目录、当前配置及历史配置过的录像目录都覆盖。</summary>
    public IEnumerable<string> EnumerateRecoverableSessionDirectories()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(_recordingsRoot)) roots.Add(_recordingsRoot);
        roots.Add(ResolveSaveDirectory(null));
        // 用户切换过录像目录再重启时，旧目录仍可能有中断会话；历史目录由 MainForm 变更目录时持久化
        try
        {
            var settings = AppSettingsStore.Load();
            if (!string.IsNullOrWhiteSpace(settings?.RecordingDirectory))
                roots.Add(Path.GetFullPath(settings!.RecordingDirectory.Trim()));
            if (settings?.RecordingDirectoryHistory is { Count: > 0 })
            {
                foreach (var history in settings.RecordingDirectoryHistory)
                {
                    if (!string.IsNullOrWhiteSpace(history))
                        roots.Add(Path.GetFullPath(history.Trim()));
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 读取录像目录配置失败：{ex.Message}");
        }
        var dirs = new List<string>();
        foreach (var root in roots)
            dirs.AddRange(RecordingSessionStore.EnumerateSessionDirectories(root));
        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            yield return dir;
    }

    /// <summary>按磁盘实际长度统计会话已录字节数，供续录前磁盘空间检查使用。</summary>
    public long GetSessionRecordedBytes(string sessionId)
    {
        var dir = FindSessionDirectory(sessionId);
        if (dir is null)
            return 0;
        var state = RecordingSessionStore.Load(dir);
        if (state is null)
            return 0;
        try
        {
            return state.Segments.Sum(seg =>
            {
                var path = Path.Combine(dir, seg.File);
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            });
        }
        catch { return 0; }
    }

    private string? FindSessionDirectory(string sessionId)
        => EnumerateRecoverableSessionDirectories().FirstOrDefault(d => string.Equals(
            RecordingSessionStore.Load(d)?.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));

    public RecordingSessionState? FindRecoverableSession(string sessionId)
    {
        var dir = FindSessionDirectory(sessionId);
        return dir is null ? null : RecordingSessionStore.Load(dir);
    }

    private string MergeSession(string sessionDir, RecordingSessionState state, out string? finalSrtPath)
    {
        finalSrtPath = null;
        var segments = state.Segments
            .OrderBy(s => s.File, StringComparer.OrdinalIgnoreCase)
            .Select(s => Path.Combine(sessionDir, s.File))
            .ToList();
        if (segments.Count == 0)
            throw new InvalidDataException("录像会话没有任何分段，拒绝生成空文件");
        var missing = segments.FirstOrDefault(p => !File.Exists(p));
        if (missing is not null)
            throw new FileNotFoundException("录像分段缺失，已保留会话现场", missing);

        // 用户备忘：多段 + 开启 MP4 时实际输出为 .mp4，防覆盖检查必须按最终后缀
        var toMp4 = ConvertToMp4 && segments.Count > 1;
        var targetPath = toMp4 ? Path.ChangeExtension(state.FinalPath, ".mp4") : state.FinalPath;
        if (File.Exists(targetPath))
        {
            var dir = Path.GetDirectoryName(targetPath) ?? ResolveSaveDirectory(null);
            var regenerated = BuildOutputFilePath(dir, state.Channel.Name, DateTime.Now);
            targetPath = toMp4 ? Path.ChangeExtension(regenerated, ".mp4") : regenerated;
            state.FinalPath = regenerated;
            RecordingSessionStore.TrySave(sessionDir, state);
            AppLog.Warn($"[Record] 目标文件已存在，改用新路径：{targetPath}");
        }

        if (segments.Count == 1)
        {
            File.Move(segments[0], targetPath, overwrite: false);
        }
        else
        {
            var concat = FfmpegConcatRemuxer.Concat(segments, targetPath, toMp4);
            if (concat is null)
            {
                if (toMp4)
                {
                    var tsPath = Path.ChangeExtension(targetPath, ".ts");
                    if (File.Exists(tsPath))
                    {
                        var dir = Path.GetDirectoryName(tsPath) ?? ResolveSaveDirectory(null);
                        tsPath = BuildOutputFilePath(dir, state.Channel.Name, DateTime.Now);
                        state.FinalPath = tsPath;
                        RecordingSessionStore.TrySave(sessionDir, state);
                        AppLog.Warn($"[Record] MP4 回退的 .ts 已存在，改用新路径：{tsPath}");
                    }
                    TsSegmentMerger.MergeSegments(segments, tsPath);
                    if (RecordingService.TryRemuxToMp4(tsPath) is { } mp4)
                        targetPath = mp4;
                    else
                        targetPath = tsPath;
                }
                else
                {
                    TsSegmentMerger.MergeSegments(segments, targetPath);
                }
            }
            else
            {
                targetPath = concat;
            }
        }

        var srtContent = SegmentSrtCombiner.Combine(state.Segments.OrderBy(s => s.File, StringComparer.OrdinalIgnoreCase)
            .Select(s => ((string?)s.SrtPath(sessionDir), s.VideoDurationMs)).ToList());
        if (!string.IsNullOrWhiteSpace(srtContent))
        {
            finalSrtPath = Path.ChangeExtension(targetPath, ".srt");
            try { File.WriteAllText(finalSrtPath, srtContent, new UTF8Encoding(false)); }
            catch (Exception ex) { AppLog.Warn($"[Record] 写入合并字幕失败：{ex.Message}"); finalSrtPath = null; }
        }
        return targetPath;
    }

    private void OnRecorderPlaying(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (!_isRecording || !ReferenceEquals(sender, _player) || _playingOffset is not null)
                return;
            _playingOffset = _clock.Elapsed;
            // Playing 事件即时落盘，不等 5 秒心跳（墙钟与真实视频时长漂移的来源）
            if (_sessionDir is not null && _session is not null)
            {
                var segment = _session.Segments.LastOrDefault();
                if (segment is not null)
                {
                    segment.PlayingOffsetMs = (long)_playingOffset.Value.TotalMilliseconds;
                    RecordingSessionStore.TrySave(_sessionDir, _session);
                }
            }
        }
    }

    private void OnRecorderError(object? sender, EventArgs e)
    {
        _ = Task.Run(() =>
        {
            var result = Stop(stoppedByError: true, errorMessage: "录像流连接出错，已保存已录制内容", expectedPlayer: sender);
            if (result is not null)
                RecordingEnded?.Invoke(result);
        });
    }

    private void OnRecorderEndReached(object? sender, EventArgs e)
    {
        _ = Task.Run(() =>
        {
            var result = Stop(stoppedByError: true, errorMessage: "直播流已中断，已自动保存已录制内容", expectedPlayer: sender);
            if (result is not null)
                RecordingEnded?.Invoke(result);
        });
    }

    private void EnsureLibVlc()
    {
        if (_libVlc is not null)
            return;

        var vlcDir = Path.Combine(AppContext.BaseDirectory, "vlc");
        var pluginDir = Path.Combine(vlcDir, "plugins");
        if (Directory.Exists(vlcDir) && File.Exists(Path.Combine(vlcDir, "libvlc.dll")))
        {
            if (Directory.Exists(pluginDir))
                Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", pluginDir);
            Core.Initialize(vlcDir);
        }
        else
        {
            Core.Initialize();
        }

        var opts = new List<string>
        {
            "--no-video-title-show",
            "--http-reconnect",
            "--adaptive-logic=highest",
            "--sout-mux-caching=6000",
            "--clock-jitter=0"
        };
        if (Directory.Exists(pluginDir))
            opts.Add($"--plugin-path={pluginDir}");
        VlcTrustStore.AddOptions(opts);

        _libVlc = new LibVLC(opts.ToArray());
        _libVlc.Log += OnVlcLog;
    }

    private static void OnVlcLog(object? sender, LogEventArgs e)
    {
        if (e.Level >= LogLevel.Warning && !string.IsNullOrWhiteSpace(e.Message))
            AppLog.Warn($"[Record][VLC:{e.Module}] {e.Message}");
    }

    private void CleanupLocked()
    {
        _isRecording = false;
        _clock.Reset();
        _subtitles.Clear();
        _lastSubtitleText = null;
        _playingOffset = null;
        if (_player is not null)
        {
            _player.Playing -= OnRecorderPlaying;
            _player.EncounteredError -= OnRecorderError;
            _player.EndReached -= OnRecorderEndReached;
            try { _player.Stop(); } catch { }
            try { _player.Dispose(); } catch { }
            _player = null;
        }
        try { _media?.Dispose(); } catch { }
        _media = null;
        _channelName = null;
        _outputPath = null;
        _segmentPath = null;
        _segmentSrtPath = null;
        _sessionLock?.Dispose();
        _sessionLock = null;
    }

    /// <summary>Play 失败时撤销已写入账本但尚未落地的幻影分段，避免后续保存整个会话失败。</summary>
    internal static void RollbackSegmentOnPlayFailure(string sessionDir, string fileName, RecordingSessionState state)
    {
        try
        {
            var seg = state.Segments.LastOrDefault(s =>
                string.Equals(s.File, fileName, StringComparison.OrdinalIgnoreCase));
            if (seg is not null)
                state.Segments.Remove(seg);
            state.Status = RecordingSessionStatus.Interrupted;
            state.UpdatedAtLocal = DateTime.Now;
            RecordingSessionStore.TrySave(sessionDir, state);
            var path = Path.Combine(sessionDir, fileName);
            if (File.Exists(path) && new FileInfo(path).Length == 0)
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 回滚启动失败的分段失败：{ex.Message}");
        }
    }

    private static void TryWriteSrt(string path, List<(TimeSpan Start, TimeSpan End, string Text)> entries)
    {
        var tmpPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var sb = new StringBuilder();
            for (var i = 0; i < entries.Count; i++)
            {
                var (start, end, text) = entries[i];
                sb.AppendLine((i + 1).ToString());
                sb.AppendLine($"{FormatSrtTime(start)} --> {FormatSrtTime(end)}");
                sb.AppendLine(text);
                sb.AppendLine();
            }
            File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmpPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 写入外挂字幕 .srt 失败：{ex.Message}");
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static string FormatSrtTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    /// <summary>
    /// 裁掉 TS 文件开头"只有音频、尚无首个视频关键帧"的纯音频占位前缀（保留 PAT/PMT 表），
    /// 避免 Windows 电影和电视/Media Player 首帧黑屏或算错时长。返回裁掉的字节数。
    /// </summary>
    public static long TrimLeadingAudioOnlyPrefix(string tsFilePath)
    {
        if (string.IsNullOrWhiteSpace(tsFilePath) || !File.Exists(tsFilePath))
            return 0;

        const int packetSize = 188;
        const int maxScanBytes = 16 * 1024 * 1024;
        var tempPath = tsFilePath + ".trim.tmp";

        try
        {
            byte[]? lastPat = null;
            byte[]? lastPmt = null;
            int pmtPid = -1;
            var videoPids = new HashSet<int>();
            long firstVideoOffset = -1;
            int packetsBeforeVideo = 0;

            using (var input = new FileStream(tsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length < packetSize * 6)
                    return 0;

                var pkt = new byte[packetSize];
                long offset = 0;
                long scanLimit = Math.Min(input.Length, maxScanBytes);
                while (offset + packetSize <= scanLimit)
                {
                    if (ReadExact(input, pkt, packetSize) < packetSize || pkt[0] != 0x47)
                        return 0;

                    int pid = ((pkt[1] & 0x1F) << 8) | pkt[2];
                    bool pusi = (pkt[1] & 0x40) != 0;

                    if (pid == 0x0000 && pusi && TryGetPayloadOffset(pkt, out int patPayload))
                    {
                        lastPat = (byte[])pkt.Clone();
                        if (pmtPid < 0)
                            pmtPid = TryParsePatPmtPid(pkt, patPayload);
                    }
                    else if (pmtPid > 0 && pid == pmtPid && pusi && TryGetPayloadOffset(pkt, out int pmtPayload))
                    {
                        lastPmt = (byte[])pkt.Clone();
                        CollectPmtVideoPids(pkt, pmtPayload, videoPids);
                    }
                    else if (videoPids.Contains(pid))
                    {
                        firstVideoOffset = offset;
                        break;
                    }
                    else
                    {
                        packetsBeforeVideo++;
                    }

                    offset += packetSize;
                }

                if (firstVideoOffset <= 0 || lastPat is null || lastPmt is null || packetsBeforeVideo <= 4)
                    return 0;

                long bytesRemoved = firstVideoOffset - (packetSize * 2);
                if (bytesRemoved <= 0)
                    return 0;

                using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                output.Write(lastPat, 0, packetSize);
                output.Write(lastPmt, 0, packetSize);
                input.Position = firstVideoOffset;
                input.CopyTo(output, 81920);
            }

            File.Move(tempPath, tsFilePath, overwrite: true);
            return firstVideoOffset - (packetSize * 2);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 整理 TS 片头对齐时跳过：{ex.Message}");
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return 0;
        }
    }

    private static int ReadExact(Stream s, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static bool TryGetPayloadOffset(byte[] pkt, out int payloadOffset)
    {
        payloadOffset = 0;
        int afc = (pkt[3] >> 4) & 0x3;
        if ((afc & 0x1) == 0)
            return false;

        int offset = 4;
        if ((afc & 0x2) != 0)
        {
            int adaptLen = pkt[4];
            offset = 5 + adaptLen;
        }

        if (offset >= pkt.Length)
            return false;

        payloadOffset = offset;
        return true;
    }

    private static int TryParsePatPmtPid(byte[] pkt, int payloadOffset)
    {
        int pointer = pkt[payloadOffset];
        int sec = payloadOffset + 1 + pointer;
        if (sec + 12 > pkt.Length || pkt[sec] != 0x00)
            return -1;

        int sectionLen = ((pkt[sec + 1] & 0x0F) << 8) | pkt[sec + 2];
        int sectionEnd = Math.Min(pkt.Length, sec + 3 + sectionLen - 4);
        for (int pos = sec + 8; pos + 4 <= sectionEnd; pos += 4)
        {
            int progNum = (pkt[pos] << 8) | pkt[pos + 1];
            int pid = ((pkt[pos + 2] & 0x1F) << 8) | pkt[pos + 3];
            if (progNum != 0)
                return pid;
        }
        return -1;
    }

    private static void CollectPmtVideoPids(byte[] pkt, int payloadOffset, HashSet<int> videoPids)
    {
        int pointer = pkt[payloadOffset];
        int sec = payloadOffset + 1 + pointer;
        if (sec + 12 > pkt.Length || pkt[sec] != 0x02)
            return;

        int sectionLen = ((pkt[sec + 1] & 0x0F) << 8) | pkt[sec + 2];
        int sectionEnd = Math.Min(pkt.Length, sec + 3 + sectionLen - 4);
        int progInfoLen = ((pkt[sec + 10] & 0x0F) << 8) | pkt[sec + 11];
        int pos = sec + 12 + progInfoLen;

        while (pos + 5 <= sectionEnd)
        {
            byte streamType = pkt[pos];
            int esPid = ((pkt[pos + 1] & 0x1F) << 8) | pkt[pos + 2];
            int esInfoLen = ((pkt[pos + 3] & 0x0F) << 8) | pkt[pos + 4];
            if (IsVideoStreamType(streamType))
                videoPids.Add(esPid);
            pos += 5 + esInfoLen;
        }
    }

    private static bool IsVideoStreamType(byte streamType) =>
        streamType is 0x01 or 0x02 or 0x10 or 0x1B or 0x24 or 0x42 or 0xEA;

    public static string BuildExplorerLocateArguments(string? videoFilePath, string fallbackDirectory)
    {
        if (!string.IsNullOrWhiteSpace(videoFilePath) && File.Exists(videoFilePath))
            return $"/select,\"{videoFilePath}\"";
        return $"\"{fallbackDirectory}\"";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static long GetAvailableDiskBytes(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
                return long.MaxValue;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    public static string? FindFfmpegExecutable()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled))
            return bundled;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary>尝试调用本机 FFmpeg 将 .ts 无损快速封装为 .mp4；成功返回新 .mp4 路径并删除原 .ts，失败返回 null 保留原 .ts。</summary>
    public static string? TryRemuxToMp4(string tsFilePath)
    {
        if (string.IsNullOrWhiteSpace(tsFilePath) || !File.Exists(tsFilePath))
            return null;
        // 输入输出同名会让 ffmpeg -y -i x.mp4 -c copy x.mp4 损坏文件，随后还会误删成品
        if (tsFilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return null;

        var ffmpeg = FindFfmpegExecutable();
        if (string.IsNullOrEmpty(ffmpeg))
            return null;

        var mp4Path = Path.ChangeExtension(tsFilePath, ".mp4");
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(tsFilePath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(mp4Path);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            if (!proc.WaitForExit(120_000))
            {
                try { proc.Kill(); } catch { }
                return null;
            }

            if (proc.ExitCode == 0 && File.Exists(mp4Path) && new FileInfo(mp4Path).Length > 0)
            {
                try { File.Delete(tsFilePath); } catch { }
                AppLog.Info($"[Record] 已无损封装为 MP4 -> {mp4Path}");
                return mp4Path;
            }

            try { if (File.Exists(mp4Path)) File.Delete(mp4Path); } catch { }
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 转存 MP4 失败，保留原始 TS：{ex.Message}");
            try { if (File.Exists(mp4Path)) File.Delete(mp4Path); } catch { }
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { Stop(stoppedByError: false, errorMessage: null); } catch { }
        _sessionLock?.Dispose();
        _sessionLock = null;
        try { _player?.Dispose(); } catch { }
        try { _media?.Dispose(); } catch { }
        try { _libVlc?.Dispose(); } catch { }
    }
}
