namespace IptvDesktop.Services;

public enum PlaybackHealthState
{
    Idle,
    Connecting,
    Buffering,
    Playing,
    Paused,
    Stalled,
    Ended,
    Error
}

public sealed record PlaybackStatusInfo(
    PlaybackHealthState State,
    string Message,
    bool IsFault = false,
    bool IsFatal = false);

public readonly record struct PlaybackSnapshot(
    PlaybackHealthState PlayerState,
    long TimeMs,
    int ReadBytes,
    int DisplayedPictures,
    int PlayedAudioBuffers,
    float InputBitrate);

/// <summary>
/// 跟踪播放器生命周期与帧/流量推进状态，识别“假暂停”（缓冲卡顿、静默断流、连接超时、直播流结束）并输出可读故障信息。
/// </summary>
public sealed class PlaybackHealthTracker
{
    private static readonly TimeSpan ConnectSlowThreshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BufferingFaultDelay = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan BufferingStallThreshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PlayingStallThreshold = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LogFreshnessWindow = TimeSpan.FromSeconds(8);

    private string? _channelName;
    private PlaybackHealthState _state = PlaybackHealthState.Idle;
    private PlaybackStatusInfo? _lastEmitted;

    private bool _hasRenderedProgress;
    private bool _hasStatsBaseline;
    private bool _isBuffering;
    private float _lastBufferCache;
    private DateTime _connectStartedUtc;
    private DateTime? _bufferingSinceUtc;
    private DateTime _bufferingProgressUtc;
    private DateTime _lastProgressUtc;
    private DateTime _lastNetworkReadUtc;

    private long _lastTimeMs = -1;
    private int _lastReadBytes;
    private int _lastDisplayedPictures;
    private int _lastPlayedAudioBuffers;

    private string? _recentLogDetail;
    private DateTime _recentLogUtc;

    public PlaybackStatusInfo? CurrentStatus => _lastEmitted;

