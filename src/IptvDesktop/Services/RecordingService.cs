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
/// 画面零闪烁且不干扰音频回调与实时字幕；若录制期间开启了中文字幕，则同步导出同名 .srt 外挂字幕。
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

    public bool IsRecording => _isRecording && !_disposed;
    public TimeSpan Elapsed => _isRecording ? _clock.Elapsed : TimeSpan.Zero;
    public string? CurrentFilePath => _outputPath;
    public string? CurrentChannelName => _channelName;

    public long CurrentFileBytes
    {
        get
        {
            var path = _outputPath;
            if (!_isRecording || string.IsNullOrEmpty(path))
                return 0;
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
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

    public string Start(Channel channel, string? configuredDirectory, int networkCachingMs = PlayerService.DefaultNetworkCachingMs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_disposed)
            throw new ObjectDisposedException(nameof(RecordingService));

        if (_isRecording)
            Stop(stoppedByError: false, errorMessage: null);

        var dir = ResolveSaveDirectory(configuredDirectory);
        Directory.CreateDirectory(dir);
        var filePath = BuildOutputFilePath(dir, channel.Name, DateTime.Now);

        lock (_gate)
        {
            EnsureLibVlc();
            var media = new Media(_libVlc!, channel.Url, FromType.FromLocation);
            if (channel.Headers.TryGetValue("User-Agent", out var userAgent) && !string.IsNullOrWhiteSpace(userAgent))
                media.AddOption($":http-user-agent={userAgent}");
            if (channel.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
                media.AddOption($":http-referer={referer}");

            var clampedCache = Math.Clamp(networkCachingMs, PlayerService.MinNetworkCachingMs, PlayerService.MaxNetworkCachingMs);
            var normalizedDst = Path.GetFullPath(filePath).Replace('\\', '/').Replace("'", "\\'");
            media.AddOption($":network-caching={clampedCache}");
            media.AddOption($":live-caching={clampedCache}");
            media.AddOption(":http-reconnect");
            media.AddOption(":adaptive-logic=highest");
            media.AddOption(":sout-mux-caching=6000");
            media.AddOption($":sout=#standard{{access=file,mux=ts,dst='{normalizedDst}'}}");
            media.AddOption(":sout-keep");

            var player = new MediaPlayer(_libVlc!);
            player.Playing += OnRecorderPlaying;
            player.EncounteredError += OnRecorderError;
            player.EndReached += OnRecorderEndReached;
            player.Media = media;

            _subtitles.Clear();
            _lastSubtitleText = null;
            _playingOffset = null;
            _media = media;
            _player = player;
            _channelName = channel.Name;
            _outputPath = filePath;
            _clock.Restart();
            _isRecording = true;

            if (!player.Play())
            {
                CleanupLocked();
                throw new InvalidOperationException("无法启动录像推流连接");
            }
        }

        AppLog.Info($"[Record] 开始录像：{channel.Name} -> {filePath}");
        return filePath;
    }

    public void AppendSubtitle(string? chineseText)
    {
        if (!_isRecording || _disposed || string.IsNullOrWhiteSpace(chineseText))
            return;

        var clean = chineseText.Trim();
        lock (_gate)
        {
            if (!_isRecording || string.Equals(_lastSubtitleText, clean, StringComparison.Ordinal))
                return;

            var now = _clock.Elapsed;
            if (_subtitles.Count > 0)
            {
                var last = _subtitles[^1];
                if (now < last.End)
                    _subtitles[^1] = (last.Start, now > last.Start ? now : last.Start + TimeSpan.FromMilliseconds(200), last.Text);
            }

            _subtitles.Add((now, now + TimeSpan.FromSeconds(4), clean));
            _lastSubtitleText = clean;
        }
    }

    public RecordingResult? Stop() => Stop(stoppedByError: false, errorMessage: null);

    private RecordingResult? Stop(bool stoppedByError, string? errorMessage)
    {
        MediaPlayer? player;
        Media? media;
        string? channelName;
        string? outputPath;
        TimeSpan duration;
        TimeSpan? playingOffset;
        List<(TimeSpan Start, TimeSpan End, string Text)> subsSnapshot;

        lock (_gate)
        {
            if (!_isRecording)
                return null;

            _isRecording = false;
            _clock.Stop();
            duration = _clock.Elapsed;
            playingOffset = _playingOffset;
            channelName = _channelName;
            outputPath = _outputPath;
            player = _player;
            media = _media;
            _player = null;
            _media = null;
            _channelName = null;
            _outputPath = null;
            _lastSubtitleText = null;
            _playingOffset = null;
            subsSnapshot = new List<(TimeSpan, TimeSpan, string)>(_subtitles);
            _subtitles.Clear();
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

        if (!string.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
        {
            var trimmedBytes = TrimLeadingAudioOnlyPrefix(outputPath);
            if (trimmedBytes > 0)
                AppLog.Info($"[Record] 已裁去片头纯音频占位段 {trimmedBytes / 1024.0:F1} KB，音视频首帧已对齐");
        }

        string? srtPath = null;
        if (subsSnapshot.Count > 0 && !string.IsNullOrEmpty(outputPath))
        {
            var shift = playingOffset ?? TimeSpan.Zero;
            if (shift > TimeSpan.Zero)
            {
                for (var i = 0; i < subsSnapshot.Count; i++)
                {
                    var item = subsSnapshot[i];
                    var start = item.Start > shift ? item.Start - shift : TimeSpan.Zero;
                    var end = item.End > shift ? item.End - shift : TimeSpan.FromMilliseconds(500);
                    if (end <= start) end = start + TimeSpan.FromMilliseconds(500);
                    subsSnapshot[i] = (start, end, item.Text);
                }
            }
            srtPath = Path.ChangeExtension(outputPath, ".srt");
            TryWriteSrt(srtPath, subsSnapshot);
        }

        long bytes = 0;
        if (!string.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
        {
            try { bytes = new FileInfo(outputPath).Length; } catch { }
        }

        var result = new RecordingResult(
            channelName ?? string.Empty,
            outputPath ?? string.Empty,
            srtPath,
            duration,
            bytes,
            stoppedByError,
            errorMessage);

        AppLog.Info($"[Record] 录像结束：{result.ChannelName} 时长={result.Duration:hh\\:mm\\:ss} 大小={result.FileBytes} 字节 -> {result.VideoFilePath}");
        return result;
    }

    private void OnRecorderPlaying(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_isRecording && _playingOffset is null)
                _playingOffset = _clock.Elapsed;
        }
    }

    private void OnRecorderError(object? sender, EventArgs e)
    {
        _ = Task.Run(() =>
        {
            var result = Stop(stoppedByError: true, errorMessage: "录像流连接出错，已保存已录制内容");
            if (result is not null)
                RecordingEnded?.Invoke(result);
        });
    }

    private void OnRecorderEndReached(object? sender, EventArgs e)
    {
        _ = Task.Run(() =>
        {
            var result = Stop(stoppedByError: true, errorMessage: "直播流已中断，已自动保存已录制内容");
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
    }

    private static void TryWriteSrt(string path, List<(TimeSpan Start, TimeSpan End, string Text)> entries)
    {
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
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 写入外挂字幕 .srt 失败：{ex.Message}");
        }
    }

    private static string FormatSrtTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    /// <summary>
    /// 裁掉 TS 文件开头“只有音频、尚无首个视频关键帧”的纯音频占位前缀（保留 PAT/PMT 表），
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
        Stop(stoppedByError: false, errorMessage: null);
        _disposed = true;
        lock (_gate)
        {
            try { _libVlc?.Dispose(); } catch { }
            _libVlc = null;
        }
    }
}
