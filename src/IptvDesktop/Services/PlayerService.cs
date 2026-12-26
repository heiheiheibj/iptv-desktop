using System.Net.NetworkInformation;
using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Models;
using LibVLCSharp.Shared;
using LibVLCSharp.WinForms;

namespace IptvDesktop.Services;

public sealed class PlayerService : IDisposable
{
    /// <summary>默认网络缓存（毫秒）：3 秒缓冲可更好吸收跨国流抖动。</summary>
    public const int DefaultNetworkCachingMs = 3000;
    public const int MinNetworkCachingMs = 500;
    public const int MaxNetworkCachingMs = 15000;
    private const int MaxAutoReconnectAttempts = 3;
    private const int MaxStallsInWindowForFailover = 4;
    private static readonly TimeSpan StalledReconnectDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RepeatedStallWindow = TimeSpan.FromSeconds(90);
    /// <summary>音量上限：VLC 允许超 100 的软件增益，125 是不失真的实用上限。</summary>
    public const int MaxVolume = 125;

    private readonly VideoView _view;
    private readonly SemaphoreSlim _playGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _mediaLock = new();
    private readonly PlaybackHealthTracker _tracker = new();

    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _currentMedia;
    private Channel? _currentChannel;
    private VlcAudioOutput? _audioOutput;
    private SubtitleOptions _subtitleOptions = new();
    private int _networkCachingMs = DefaultNetworkCachingMs;
    private int _effectiveCachingMs = DefaultNetworkCachingMs;
    private System.Threading.Timer? _healthTimer;
    private long _playGeneration;
    private int _reconnectAttempts;
    private int _reconnectInProgress;
    private int _stallCountInWindow;
    private DateTime _stallWindowStartUtc = DateTime.MinValue;
    private DateTime _stalledSinceUtc = DateTime.MinValue;
    private DateTime _playingSinceUtc = DateTime.MinValue;
    private volatile bool _audioCaptureRequired;
    private volatile bool _failoverRequestedForUrl;
    private volatile bool _isSwitching;
    private volatile bool _isPaused;
    private bool _networkSubscribed;
    private bool _disposed;

    // 音量/静音状态本地持有：libvlc 的应用是异步的，读其内部值会滞后，
    // 快速切换时界面与实际声音错位。UI 一律读本地值，变更时单次下发。
    private int _volume = 100;
    private bool _muted;

    public event EventHandler<string>? Error;
    public event EventHandler? PlaybackStarted;
    public event EventHandler<PlaybackStatusInfo>? StatusChanged;
    public event EventHandler<string>? AudioFallbackNotice;
    public event EventHandler? ChannelSwitching;
    public event EventHandler<bool>? PauseChanged;
    /// <summary>硬解/反交错切换后 LibVLC 与音频回调已重建，字幕管线需重新绑定。</summary>
    public event EventHandler? VideoPipelineRebuilt;

    public bool IsReady => _libVlc is not null && _player is not null && !_disposed;
    public bool IsPaused => _isPaused;
    public VlcAudioOutput? AudioOutput => _audioOutput;
    public Channel? CurrentChannel => _currentChannel;
    public int EffectiveNetworkCachingMs => Volatile.Read(ref _effectiveCachingMs);

