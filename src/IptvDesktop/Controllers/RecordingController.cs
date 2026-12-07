using System.Diagnostics;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop.Controllers;

/// <summary>
/// 协调主界面的录像启停、悬浮“正在录像”指示器、字幕联动以及录制目录配置。
/// </summary>
internal sealed class RecordingController : IDisposable
{
    private readonly Control _owner;
    private readonly PlayerPanel _playerPanel;
    private readonly Action<string, AppStatusSeverity, bool> _setStatus;
    private readonly RecordingService _service = new();
    private readonly RecordingBadgeForm _badge = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 500 };

    private const long MinFreeDiskBytes = 500L * 1024 * 1024;
    private string _directory = string.Empty;
    private bool _convertToMp4;
    private TimeSpan? _timedStopDuration;
    private Action? _scheduledCompletionCallback;
    /// <summary>用户勾选的续录完成回调：手动停止或定时结束续录后都要执行原定时动作。</summary>
    private Action? _resumeCompletionCallback;
    private ScheduledPostAction _scheduledPostAction = ScheduledPostAction.None;
    private string? _scheduledTaskId;
    private bool _stalledWarned;
    private long _lastDiskCheckTick;
    private long _sessionBytes;
    private int _networkCachingMs = PlayerService.DefaultNetworkCachingMs;
    private bool _disposed;

    public bool IsRecording => _service.IsRecording;
    public string Directory => _directory;
    public bool ConvertToMp4 => _convertToMp4;
    public string EffectiveDirectory => RecordingService.ResolveSaveDirectory(_directory);

    public event Action<string>? DirectoryChanged;

    public RecordingController(
        Control owner,
        PlayerPanel playerPanel,
        Action<string, AppStatusSeverity, bool> setStatus)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _playerPanel = playerPanel ?? throw new ArgumentNullException(nameof(playerPanel));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));

        _uiTimer.Tick += (_, _) => RefreshUi();
        _service.RecordingEnded += OnRecordingEnded;
    }

    public void SetDirectory(string? directory)
    {
        _directory = directory?.Trim() ?? string.Empty;
        _service.SetRecordingRoot(_directory);
    }

    /// <summary>同步字幕设置里的外挂 SRT 停留时长（毫秒）。</summary>
    public void SetSubtitleHoldMs(int ms) =>
        _service.SubtitleHoldMs = Math.Clamp(ms, 1000, 15000);

    public void SetTimedStopMinutes(int minutes)
    {
        _timedStopDuration = minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
        _playerPanel.SetTimedRecordMinutes(minutes);
        var msg = minutes > 0 ? $"已设置定时停录：{minutes} 分钟后自动停止并保存" : "已取消定时停录（手动停止）";
        _playerPanel.ShowOsd(msg, 2400);
        _setStatus(msg, AppStatusSeverity.Normal, false);
    }

    /// <summary>录像结束或切换会话时清理定时停录状态，避免遗留到下一场手动录像。</summary>
    private void ClearTimedState()
    {
        _timedStopDuration = null;
        _scheduledCompletionCallback = null;
        _resumeCompletionCallback = null;
        if (!_playerPanel.IsDisposed)
            _playerPanel.SetTimedRecordMinutes(0);
    }

    public void SetConvertToMp4(bool enabled, bool notifyIfMissingFfmpeg = false)
    {
        _convertToMp4 = enabled;
        _service.ConvertToMp4 = enabled;
        _playerPanel.SetRecordConvertMp4(enabled);
        if (enabled && notifyIfMissingFfmpeg && RecordingService.FindFfmpegExecutable() is null)
        {
            _playerPanel.ShowOsd("未找到 ffmpeg.exe，录像后将保留 .ts 格式", 2800);
            _setStatus("未在本机 PATH 或程序目录找到 ffmpeg.exe，录完后将继续保留 .ts 文件", AppStatusSeverity.Warning, false);
        }
        else if (notifyIfMissingFfmpeg)
        {
            var msg = enabled ? "已开启：录完自动无损转存 MP4" : "已关闭自动转存 MP4（保持 .ts）";
            _playerPanel.ShowOsd(msg, 2200);
            _setStatus(msg, AppStatusSeverity.Normal, false);
        }
    }

    public void RefreshOverlayPosition()
    {
        if (_disposed || !_service.IsRecording)
            return;
        RefreshUi();
    }

    public void Toggle(Channel? channel, int networkCachingMs)
    {
        if (_disposed)
            return;

        if (_service.IsRecording)
        {
            Stop(silentIfIdle: true);
            return;
        }

        if (channel is null)
        {
            _playerPanel.ShowOsd("请先选择正在播放的频道后再开始录像", 2400);
            _setStatus("请先选择正在播放的频道后再开始录像", AppStatusSeverity.Warning, false);
            return;
        }

        ClearTimedState();
        _scheduledPostAction = ScheduledPostAction.None;
        _scheduledTaskId = null;
        StartCore(channel, networkCachingMs, $"● 开始录像：{channel.Name}", $"● 正在录像：{channel.Name}");
    }

    public bool StartScheduled(
        Channel channel,
        int networkCachingMs,
        int durationMinutes,
        Action onCompleted,
        ScheduledPostAction postAction = ScheduledPostAction.None,
        string? scheduledTaskId = null)
    {
        if (_disposed)
            return false;

        if (_service.IsRecording)
        {
            AppLog.Warn($"[Recording] 定时录制到点触发，自动停止上一录制会话并切换至：{channel.Name}");
            Stop(silentIfIdle: true);
        }

        var clamped = Math.Clamp(durationMinutes, 1, 600);
        _timedStopDuration = TimeSpan.FromMinutes(clamped);
        _playerPanel.SetTimedRecordMinutes(clamped);
        _scheduledCompletionCallback = onCompleted;
        _resumeCompletionCallback = null;

        _scheduledTaskId = scheduledTaskId;
        _scheduledPostAction = postAction;
        return StartCore(
            channel,
            networkCachingMs,
            $"● 已启动定时录像：{channel.Name}（{clamped} 分钟）",
            $"● 定时录像中：{channel.Name}（计划 {clamped} 分钟）",
            clamped);
    }

    private bool StartCore(
        Channel channel,
        int networkCachingMs,
        string osdText,
        string statusPrefix,
        int? plannedDurationMinutes = null)
    {
        // 新会话开始前先清零上场遗留值，避免磁盘检查串扰
        _sessionBytes = 0;
        _resumeCompletionCallback = null;
        var freeBytes = RecordingService.GetAvailableDiskBytes(EffectiveDirectory);
        if (freeBytes < MinFreeDiskBytes + _sessionBytes)
        {
            ClearTimedState();
            _playerPanel.ShowOsd("磁盘可用空间不足，无法开始录像", 3000);
            _setStatus("磁盘可用空间不足（需预留已录大小 + 500 MB），请清理空间或更换录像目录", AppStatusSeverity.Warning, false);
            return false;
        }

        try
        {
            _stalledWarned = false;
            _lastDiskCheckTick = Environment.TickCount64;
            _networkCachingMs = networkCachingMs;
            var outputPath = _service.Start(
                channel, _directory, networkCachingMs,
                _scheduledPostAction, _scheduledTaskId, plannedDurationMinutes);
            _uiTimer.Start();
            RefreshUi();
            _playerPanel.ShowOsd(osdText, 2400);
            _setStatus($"{statusPrefix} → {outputPath}", AppStatusSeverity.Normal, false);
            return true;
        }
        catch (Exception ex)
        {
            ClearTimedState();
            _uiTimer.Stop();
            ResetUi();
            _playerPanel.ShowOsd($"录像启动失败：{ex.Message}", 3200);
            _setStatus($"录像失败：{ex.Message}", AppStatusSeverity.Error, false);
            return false;
        }
    }

    public RecordingResult? Stop(bool silentIfIdle = true)
    {
        // 用户显式勾选的续录动作在本次录像结束时执行；手动停止时也要带上回调
        var resumeCompletion = _resumeCompletionCallback;
        ClearTimedState();
        _uiTimer.Stop();
        var result = _service.Stop();
        ResetUi();

        if (result is null)
        {
            if (!silentIfIdle)
                _setStatus("当前没有正在进行的录像", AppStatusSeverity.Normal, false);
            return null;
        }

        FinalizeAndNotify(result, resumeCompletion);
        return result;
    }

    public void AppendSubtitle(string? chineseText)
    {
        if (_disposed || string.IsNullOrWhiteSpace(chineseText))
            return;
        _service.AppendSubtitle(chineseText);
    }

    public void OpenRecordingsFolder()
    {
        if (_disposed)
            return;

        var dir = EffectiveDirectory;
        System.IO.Directory.CreateDirectory(dir);
        LaunchExplorer($"\"{dir}\"");
    }

    private void RevealSavedRecording(RecordingResult result)
    {
        if (_disposed || result.FileBytes <= 0)
            return;

        var dir = Path.GetDirectoryName(result.VideoFilePath);
        var fallbackDir = string.IsNullOrWhiteSpace(dir) ? EffectiveDirectory : dir;
        LaunchExplorer(RecordingService.BuildExplorerLocateArguments(result.VideoFilePath, fallbackDir));
    }

    private void LaunchExplorer(string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", arguments)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _setStatus($"无法打开录像目录：{ex.Message}", AppStatusSeverity.Warning, false);
        }
    }

    public void ChooseRecordingFolder()
    {
        if (_disposed)
            return;

        using var dialog = new FolderBrowserDialog
        {
            Description = "选择录像文件保存目录",
            UseDescriptionForTitle = true,
            SelectedPath = EffectiveDirectory,
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog(_owner) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        _directory = dialog.SelectedPath.Trim();
        DirectoryChanged?.Invoke(_directory);
        _playerPanel.ShowOsd($"录像保存目录已设为：{_directory}", 2600);
        _setStatus($"录像保存目录已更新：{_directory}", AppStatusSeverity.Normal, false);
    }

    private void OnRecordingEnded(RecordingResult result)
    {
        if (_disposed || _owner.IsDisposed || !_owner.IsHandleCreated)
            return;

        try
        {
            _owner.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ClearTimedState();
                _uiTimer.Stop();
                ResetUi();
                FinalizeAndNotify(result);
            });
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void FinalizeAndNotify(RecordingResult result, Action? onFinished = null)
    {
        if (!_disposed &&
            _convertToMp4 &&
            result.FileBytes > 0 &&
            !result.VideoFilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
            RecordingService.FindFfmpegExecutable() is not null)
        {
            _setStatus("正在使用 FFmpeg 无损封装 MP4，请稍候…", AppStatusSeverity.Normal, false);
            _ = Task.Run(() =>
            {
                var mp4Path = RecordingService.TryRemuxToMp4(result.VideoFilePath);
                var updated = mp4Path is not null && File.Exists(mp4Path)
                    ? result with { VideoFilePath = mp4Path, FileBytes = new FileInfo(mp4Path).Length }
                    : result;

                if (_disposed || _owner.IsDisposed || !_owner.IsHandleCreated)
                    return;

                try
                {
                    _owner.BeginInvoke(() =>
                    {
                        if (_disposed) return;
                        NotifySaved(updated);
                        RevealSavedRecording(updated);
                        onFinished?.Invoke();
                    });
                }
                catch { }
            });
            return;
        }

        NotifySaved(result);
        RevealSavedRecording(result);
        onFinished?.Invoke();
    }

    private void NotifySaved(RecordingResult result)
    {
        var duration = $"{(int)result.Duration.TotalMinutes:00}:{result.Duration.Seconds:00}";
        var size = RecordingService.FormatBytes(result.FileBytes);
        var fileName = Path.GetFileName(result.VideoFilePath);
        var srtNote = result.SubtitleFilePath is not null ? "（含 .srt 字幕）" : string.Empty;

        if (result.StoppedByError)
        {
            var detail = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "视频流中断" : result.ErrorMessage;
            _playerPanel.ShowOsd($"录像已中断并保存：{fileName}", 3200);
            _setStatus($"录像因 {detail} 中断，已保存：{result.VideoFilePath}（{duration}，{size}）{srtNote}",
                AppStatusSeverity.Warning, false);
            return;
        }

        _playerPanel.ShowOsd($"录像已保存：{fileName}（{duration}）{srtNote}", 3200);
        _setStatus($"录像已保存：{result.VideoFilePath}（{duration}，{size}）{srtNote}",
            AppStatusSeverity.Normal, false);
    }

    private void RefreshUi()
    {
        if (_disposed || !_service.IsRecording)
        {
            ResetUi();
            return;
        }

        var elapsed = _service.Elapsed;
        var fileBytes = _service.CurrentFileBytes;
        _service.HeartbeatIfNeeded();
        _sessionBytes = fileBytes;
        _playerPanel.SetRecordingState(true, elapsed);

        if (_timedStopDuration is { } limit && elapsed >= limit)
        {
            var onFinished = _scheduledCompletionCallback;
            ClearTimedState();
            _uiTimer.Stop();
            var result = _service.Stop();
            ResetUi();
            if (result is not null)
            {
                _playerPanel.ShowOsd($"定时录像已完成（{(int)limit.TotalMinutes} 分钟）", 3200);
                FinalizeAndNotify(result, onFinished);
            }
            else
            {
                onFinished?.Invoke();
            }
            return;
        }

        if (!_stalledWarned && elapsed.TotalSeconds >= 12 && fileBytes == 0)
        {
            _stalledWarned = true;
            _setStatus("⚠ 录像已连接 12 秒但暂无数据写入，该频道可能限制单连接并发播放", AppStatusSeverity.Warning, false);
        }

        var nowTick = Environment.TickCount64;
        if (nowTick - _lastDiskCheckTick >= 5000)
        {
            _lastDiskCheckTick = nowTick;
            var needed = MinFreeDiskBytes + Math.Max(0L, _sessionBytes);
            if (RecordingService.GetAvailableDiskBytes(EffectiveDirectory) < needed)
            {
                ClearTimedState();
                _uiTimer.Stop();
                var result = _service.Stop();
                ResetUi();
                if (result is not null)
                {
                    var warnResult = result with
                    {
                        StoppedByError = true,
                        ErrorMessage = "磁盘可用空间不足 500 MB"
                    };
                    FinalizeAndNotify(warnResult);
                }
                return;
            }
        }

        var form = _owner.FindForm();
        if (form is null || !form.Visible || form.WindowState == FormWindowState.Minimized)
        {
            _badge.HideBadge();
            return;
        }

        var bounds = _playerPanel.GetVideoScreenBounds();
        _badge.UpdateStatus(elapsed, fileBytes, bounds, form, _timedStopDuration);
    }

    private void ResetUi()
    {
        if (!_playerPanel.IsDisposed)
            _playerPanel.SetRecordingState(false, TimeSpan.Zero);
        if (!_badge.IsDisposed)
            _badge.HideBadge();
    }

    /// <summary>扫描可恢复会话；持有 session.lock 的活跃会话会被跳过。</summary>
    public IReadOnlyList<RecordingSessionState> GetRecoverableSessions()
    {
        var result = new List<RecordingSessionState>();
        if (_disposed)
            return result;
        foreach (var dir in _service.EnumerateRecoverableSessionDirectories())
        {
            if (RecordingSessionStore.IsLockHeld(dir))
                continue;
            var state = RecordingSessionStore.Load(dir);
            if (state is null)
                continue;
            if (state.Status == RecordingSessionStatus.Completed ||
                state.Status == RecordingSessionStatus.Discarded)
                continue;
            if (state.Status == RecordingSessionStatus.Recording)
            {
                state.Status = RecordingSessionStatus.Interrupted;
                RecordingSessionStore.TrySave(dir, state);
            }
            result.Add(state);
        }
        return result;
    }

    public bool ResumeSession(string sessionId, bool preservePostAction, Action? onCompleted = null)
    {
        if (_disposed || _service.IsRecording)
            return false;
        _timedStopDuration = null;
        _scheduledCompletionCallback = null;
        _resumeCompletionCallback = null;

        // 磁盘检查须计入上一场已落盘的所有分段，不能沿用当前会话的 _sessionBytes（此时为 0）
        var recordedBytes = _service.GetSessionRecordedBytes(sessionId);
        var needed = MinFreeDiskBytes + Math.Max(0L, recordedBytes);
        if (RecordingService.GetAvailableDiskBytes(EffectiveDirectory) < needed)
        {
            _setStatus("磁盘可用空间不足，无法续录", AppStatusSeverity.Warning, false);
            return false;
        }
        try
        {
            var path = _service.StartResume(sessionId, preservePostAction, _networkCachingMs);
            // StartResume 会 seal 末段并刷新账本，必须重新读取才能拿到正确的已录时长
            var state = _service.FindRecoverableSession(sessionId);

            if (preservePostAction && state is not null && state.OriginalPostAction != ScheduledPostAction.None)
                _resumeCompletionCallback = onCompleted;

            // 无论是否勾选原定时动作，都按剩余计划时长恢复定时停录；
            // 复选框只决定停录后是否执行关机/关软件（onCompleted 只在勾选时传入）。
            _timedStopDuration = null;
            _scheduledCompletionCallback = null;
            var remaining = state?.GetRemainingPlannedDuration();
            if (remaining is not null)
            {
                _timedStopDuration = remaining;
                _playerPanel.SetTimedRecordMinutes((int)Math.Ceiling(remaining.Value.TotalMinutes));
                _scheduledCompletionCallback = preservePostAction ? onCompleted : null;
            }

            _sessionBytes = 0;
            _uiTimer.Start();
            RefreshUi();
            _playerPanel.ShowOsd($"● 已续录：{Path.GetFileName(path)}", 2400);
            _setStatus($"已从中断处续录：{path}", AppStatusSeverity.Normal, false);
            return true;
        }
        catch (Exception ex)
        {
            _timedStopDuration = null;
            _scheduledCompletionCallback = null;
            _resumeCompletionCallback = null;
            _setStatus($"续录失败：{ex.Message}", AppStatusSeverity.Error, false);
            return false;
        }
    }

    public RecordingResult? SaveRecoveredSession(string sessionId)
    {
        if (_disposed)
            return null;
        try
        {
            var result = _service.SaveRecoveredSession(sessionId);
            if (result is not null)
                FinalizeAndNotify(result);
            return result;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Recording] 保存中断录像失败：{ex.Message}");
            _setStatus($"保存中断录像失败：{ex.Message}", AppStatusSeverity.Warning, false);
            return null;
        }
    }

    public void DiscardRecoveredSession(string sessionId)
    {
        if (_disposed)
            return;
        _service.DiscardRecoveredSession(sessionId);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _uiTimer.Stop();
        _uiTimer.Dispose();
        _service.RecordingEnded -= OnRecordingEnded;
        _service.Dispose();
        _badge.Dispose();
    }
}
