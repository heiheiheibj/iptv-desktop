using LibVLCSharp.Shared;
using LibVLCSharp.WinForms;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public sealed class PlayerService : IDisposable
{
    private readonly VideoView _view;
    private readonly SemaphoreSlim _playGate = new(1, 1);
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _currentMedia;
    private long _playGeneration;
    private bool _disposed;

    // 音量/静音状态本地持有：libvlc 的应用是异步的，读其内部值会滞后，
    // 快速切换时界面与实际声音错位。UI 一律读本地值，变更时单次下发。
    private int _volume = 100;
    private bool _muted;

    public event EventHandler<string>? Error;
    public event EventHandler? PlaybackStarted;

    public bool IsReady => _libVlc is not null && _player is not null && !_disposed;

    public int Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 125);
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
            if (_player is not null && !_disposed)
                _player.Mute = value;
        }
    }

    public PlayerService(VideoView view) => _view = view;

    public bool Initialize()
    {
        try
        {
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

            var options = new List<string>
            {
                "--no-video-title-show",
                "--network-caching=1000"
            };
            if (Directory.Exists(pluginDir))
                options.Add($"--plugin-path={pluginDir}");

            _libVlc = new LibVLC(options.ToArray());
            _player = new MediaPlayer(_libVlc);
            _player.EncounteredError += (_, _) =>
                Error?.Invoke(this, "播放出错：地址不可达、格式不支持或请求头被拒绝。");
            _player.Playing += (_, _) => PlaybackStarted?.Invoke(this, EventArgs.Empty);

            if (_view.InvokeRequired)
                _view.Invoke(() => _view.MediaPlayer = _player);
            else
                _view.MediaPlayer = _player;
            return true;
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, $"播放器初始化失败：{ex.Message}");
            return false;
        }
    }

    public Task<bool> InitializeAsync() => Task.Run(Initialize);

    public void Play(Channel channel) => _ = PlayAsync(channel);

    /// <summary>
    /// 异步切换频道：将 LibVLC Stop/Play 移出 UI 线程，避免坏源阻塞卡死界面。
    /// 快速连点切台时只执行最后一次请求。
    /// </summary>
    public async Task PlayAsync(Channel channel)
    {
        if (_libVlc is null || _player is null || _disposed)
            throw new InvalidOperationException("播放器尚未初始化，请检查 VLC 运行库。");

        var generation = Interlocked.Increment(ref _playGeneration);
        await _playGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || generation != Volatile.Read(ref _playGeneration))
                return;

            _player.Stop();
            _currentMedia?.Dispose();

            if (_disposed || generation != Volatile.Read(ref _playGeneration))
                return;

            var media = new Media(_libVlc, channel.Url, FromType.FromLocation);
            if (channel.Headers.TryGetValue("User-Agent", out var userAgent) && !string.IsNullOrWhiteSpace(userAgent))
                media.AddOption($":http-user-agent={userAgent}");
            if (channel.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
                media.AddOption($":http-referer={referer}");
            media.AddOption(":network-caching=1000");

            _currentMedia = media;
            _player.Media = media;
            _player.Play();

            _player.Volume = _volume;
            _player.Mute = _muted;
        }
        finally
        {
            _playGate.Release();
        }
    }

    public void Stop()
    {
        if (_player is null || _disposed)
            return;
        Interlocked.Increment(ref _playGeneration);
        _ = Task.Run(() =>
        {
            try { _player?.Stop(); } catch { }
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
            if (_view.MediaPlayer is not null)
                _view.MediaPlayer = null;
            // 在后台触发 Stop，最多等 500ms 避免关闭窗口卡死。
            var stopTask = Task.Run(() =>
            {
                try
                {
                    _player?.Stop();
                    _currentMedia?.Dispose();
                    _player?.Dispose();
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
}