    public int Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, MaxVolume);
            _audioOutput?.SetVolumeState(_volume, _muted);
            if (_player is not null && !_disposed)
                _player.Volume = _volume;
        }
    }

    public bool Mute
    {
        get => _muted;
        set
        {
            _muted = value;
            _audioOutput?.SetVolumeState(_volume, _muted);
            if (_player is not null && !_disposed)
                _player.Mute = value;
        }
    }

    public int NetworkCachingMs
    {
        get => Volatile.Read(ref _networkCachingMs);
        set
        {
            var clamped = Math.Clamp(value, MinNetworkCachingMs, MaxNetworkCachingMs);
            Volatile.Write(ref _networkCachingMs, clamped);
            Volatile.Write(ref _effectiveCachingMs, clamped);
        }
    }

    public PlayerService(VideoView view, SubtitleOptions? subtitleOptions = null, int networkCachingMs = DefaultNetworkCachingMs)
    {
        _view = view;
        NetworkCachingMs = networkCachingMs;
        if (subtitleOptions is not null)
        {
            subtitleOptions.Normalize();
            _subtitleOptions = CloneOptions(subtitleOptions);
        }
        else
        {
            _subtitleOptions = SubtitleOptionsStore.Load();
        }
    }

    private static SubtitleOptions CloneOptions(SubtitleOptions source)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(source);
        return System.Text.Json.JsonSerializer.Deserialize<SubtitleOptions>(json) ?? new SubtitleOptions();
    }

    public void UpdateSubtitleOptions(SubtitleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();
        // 保存快照而非外部引用：菜单修改 CaptionController.Options 时不应改掉播放器已应用的配置，
        // 否则 ApplyVideoOptionsAsync 的变化检测会恒为 false，硬解/反交错切换根本不发生。
        _subtitleOptions = CloneOptions(options);
        if (_audioOutput is { IsAttached: true })
        {
            _audioOutput.SetAudioSyncOffsetMs(options.Audio.AudioSyncOffsetMs);
        }
        else if (_player is not null)
        {
            try { _player.SetAudioDelay(options.Audio.AudioSyncOffsetMs * 1000L); } catch { }
        }
    }

    public bool Initialize()
    {
        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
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

            var coreMs = timer.ElapsedMilliseconds;
            var options = BuildLibVlcOptions();
            var optionsMs = timer.ElapsedMilliseconds;
            _libVlc = new LibVLC(options);
            var engineMs = timer.ElapsedMilliseconds;
            _libVlc.Log += OnVlcLog;

            _player = CreateMediaPlayer(_libVlc);
            _audioOutput = TryAttachAudioOutput(_player);

            if (!_networkSubscribed)
            {
                NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                _networkSubscribed = true;
            }

            _healthTimer = new System.Threading.Timer(OnHealthTimerTick, null, 1000, 1000);
            AppLog.Info($"[Player] 初始化耗时(ms)：加载={coreMs} 配置={optionsMs - coreMs} 引擎={engineMs - optionsMs} 播放器={timer.ElapsedMilliseconds - engineMs}");

            // 初始化阶段不把 MediaPlayer 挂到 VideoView：LibVLC 会立即创建原生视频窗口，
            // 该窗口在待机时可能越界盖住频道列表。改为首次播放时再挂载。
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("播放器初始化失败", ex);
            Error?.Invoke(this, $"播放器初始化失败：{ex.Message}");
            return false;
        }
    }

    private string[] BuildLibVlcOptions()
    {
        var pluginDir = Path.Combine(AppContext.BaseDirectory, "vlc", "plugins");
        var options = new List<string>
        {
            "--no-video-title-show",
            $"--network-caching={NetworkCachingMs}",
            $"--live-caching={NetworkCachingMs}",
            "--http-reconnect",
            // 抗卡顿：放宽时钟抖动容忍、限制解码线程避免与 Whisper 抢满 CPU。
            "--clock-jitter=2000",
            "--clock-synchro=0",
            "--avcodec-threads=4",
            "--ipv4"
        };
        // auto 时不传 --avcodec-hw，交由 LibVLC 自行选择；none 强制软解。
        var hw = SubtitleOptions.NormalizeHardwareDecoding(_subtitleOptions.Video.HardwareDecoding);
        if (hw != "auto")
            options.Add($"--avcodec-hw={hw}");
        if (Directory.Exists(pluginDir))
            options.Add($"--plugin-path={pluginDir}");
        VlcTrustStore.AddOptions(options);
        return options.ToArray();
    }

    private VlcAudioOutput? TryAttachAudioOutput(MediaPlayer player)
    {
        if (!_audioCaptureRequired)
        {
            AppLog.Info("[Audio] 未开启实时字幕，运行于 LibVLC 原生音频输出（低抖动直通）");
            return null;
        }

        if (!SubtitleOptions.HasSubtitleAssets(_subtitleOptions))
        {
            AppLog.Info("[Audio] 未检测到字幕模型，运行于纯净播放模式（使用 LibVLC 原生音频输出）");
            return null;
        }

        var audioOutput = new VlcAudioOutput(_subtitleOptions.Audio);
        if (!audioOutput.TryAttach(player))
        {
            audioOutput.Dispose();
            AudioFallbackNotice?.Invoke(this, "NAudio WASAPI 音频输出初始化失败，已自动恢复为播放器原生音频输出。");
            return null;
        }

        audioOutput.SetVolumeState(_volume, _muted);
        audioOutput.AudioOutputFailed += (_, reason) => _ = FallbackToNativeAudioAsync(reason);
        return audioOutput;
    }

    /// <summary>
    /// 按需切换音频采音通路（开启实时字幕时挂载 amem + WASAPI，关闭时退回 LibVLC 原生音频输出）。
    /// 在后台重建 MediaPlayer 并保持当前频道续播。
    /// </summary>
    public Task<bool> SetAudioCaptureRequiredAsync(bool required)
    {
        if (_disposed || _libVlc is null)
            return Task.FromResult(false);

        if (required && !SubtitleOptions.HasSubtitleAssets(_subtitleOptions))
            return Task.FromResult(false);

        if (_audioCaptureRequired == required &&
            (required ? _audioOutput is { IsAttached: true } : _audioOutput is null))
            return Task.FromResult(true);

        return Task.Run(() => SwitchAudioCaptureModeAsync(required));
    }

    private async Task<bool> SwitchAudioCaptureModeAsync(bool required)
    {
        await _playGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var libVlc = _libVlc;
            if (_disposed || libVlc is null)
                return false;

            if (_audioCaptureRequired == required &&
                (required ? _audioOutput is { IsAttached: true } : _audioOutput is null))
                return true;

            _audioCaptureRequired = required;
            MediaPlayer newPlayer;
            VlcAudioOutput? newAudio;
            try
            {
                newPlayer = CreateMediaPlayer(libVlc);
                try
                {
                    newAudio = TryAttachAudioOutput(newPlayer);
                }
                catch
                {
                    newPlayer.Dispose();
                    throw;
                }
                if (required && newAudio is null)
                    _audioCaptureRequired = false;
                newPlayer.Volume = _volume;
                newPlayer.Mute = _muted;
            }
            catch (Exception ex)
            {
                _audioCaptureRequired = !required;
                AppLog.Error("[Audio] 切换音频通路失败，保留原音频输出", ex);
                return false;
            }

            SwapMediaPlayerCore(libVlc, newPlayer, newAudio, _currentChannel, Volatile.Read(ref _effectiveCachingMs));
            AppLog.Info(required
                ? "[Audio] 已按需切换为实时字幕采音通路 (amem + WASAPI)"
                : "[Audio] 已关闭字幕采音，恢复 LibVLC 原生音频输出");
            VideoPipelineRebuilt?.Invoke(this, EventArgs.Empty);
            return !required || _audioOutput is { IsAttached: true };
        }
        finally
        {
            _isSwitching = false;
            _playGate.Release();
        }
    }

    private void SwapMediaPlayerCore(
        LibVLC libVlc,
        MediaPlayer newPlayer,
        VlcAudioOutput? newAudio,
        Channel? channel,
        int cachingMs,
        LibVLC? replaceOldLibVlc = null)
    {
        _isSwitching = true;
        try { _player?.Stop(); } catch { }

        Media? oldMedia;
        lock (_mediaLock)
        {
            oldMedia = _currentMedia;
            _currentMedia = null;
        }
        var oldPlayer = _player;
        var oldAudio = _audioOutput;

        DetachViewForRebuild();
        _libVlc = libVlc;
        _player = newPlayer;
        _audioOutput = newAudio;

        EnsureViewAttached();
        if (channel is not null)
        {
            var media = BuildMedia(libVlc, channel, cachingMs);
            lock (_mediaLock)
            {
                _currentMedia = media;
                newPlayer.Media = media;
            }
            UpdateTracker(t => t.BeginPlay(channel.Name, DateTime.UtcNow));
            newPlayer.Play();
        }

        // LibVLC 的 Play 是异步的，Opening 态 SetPause 会被吞；统一回到播放态并同步 UI。
        if (_isPaused)
        {
            _isPaused = false;
            PauseChanged?.Invoke(this, false);
        }

        oldMedia?.Dispose();
        oldAudio?.Dispose();
        oldPlayer?.Dispose();
        if (replaceOldLibVlc is not null)
        {
            replaceOldLibVlc.Log -= OnVlcLog;
            replaceOldLibVlc.Dispose();
        }
        _isSwitching = false;
    }

    /// <summary>
    /// 应用硬件解码/反交错/画质上限设置。--avcodec-hw 是 LibVLC 实例级参数，切换时必须重建
    /// LibVLC、MediaPlayer 与音频回调，并恢复当前频道播放。
    /// </summary>
    public Task<bool> ApplyVideoOptionsAsync(SubtitleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();

        var hw = SubtitleOptions.NormalizeHardwareDecoding(options.Video.HardwareDecoding);
        var deint = SubtitleOptions.NormalizeDeinterlace(options.Video.Deinterlace);
        var maxRes = SubtitleOptions.NormalizeMaxAdaptiveResolution(options.Video.MaxAdaptiveResolution);
        bool hwChanged = hw != SubtitleOptions.NormalizeHardwareDecoding(_subtitleOptions.Video.HardwareDecoding);
        bool deintChanged = deint != SubtitleOptions.NormalizeDeinterlace(_subtitleOptions.Video.Deinterlace);
        bool resChanged = maxRes != SubtitleOptions.NormalizeMaxAdaptiveResolution(_subtitleOptions.Video.MaxAdaptiveResolution);
        _subtitleOptions = CloneOptions(options);

        if (!hwChanged && !deintChanged && !resChanged)
            return Task.FromResult(true);

        // 必须 Task.Run：libvlc Stop/Dispose 遇到僵死流会阻塞数秒，不能留在 UI 线程执行。
        return Task.Run(() => RebuildVideoPipelineAsync(hw, deint, maxRes));
    }

    private async Task<bool> RebuildVideoPipelineAsync(string hw, string deint, string maxRes)
    {
        await _playGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;

            // 先把新管线完整建好：任何一步失败都保持旧实例可用，绝不把播放器置空。
            LibVLC newLibVlc;
            MediaPlayer newPlayer;
            VlcAudioOutput? newAudio;
            try
            {
                newLibVlc = new LibVLC(BuildLibVlcOptions());
                newLibVlc.Log += OnVlcLog;
                try
                {
                    newPlayer = CreateMediaPlayer(newLibVlc);
                }
                catch
                {
                    newLibVlc.Log -= OnVlcLog;
                    newLibVlc.Dispose();
                    throw;
                }
                try
                {
                    newAudio = TryAttachAudioOutput(newPlayer);
                }
                catch
                {
                    newPlayer.Dispose();
                    newLibVlc.Log -= OnVlcLog;
                    newLibVlc.Dispose();
                    throw;
                }
                newPlayer.Volume = _volume;
                newPlayer.Mute = _muted;
            }
            catch (Exception ex)
            {
                AppLog.Error("[Player] 构建新视频管线失败，保持原设置", ex);
                Error?.Invoke(this, $"切换视频解码设置失败（已保持原设置）：{ex.Message}");
                return false;
            }

            SwapMediaPlayerCore(
                newLibVlc,
                newPlayer,
                newAudio,
                _currentChannel,
                Volatile.Read(ref _effectiveCachingMs),
                replaceOldLibVlc: _libVlc);

            AppLog.Info($"[Player] 视频解码设置已切换：硬解={hw} 反交错={deint} 画质上限={maxRes}");
            VideoPipelineRebuilt?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("[Player] 切换视频解码设置失败", ex);
            Error?.Invoke(this, $"切换视频解码设置失败：{ex.Message}");
            return false;
        }
        finally
        {
            _isSwitching = false;
            _playGate.Release();
        }
    }

    private void DetachViewForRebuild()
    {
        if (_view.IsDisposed)
            return;
        if (_view.InvokeRequired)
            _view.Invoke(new Action(() => { if (!_view.IsDisposed) _view.MediaPlayer = null; }));
        else
            _view.MediaPlayer = null;
    }

    private MediaPlayer CreateMediaPlayer(LibVLC libVlc)
    {
        var player = new MediaPlayer(libVlc);
        player.Opening += (_, _) =>
        {
            if (!_isSwitching)
                UpdateTracker(t => t.OnOpening(DateTime.UtcNow));
        };
        player.Buffering += (_, e) =>
        {
            if (!_isSwitching)
                UpdateTracker(t => t.OnBuffering(e.Cache, DateTime.UtcNow, IsNetworkAvailable()));
        };
        player.Playing += (_, _) =>
        {
            if (_isSwitching)
                return;
            if (_audioOutput is not { IsAttached: true } && _subtitleOptions.Audio.AudioSyncOffsetMs != 0)
            {
                try { player.SetAudioDelay(_subtitleOptions.Audio.AudioSyncOffsetMs * 1000L); } catch { }
            }
            UpdateTracker(t => t.OnPlaying(DateTime.UtcNow));
        };
        player.Paused += (_, _) =>
        {
            if (!_isSwitching && !_isPaused)
                UpdateTracker(t => t.OnPaused(DateTime.UtcNow));
        };
        player.EndReached += (_, _) =>
        {
            if (!_isSwitching)
                UpdateTracker(t => t.OnEndReached(DateTime.UtcNow, IsNetworkAvailable()));
        };
        player.EncounteredError += (_, _) =>
        {
            if (_isSwitching)
                return;
            // StatusChanged 已经负责失败回写和切换线路，重复触发 Error 会误伤刚切换的备用源。
            UpdateTracker(t => t.OnEncounteredError(DateTime.UtcNow, IsNetworkAvailable()));
        };
        player.TimeChanged += (_, e) =>
        {
            if (!_isSwitching)
                UpdateTracker(t => t.OnTimeChanged(e.Time, DateTime.UtcNow));
        };
        return player;
    }

    private async Task FallbackToNativeAudioAsync(string reason)
    {
        if (_disposed || _libVlc is null)
            return;

        await _playGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _libVlc is null)
                return;

            _audioCaptureRequired = false;
            var newPlayer = CreateMediaPlayer(_libVlc);
            newPlayer.Volume = _volume;
            newPlayer.Mute = _muted;
            SwapMediaPlayerCore(_libVlc, newPlayer, newAudio: null, _currentChannel, Volatile.Read(ref _effectiveCachingMs));

            AppLog.Warn($"[Audio] 已降级恢复 LibVLC 原生音频输出：{reason}");
            AudioFallbackNotice?.Invoke(this, $"{reason}，已自动恢复为播放器原生音频输出。");
        }
        catch (Exception ex)
        {
            AppLog.Error("[Audio] 降级恢复 LibVLC 原生音频输出失败", ex);
        }
        finally
        {
            _isSwitching = false;
            _playGate.Release();
        }
    }

    internal static void AddHttpOptions(Media media, Channel channel)
    {
        if (channel.Headers.TryGetValue("User-Agent", out var userAgent) && !string.IsNullOrWhiteSpace(userAgent))
            media.AddOption($":http-user-agent={userAgent}");
        // HTTP 请求头名为 Referer，但 VLC 选项名使用双 r 的 referrer。
        if (channel.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
            media.AddOption($":http-referrer={referer}");
    }

    private Media BuildMedia(LibVLC libVlc, Channel channel, int networkCachingMs)
    {
        var media = new Media(libVlc, channel.Url, FromType.FromLocation);
        AddHttpOptions(media, channel);
        var clamped = Math.Clamp(networkCachingMs, MinNetworkCachingMs, MaxNetworkCachingMs);
        media.AddOption($":network-caching={clamped}");
        media.AddOption($":live-caching={clamped}");
        media.AddOption(":http-reconnect");
        var deint = SubtitleOptions.NormalizeDeinterlace(_subtitleOptions.Video.Deinterlace);
        if (deint != "auto")
            media.AddOption($":deinterlace={(deint == "on" ? "1" : "0")}");

        switch (SubtitleOptions.NormalizeMaxAdaptiveResolution(_subtitleOptions.Video.MaxAdaptiveResolution))
        {
            case "1080":
                media.AddOption(":adaptive-maxwidth=1920");
                media.AddOption(":adaptive-maxheight=1080");
                break;
            case "720":
                media.AddOption(":adaptive-maxwidth=1280");
                media.AddOption(":adaptive-maxheight=720");
                break;
            case "480":
                media.AddOption(":adaptive-maxwidth=854");
                media.AddOption(":adaptive-maxheight=480");
                media.AddOption(":adaptive-logic=rate");
                break;
        }
        return media;
    }

    public Task<bool> InitializeAsync() => Task.Run(Initialize);

    public void SetPaused(bool paused)
    {
        var player = _player;
        if (player is null || _disposed || _currentChannel is null)
            return;

        _isPaused = paused;
        try
        {
            player.SetPause(paused);
            _audioOutput?.SetPaused(paused);
            PauseChanged?.Invoke(this, paused);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"切换暂停失败: {ex.Message}");
        }
    }

    public bool TogglePause()
    {
        var next = !_isPaused;
        SetPaused(next);
        return next;
    }

    public void Play(Channel channel) => _ = PlayAsync(channel);

    /// <summary>
    /// 异步切换频道：将 LibVLC Stop/Play 移出 UI 线程，避免坏源阻塞卡死界面。
    /// 快速连点切台时只执行最后一次请求。
    /// </summary>
    public async Task<bool> ReloadCurrentChannelAsync()
    {
        var channel = _currentChannel;
        if (channel is null || _libVlc is null || _player is null || _disposed)
            return false;
        try
        {
            await PlayAsync(channel).ConfigureAwait(false);
            return ReferenceEquals(channel, _currentChannel);
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(channel, _currentChannel))
                UpdateTracker(t => t.OnEncounteredError(DateTime.UtcNow, IsNetworkAvailable()));
            AppLog.Warn($"[Player] 重新加载频道失败：{ex.GetType().Name}");
            return false;
        }
    }

    public Task PlayAsync(Channel channel)
    {
        if (_libVlc is null || _player is null || _disposed)
            throw new InvalidOperationException("播放器尚未初始化，请检查 VLC 运行库。");

        var generation = Interlocked.Increment(ref _playGeneration);
        Interlocked.Exchange(ref _reconnectAttempts, 0);
        Interlocked.Exchange(ref _stallCountInWindow, 0);
        _stallWindowStartUtc = DateTime.MinValue;
        _failoverRequestedForUrl = false;
        var cachingMs = NetworkCachingMs;
        Volatile.Write(ref _effectiveCachingMs, cachingMs);
        _stalledSinceUtc = DateTime.MinValue;
        _playingSinceUtc = DateTime.MinValue;
        // 必须 Task.Run：信号量空闲时 await WaitAsync() 会在调用线程（UI 线程）上同步继续，
        // 里面的 libvlc Stop() 遇到僵死流（断流、UDP 黑洞）会阻塞数秒以上 → UI 白屏无响应。
        // 校验与代次登记留在调用线程，其余全部强制到线程池。
        return Task.Run(() => PlayCoreAsync(channel, generation, cachingMs));
    }

    private async Task PlayCoreAsync(Channel channel, long generation, int? cachingOverrideMs = null)
    {
        await _playGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var player = _player;
            var libVlc = _libVlc;
            if (_disposed || player is null || libVlc is null || generation != Volatile.Read(ref _playGeneration))
                return;

            _isSwitching = true;
            if (_isPaused)
            {
                _isPaused = false;
                PauseChanged?.Invoke(this, false);
            }

            EnsureViewAttached();

            ChannelSwitching?.Invoke(this, EventArgs.Empty);
            player.Stop();
            _audioOutput?.SetPaused(false);
            _audioOutput?.ClearBuffers();

            Media? oldMedia;
            lock (_mediaLock)
            {
                oldMedia = _currentMedia;
                _currentMedia = null;
            }
            oldMedia?.Dispose();

            if (_disposed || generation != Volatile.Read(ref _playGeneration))
                return;

            _currentChannel = channel;
            var media = BuildMedia(libVlc, channel, cachingOverrideMs ?? NetworkCachingMs);

            lock (_mediaLock)
            {
                _currentMedia = media;
                player.Media = media;
            }

            UpdateTracker(t => t.BeginPlay(channel.Name, DateTime.UtcNow));
            // 必须在 Play() 之后才解除切换标记：否则旧媒体的迟到错误事件会误报成新频道故障。
            if (!player.Play())
                throw new InvalidOperationException("播放器未能启动该线路");
            _isSwitching = false;

            _audioOutput?.SetVolumeState(_volume, _muted);
            player.Volume = _volume;
            player.Mute = _muted;
        }
        finally
        {
            _isSwitching = false;
            _playGate.Release();
        }
    }

    private void EnsureViewAttached()
    {
        if (_view.IsDisposed)
            return;
        if (_view.InvokeRequired)
            _view.Invoke(EnsureViewAttachedOnUiThread);
        else
            EnsureViewAttachedOnUiThread();
    }

    private void EnsureViewAttachedOnUiThread()
    {
        if (!_view.IsDisposed && !ReferenceEquals(_view.MediaPlayer, _player))
            _view.MediaPlayer = _player;
    }

    private void DetachView(long generation)
    {
        if (_view.IsDisposed)
            return;
        if (_view.InvokeRequired)
            _view.BeginInvoke(() => DetachViewOnUiThread(generation));
        else
            DetachViewOnUiThread(generation);
    }

    private void DetachViewOnUiThread(long generation)
    {
        // 迟到的 detach 不得摘掉新一轮播放已重新挂载的 view（否则画面变黑）。
        if (!_view.IsDisposed && generation == Volatile.Read(ref _playGeneration))
            _view.MediaPlayer = null;
    }

    public string? TakeSnapshot(string? directory = null, string? channelName = null)
    {
        if (_player is null || _disposed || _currentChannel is null)
            return null;

        var dir = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "IPTV截图")
            : directory.Trim();
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(AppContext.BaseDirectory, "Snapshots");

        try
        {
            Directory.CreateDirectory(dir);
            var rawName = string.IsNullOrWhiteSpace(channelName) ? _currentChannel.Name : channelName;
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string(rawName.Trim().Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray());
            if (string.IsNullOrWhiteSpace(safe))
                safe = "channel";
            if (safe.Length > 48)
                safe = safe[..48].TrimEnd();

            var path = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyyMMdd-HHmmss}.png");
            return _player.TakeSnapshot(0, path, 0, 0) && File.Exists(path) ? path : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Player] 画面截图失败：{ex.Message}");
            return null;
        }
    }

    public void Stop()
    {
        if (_player is null || _disposed)
            return;
        var generation = Interlocked.Increment(ref _playGeneration);
        Interlocked.Exchange(ref _reconnectAttempts, 0);
        Interlocked.Exchange(ref _stallCountInWindow, 0);
        _stallWindowStartUtc = DateTime.MinValue;
        _failoverRequestedForUrl = false;
        Volatile.Write(ref _effectiveCachingMs, NetworkCachingMs);
        _stalledSinceUtc = DateTime.MinValue;
        _playingSinceUtc = DateTime.MinValue;
        _currentChannel = null;
        if (_isPaused)
        {
            _isPaused = false;
            PauseChanged?.Invoke(this, false);
        }
        _audioOutput?.SetPaused(false);
        _audioOutput?.ClearBuffers();
        ChannelSwitching?.Invoke(this, EventArgs.Empty);
        UpdateTracker(t => t.Stop());
        DetachView(generation);
        _ = Task.Run(async () =>
        {
            await _playGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 与换台共用同一把锁，避免校验通过后才执行的 Stop 停掉新频道。
                if (_disposed || generation != Volatile.Read(ref _playGeneration))
                    return;
                _player?.Stop();
                _audioOutput?.ClearBuffers();
            }
            catch { }
            finally { _playGate.Release(); }
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Interlocked.Increment(ref _playGeneration);
        try
        {
            _healthTimer?.Dispose();
            _healthTimer = null;

            if (_networkSubscribed)
            {
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                _networkSubscribed = false;
            }

            if (_libVlc is not null)
                _libVlc.Log -= OnVlcLog;

            if (_view.MediaPlayer is not null)
                _view.MediaPlayer = null;
            // 在后台触发 Stop，最多等 500ms 避免关闭窗口卡死。
            var stopTask = Task.Run(() =>
            {
                try
                {
                    _player?.Stop();
                    Media? media;
                    lock (_mediaLock)
                    {
                        media = _currentMedia;
                        _currentMedia = null;
                    }
                    media?.Dispose();
                    _player?.Dispose();
                    _audioOutput?.Dispose();
                    _audioOutput = null;
                    _libVlc?.Dispose();
                }
                catch
                {
                }
            });
            stopTask.Wait(500);
        }
        catch
        {
            // 退出时忽略播放器清理异常。
        }
    }

    private void OnVlcLog(object? sender, LogEventArgs e)
    {
        if (_disposed || _isSwitching)
            return;
        if (e.Level is not (LogLevel.Error or LogLevel.Warning))
            return;
        var text = string.IsNullOrWhiteSpace(e.Module) ? e.Message : $"{e.Module}: {e.Message}";
        lock (_stateLock)
        {
            _tracker.OnLogMessage(true, text, DateTime.UtcNow);
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (_disposed || _isSwitching)
            return;
        EvaluateCurrentHealth(e.IsAvailable);
    }

    private void OnHealthTimerTick(object? state)
    {
        if (_disposed || _isSwitching)
            return;
        EvaluateCurrentHealth(IsNetworkAvailable());
    }

    private void EvaluateCurrentHealth(bool isNetworkAvailable)
    {
        var player = _player;
        if (player is null || _disposed || _isSwitching || _isPaused)
            return;

        PlaybackSnapshot snapshot;
        try
        {
            var mappedState = player.State switch
            {
                VLCState.Opening => PlaybackHealthState.Connecting,
                VLCState.Buffering => PlaybackHealthState.Buffering,
                VLCState.Playing => PlaybackHealthState.Playing,
                VLCState.Paused => PlaybackHealthState.Paused,
                VLCState.Ended => PlaybackHealthState.Ended,
                VLCState.Error => PlaybackHealthState.Error,
                _ => PlaybackHealthState.Idle
            };

            var timeMs = player.Time;
            var readBytes = 0;
            var displayedPictures = 0;
            var playedAudioBuffers = 0;
            var inputBitrate = 0f;

            lock (_mediaLock)
            {
                if (_currentMedia is not null)
                {
                    var stats = _currentMedia.Statistics;
                    readBytes = stats.ReadBytes;
                    displayedPictures = stats.DisplayedPictures;
                    playedAudioBuffers = stats.PlayedAudioBuffers;
                    inputBitrate = stats.InputBitrate;
                }
            }

            snapshot = new PlaybackSnapshot(
                mappedState,
                timeMs,
                readBytes,
                displayedPictures,
                playedAudioBuffers,
                inputBitrate);
        }
        catch
        {
            return;
        }

        UpdateTracker(t => t.EvaluateHealth(snapshot, DateTime.UtcNow, isNetworkAvailable));
        EvaluateAutoReconnect(isNetworkAvailable);
    }

    private PlaybackStatusInfo? UpdateTracker(Func<PlaybackHealthTracker, PlaybackStatusInfo?> action)
    {
        PlaybackStatusInfo? info;
        PlaybackHealthState? state;
        bool started;
        lock (_stateLock)
        {
            if (_disposed)
                return null;
            var confirmed = _tracker.PlaybackConfirmed;
            info = action(_tracker);
            started = !confirmed && _tracker.PlaybackConfirmed;
            state = _tracker.CurrentStatus?.State;
        }

        var now = DateTime.UtcNow;
        if (state == PlaybackHealthState.Playing)
        {
            _stalledSinceUtc = DateTime.MinValue;
            if (_playingSinceUtc == DateTime.MinValue)
                _playingSinceUtc = now;
            else if ((now - _playingSinceUtc).TotalSeconds >= 4)
                Interlocked.Exchange(ref _reconnectAttempts, 0);
        }
        else
        {
            _playingSinceUtc = DateTime.MinValue;
            if (state == PlaybackHealthState.Stalled && _stalledSinceUtc == DateTime.MinValue)
                _stalledSinceUtc = now;
            else if (state is not PlaybackHealthState.Stalled)
                _stalledSinceUtc = DateTime.MinValue;
        }

        // VLC 的 Playing 和时间推进可能先后到达，恢复暂停也会收到 Playing。每次开流只确认一次。
        if (started && !_disposed)
            PlaybackStarted?.Invoke(this, EventArgs.Empty);
        if (info is not null && !_disposed)
            StatusChanged?.Invoke(this, info);
        return info;
    }

    private void EvaluateAutoReconnect(bool isNetworkAvailable)
    {
        if (_disposed || _isPaused || _isSwitching || !isNetworkAvailable)
            return;

        var channel = _currentChannel;
        if (channel is null)
            return;

        PlaybackHealthState? state;
        lock (_stateLock)
            state = _tracker.CurrentStatus?.State;

        bool shouldReconnect = state == PlaybackHealthState.Ended ||
                               (state == PlaybackHealthState.Stalled &&
                                _stalledSinceUtc != DateTime.MinValue &&
                                DateTime.UtcNow - _stalledSinceUtc >= StalledReconnectDelay);
        if (!shouldReconnect)
            return;

        if (Volatile.Read(ref _reconnectInProgress) != 0)
            return;

        if (state == PlaybackHealthState.Stalled)
        {
            var now = DateTime.UtcNow;
            if (_stallWindowStartUtc == DateTime.MinValue || now - _stallWindowStartUtc > RepeatedStallWindow)
            {
                _stallWindowStartUtc = now;
                Interlocked.Exchange(ref _stallCountInWindow, 1);
            }
            else
            {
                Interlocked.Increment(ref _stallCountInWindow);
            }
        }

        if (Volatile.Read(ref _reconnectAttempts) >= MaxAutoReconnectAttempts ||
            Volatile.Read(ref _stallCountInWindow) >= MaxStallsInWindowForFailover)
        {
            if (!_failoverRequestedForUrl)
            {
                _failoverRequestedForUrl = true;
                StatusChanged?.Invoke(this, new PlaybackStatusInfo(
                    PlaybackHealthState.Stalled,
                    $"当前线路持续卡顿且重连未恢复，正在尝试切换备用源：{channel.Name}",
                    IsFault: true,
                    IsFatal: true));
            }
            return;
        }
        if (Interlocked.CompareExchange(ref _reconnectInProgress, 1, 0) != 0)
            return;

        var attempt = Interlocked.Increment(ref _reconnectAttempts);
        if (attempt > MaxAutoReconnectAttempts)
        {
            Volatile.Write(ref _reconnectInProgress, 0);
            return;
        }

        var generation = Volatile.Read(ref _playGeneration);
        var escalatedCachingMs = ComputeNextCachingMs(Volatile.Read(ref _effectiveCachingMs), attempt);
        Volatile.Write(ref _effectiveCachingMs, escalatedCachingMs);
        _stalledSinceUtc = DateTime.MinValue;
        var cacheTip = escalatedCachingMs > NetworkCachingMs
            ? $" · 缓冲自动调升至 {escalatedCachingMs / 1000.0:0.#}s"
            : string.Empty;
        StatusChanged?.Invoke(this, new PlaybackStatusInfo(
            PlaybackHealthState.Connecting,
            $"直播流波动，正在自动重连（第 {attempt}/{MaxAutoReconnectAttempts} 次{cacheTip}）：{channel.Name}",
            IsFault: true,
            IsFatal: false));

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(attempt == 1 ? 800 : 2000).ConfigureAwait(false);
                if (_disposed || _isPaused || generation != Volatile.Read(ref _playGeneration))
                    return;
                await PlayCoreAsync(channel, generation, escalatedCachingMs).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[Player] 自动重连失败：{ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _reconnectInProgress, 0);
            }
        });
    }

    internal static int ComputeNextCachingMs(int currentCachingMs, int attempt)
    {
        var baseMs = Math.Clamp(currentCachingMs, MinNetworkCachingMs, MaxNetworkCachingMs);
        var stepped = attempt <= 1
            ? Math.Max(baseMs + 2000, baseMs * 3 / 2)
            : baseMs + 3000;
        return Math.Clamp(stepped, MinNetworkCachingMs, MaxNetworkCachingMs);
    }

    private static bool IsNetworkAvailable()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return true;
        }
    }
}