    public PlaybackStatusInfo BeginPlay(string channelName, DateTime utcNow)
    {
        _channelName = channelName;
        _state = PlaybackHealthState.Connecting;
        _hasRenderedProgress = false;
        _hasStatsBaseline = false;
        _isBuffering = false;
        _lastBufferCache = 0f;
        _connectStartedUtc = utcNow;
        _bufferingSinceUtc = null;
        _bufferingProgressUtc = utcNow;
        _lastProgressUtc = utcNow;
        _lastNetworkReadUtc = utcNow;
        _lastTimeMs = -1;
        _lastReadBytes = 0;
        _lastDisplayedPictures = 0;
        _lastPlayedAudioBuffers = 0;
        _recentLogDetail = null;
        _recentLogUtc = default;

        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Connecting,
            $"正在连接：{channelName}",
            IsFault: false,
            IsFatal: false))!;
    }

    public PlaybackStatusInfo? Stop()
    {
        _channelName = null;
        _state = PlaybackHealthState.Idle;
        _hasRenderedProgress = false;
        _hasStatsBaseline = false;
        _isBuffering = false;
        _bufferingSinceUtc = null;
        _recentLogDetail = null;
        return Emit(new PlaybackStatusInfo(PlaybackHealthState.Idle, "已停止播放"));
    }

    public PlaybackStatusInfo? OnOpening(DateTime utcNow)
    {
        if (_channelName is null || _state is PlaybackHealthState.Ended or PlaybackHealthState.Error)
            return null;

        if (!_hasRenderedProgress)
        {
            _connectStartedUtc = utcNow;
            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Connecting,
                $"正在连接：{_channelName}"));
        }

        return null;
    }

    public PlaybackStatusInfo? OnPlaying(DateTime utcNow)
    {
        if (_channelName is null)
            return null;

        _isBuffering = false;
        _bufferingSinceUtc = null;
        _lastProgressUtc = utcNow;
        _state = PlaybackHealthState.Playing;
        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Playing,
            $"正在播放：{_channelName}"));
    }

    public PlaybackStatusInfo? OnBuffering(float cachePercent, DateTime utcNow, bool isNetworkAvailable)
    {
        if (_channelName is null || _state is PlaybackHealthState.Ended or PlaybackHealthState.Error)
            return null;

        var clamped = Math.Clamp(cachePercent, 0f, 100f);
        if (clamped >= 99.5f)
        {
            _isBuffering = false;
            _bufferingSinceUtc = null;
            if (_state is PlaybackHealthState.Buffering or PlaybackHealthState.Stalled)
            {
                _lastProgressUtc = utcNow;
                _state = PlaybackHealthState.Playing;
                return Emit(new PlaybackStatusInfo(
                    PlaybackHealthState.Playing,
                    $"正在播放：{_channelName}"));
            }
            return null;
        }

        if (!_isBuffering)
        {
            _isBuffering = true;
            _hasStatsBaseline = false;
            _bufferingSinceUtc = utcNow;
            _bufferingProgressUtc = utcNow;
            _lastBufferCache = clamped;
        }
        else if (Math.Abs(clamped - _lastBufferCache) >= 1f)
        {
            _lastBufferCache = clamped;
            _bufferingProgressUtc = utcNow;
        }

        if (_hasRenderedProgress && _bufferingSinceUtc is { } since && utcNow - since >= BufferingFaultDelay)
        {
            return BuildBufferingStatus(utcNow, isNetworkAvailable);
        }

        return null;
    }

    public PlaybackStatusInfo? OnTimeChanged(long timeMs, DateTime utcNow)
    {
        if (_channelName is null || _state is PlaybackHealthState.Ended or PlaybackHealthState.Error)
            return null;

        var advanced = timeMs > 0 && timeMs != _lastTimeMs;
        if (timeMs > 0)
            _lastTimeMs = timeMs;

        if (!advanced && _hasRenderedProgress)
            return null;

        _hasRenderedProgress = true;
        _isBuffering = false;
        _bufferingSinceUtc = null;
        _lastProgressUtc = utcNow;
        _state = PlaybackHealthState.Playing;
        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Playing,
            $"正在播放：{_channelName}"));
    }

    public PlaybackStatusInfo? OnPaused(DateTime utcNow)
    {
        if (_channelName is null || _state is PlaybackHealthState.Idle or PlaybackHealthState.Ended or PlaybackHealthState.Error)
            return null;

        _state = PlaybackHealthState.Stalled;
        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Stalled,
            "播放意外暂停，可能受网络或码流中断影响",
            IsFault: true,
            IsFatal: false));
    }

    public PlaybackStatusInfo? OnEndReached(DateTime utcNow, bool isNetworkAvailable)
    {
        if (_channelName is null)
            return null;

        _isBuffering = false;
        _bufferingSinceUtc = null;
        _state = PlaybackHealthState.Ended;

        string message;
        if (!isNetworkAvailable)
        {
            message = "本地网络已断开，播放已中断";
        }
        else if (GetFreshLogDetail(utcNow) is { } detail)
        {
            message = $"直播流已中断：{detail}";
        }
        else
        {
            message = "直播流已中断：服务器断开连接或节目源结束";
        }

        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Ended,
            message,
            IsFault: true,
            IsFatal: true));
    }

    public PlaybackStatusInfo? OnEncounteredError(DateTime utcNow, bool isNetworkAvailable)
    {
        if (_channelName is null)
            return null;

        _isBuffering = false;
        _bufferingSinceUtc = null;
        _state = PlaybackHealthState.Error;

        string message;
        if (!isNetworkAvailable)
        {
            message = "本地网络已断开，无法播放";
        }
        else if (GetFreshLogDetail(utcNow) is { } detail)
        {
            message = $"播放出错：{detail}";
        }
        else
        {
            message = "播放出错：地址不可达、格式不支持或请求头被拒绝";
        }

        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Error,
            message,
            IsFault: true,
            IsFatal: true));
    }

    public void OnLogMessage(bool isErrorOrWarning, string? message, DateTime utcNow)
    {
        if (!isErrorOrWarning || string.IsNullOrWhiteSpace(message))
            return;

        var classified = ClassifyLogMessage(message);
        if (classified is not null)
        {
            _recentLogDetail = classified;
            _recentLogUtc = utcNow;
        }
    }

    public PlaybackStatusInfo? EvaluateHealth(PlaybackSnapshot snapshot, DateTime utcNow, bool isNetworkAvailable)
    {
        if (_channelName is null || _state is PlaybackHealthState.Idle or PlaybackHealthState.Ended or PlaybackHealthState.Error)
            return null;

        if (!isNetworkAvailable)
        {
            _state = _hasRenderedProgress ? PlaybackHealthState.Stalled : PlaybackHealthState.Connecting;
            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Stalled,
                "本地网络已断开，无法接收信号",
                IsFault: true,
                IsFatal: false));
        }

        var readIncreased = _hasStatsBaseline && snapshot.ReadBytes > _lastReadBytes;
        if (!_hasStatsBaseline || readIncreased)
        {
            _lastReadBytes = snapshot.ReadBytes;
            if (readIncreased)
                _lastNetworkReadUtc = utcNow;
        }

        var timeAdvanced = snapshot.TimeMs > 0 && snapshot.TimeMs != _lastTimeMs;
        var renderProgressed =
            timeAdvanced ||
            (_hasStatsBaseline &&
             (snapshot.DisplayedPictures > _lastDisplayedPictures ||
              snapshot.PlayedAudioBuffers > _lastPlayedAudioBuffers));

        if (snapshot.TimeMs > 0)
            _lastTimeMs = snapshot.TimeMs;
        if (!_hasStatsBaseline || snapshot.DisplayedPictures > _lastDisplayedPictures)
            _lastDisplayedPictures = snapshot.DisplayedPictures;
        if (!_hasStatsBaseline || snapshot.PlayedAudioBuffers > _lastPlayedAudioBuffers)
            _lastPlayedAudioBuffers = snapshot.PlayedAudioBuffers;
        _hasStatsBaseline = true;

        if (renderProgressed)
        {
            _hasRenderedProgress = true;
            _isBuffering = false;
            _bufferingSinceUtc = null;
            _lastProgressUtc = utcNow;
            _state = PlaybackHealthState.Playing;
            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Playing,
                $"正在播放：{_channelName}"));
        }

        if (snapshot.PlayerState == PlaybackHealthState.Error)
            return OnEncounteredError(utcNow, isNetworkAvailable);

        if (snapshot.PlayerState == PlaybackHealthState.Ended)
            return OnEndReached(utcNow, isNetworkAvailable);

        if (snapshot.PlayerState == PlaybackHealthState.Paused)
            return OnPaused(utcNow);

        if (_isBuffering || snapshot.PlayerState == PlaybackHealthState.Buffering)
        {
            _bufferingSinceUtc ??= utcNow;
            if (utcNow - _bufferingSinceUtc.Value >= BufferingFaultDelay)
                return BuildBufferingStatus(utcNow, isNetworkAvailable);
            return null;
        }

        if (!_hasRenderedProgress)
        {
            if (utcNow - _connectStartedUtc >= ConnectSlowThreshold)
            {
                _state = PlaybackHealthState.Stalled;
                var detail = GetFreshLogDetail(utcNow);
                var msg = detail is not null
                    ? $"连接较慢（{detail}），正在等待响应…"
                    : "连接超时较慢，正在等待网络响应…";
                return Emit(new PlaybackStatusInfo(
                    PlaybackHealthState.Stalled,
                    msg,
                    IsFault: true,
                    IsFatal: false));
            }
            return null;
        }

        if (utcNow - _lastProgressUtc >= PlayingStallThreshold)
        {
            _state = PlaybackHealthState.Stalled;
            var detail = GetFreshLogDetail(utcNow);
            string msg;
            if (!readIncreased && snapshot.InputBitrate <= 0.001f && utcNow - _lastNetworkReadUtc >= PlayingStallThreshold)
            {
                msg = detail is not null
                    ? $"网络接收中断（{detail}），画面已停滞"
                    : "网络接收中断，画面已停滞";
            }
            else
            {
                msg = detail is not null
                    ? $"码流卡顿（{detail}），画面已停滞"
                    : "码流解码卡顿，画面已停滞";
            }

            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Stalled,
                msg,
                IsFault: true,
                IsFatal: false));
        }

        return null;
    }

    public static string? ClassifyLogMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (raw.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return "鉴权失败 (HTTP 401)";

        if (raw.Contains("403", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
            return "访问被拒绝 (HTTP 403)";

        if (raw.Contains("404", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
            return "地址不存在 (HTTP 404)";

        if (raw.Contains("502", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("503", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("504", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("500", StringComparison.OrdinalIgnoreCase))
            return "源站服务异常 (HTTP 5xx)";

        if (raw.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "网络连接超时";

        if (raw.Contains("tls", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("ssl", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            return "TLS/证书握手失败";

        if (raw.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("network is unreachable", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("cannot resolve", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("name or service not known", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("host not found", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("getaddrinfo", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("connection failed", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("failed to connect", StringComparison.OrdinalIgnoreCase))
            return "网络连接失败或域名无法解析";

        if (raw.Contains("codec", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("decoder", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("demux", StringComparison.OrdinalIgnoreCase))
            return "码流解析或解码异常";

        return null;
    }

    private PlaybackStatusInfo? BuildBufferingStatus(DateTime utcNow, bool isNetworkAvailable)
    {
        if (!isNetworkAvailable)
        {
            _state = PlaybackHealthState.Stalled;
            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Stalled,
                "本地网络已断开，缓冲暂停",
                IsFault: true,
                IsFatal: false));
        }

        if (utcNow - _bufferingProgressUtc >= BufferingStallThreshold &&
            utcNow - _lastNetworkReadUtc >= BufferingStallThreshold)
        {
            _state = PlaybackHealthState.Stalled;
            var detail = GetFreshLogDetail(utcNow);
            var msg = detail is not null
                ? $"网络缓冲停滞（{detail}）"
                : "网络缓冲停滞，请检查网络或切换频道";
            return Emit(new PlaybackStatusInfo(
                PlaybackHealthState.Stalled,
                msg,
                IsFault: true,
                IsFatal: false));
        }

        _state = PlaybackHealthState.Buffering;
        var pct = (int)Math.Round(_lastBufferCache);
        var bufferMsg = pct > 0
            ? $"网络缓冲中 ({pct}%)，画面可能暂停"
            : "网络缓冲中，画面可能暂停";
        return Emit(new PlaybackStatusInfo(
            PlaybackHealthState.Buffering,
            bufferMsg,
            IsFault: true,
            IsFatal: false));
    }

    private string? GetFreshLogDetail(DateTime utcNow)
    {
        if (_recentLogDetail is null || utcNow - _recentLogUtc > LogFreshnessWindow)
            return null;
        return _recentLogDetail;
    }

    private PlaybackStatusInfo? Emit(PlaybackStatusInfo candidate)
    {
        if (_lastEmitted == candidate)
            return null;
        _lastEmitted = candidate;
        return candidate;
    }
}
