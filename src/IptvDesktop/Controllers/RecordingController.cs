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
    private bool _stalledWarned;
    private long _lastDiskCheckTick;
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
    }

    public void SetTimedStopMinutes(int minutes)
    {
        _timedStopDuration = minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
        _playerPanel.SetTimedRecordMinutes(minutes);
        var msg = minutes > 0 ? $"已设置定时停录：{minutes} 分钟后自动停止并保存" : "已取消定时停录（手动停止）";
        _playerPanel.ShowOsd(msg, 2400);
        _setStatus(msg, AppStatusSeverity.Normal, false);
    }

    public void SetConvertToMp4(bool enabled, bool notifyIfMissingFfmpeg = false)
    {
        _convertToMp4 = enabled;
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

        _scheduledCompletionCallback = null;
        StartCore(channel, networkCachingMs, $"● 开始录像：{channel.Name}", $"● 正在录像：{channel.Name}");
    }

    public bool StartScheduled(Channel channel, int networkCachingMs, int durationMinutes, Action onCompleted)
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

        return StartCore(
            channel,
            networkCachingMs,
            $"● 已启动定时录像：{channel.Name}（{clamped} 分钟）",
            $"● 定时录像中：{channel.Name}（计划 {clamped} 分钟）");
    }

    private bool StartCore(Channel channel, int networkCachingMs, string osdText, string statusPrefix)
    {
        var freeBytes = RecordingService.GetAvailableDiskBytes(EffectiveDirectory);
        if (freeBytes < MinFreeDiskBytes)
        {
            _scheduledCompletionCallback = null;
            _playerPanel.ShowOsd("磁盘可用空间不足 500 MB，无法开始录像", 3000);
            _setStatus("磁盘可用空间不足 500 MB，请清理空间或更换录像目录", AppStatusSeverity.Warning, false);
            return false;
        }

        try
        {
            _stalledWarned = false;
            _lastDiskCheckTick = Environment.TickCount64;
            var outputPath = _service.Start(channel, _directory, networkCachingMs);
            _uiTimer.Start();
            RefreshUi();
            _playerPanel.ShowOsd(osdText, 2400);
            _setStatus($"{statusPrefix} → {outputPath}", AppStatusSeverity.Normal, false);
            return true;
        }
        catch (Exception ex)
        {
            _scheduledCompletionCallback = null;
            _uiTimer.Stop();
            ResetUi();
            _playerPanel.ShowOsd($"录像启动失败：{ex.Message}", 3200);
            _setStatus($"录像失败：{ex.Message}", AppStatusSeverity.Error, false);
            return false;
        }
    }

    public RecordingResult? Stop(bool silentIfIdle = true)
    {
        _scheduledCompletionCallback = null;
        _uiTimer.Stop();
        var result = _service.Stop();
        ResetUi();

        if (result is null)
        {
            if (!silentIfIdle)
                _setStatus("当前没有正在进行的录像", AppStatusSeverity.Normal, false);
            return null;
        }

        FinalizeAndNotify(result);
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
        _playerPanel.SetRecordingState(true, elapsed);

        if (_timedStopDuration is { } limit && elapsed >= limit)
        {
            var onFinished = _scheduledCompletionCallback;
            _scheduledCompletionCallback = null;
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
            if (RecordingService.GetAvailableDiskBytes(EffectiveDirectory) < MinFreeDiskBytes)
            {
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
