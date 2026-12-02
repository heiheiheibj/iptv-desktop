using System.Collections.Concurrent;
using System.Diagnostics;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop;

public partial class MainForm : Form, IMessageFilter
{
    private const int WmKeyDown = 0x0100;

    private readonly HttpClient _httpClient = CatalogService.CreateHttpClient();
    private readonly CatalogService _catalogService;
    private readonly ChannelChecker _checker;
    private readonly List<Channel> _view = new();
    private IReadOnlyDictionary<string, CheckResult> _results = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _logoCts;
    private CancellationTokenSource? _filterCts;
    private long _filterGeneration;
    private Catalog? _catalog;
    private PlayerService? _player;
    private string? _gridSortColumn;
    private bool _gridSortAscending = true;
    private bool _isFullscreen;
    private FormWindowState _savedWindowState;
    private FormBorderStyle _savedBorderStyle;
    private Rectangle _savedBounds;
    private Padding _savedPlayerPadding;
    private Padding _savedContent2Padding;

    public MainForm()
    {
        InitializeComponent();
        KeyPreview = true;

        _catalogService = new CatalogService(_httpClient);
        _checker = new ChannelChecker(_httpClient);

        _grid.ResultProvider = channel =>
            _results.TryGetValue(channel.Id, out var result) ? result : null;

        _filterPanel.Changed += (_, _) => _ = ApplyFilterAsync();
        _grid.ChannelActivated += (_, channel) => PlayChannel(channel);
        _grid.ShowAllRequested += (_, _) => _filterPanel.Clear();
        _grid.SortRequested += (_, req) =>
        {
            _gridSortColumn = req.Column;
            _gridSortAscending = req.Ascending;
            _ = ApplyFilterAsync();
        };
        _playerPanel.FullscreenRequested += (_, _) => ToggleFullscreen();
        _playerPanel.StopRequested += (_, _) =>
        {
            _player?.Stop();
            SetStatus("已停止播放");
        };

        _btnRefresh.Click += (_, _) => _ = LoadCatalogAsync(forceRefresh: true);
        _btnCheck.Click += (_, _) => _ = StartCheckAsync();
        _btnStop.Click += (_, _) => _checkCts?.Cancel();
        _btnSummary.Click += (_, _) => ShowSummary();

        Application.AddMessageFilter(this);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyWindowChrome(this);
    }

    /// <summary>
    /// 全局键盘过滤：全屏时视频由 VLC 原生子窗口渲染并持有焦点，
    /// 按键不经过 WinForms 控件事件，必须在消息分发前拦截。
    /// </summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WmKeyDown || !_isFullscreen)
            return false;

        var key = (Keys)m.WParam.ToInt64() & Keys.KeyCode;
        switch (key)
        {
            case Keys.Escape:
                ToggleFullscreen();
                return true;
            case Keys.M:
                ToggleMute();
                return true;
            case Keys.Up:
                AdjustVolume(5);
                return true;
            case Keys.Down:
                AdjustVolume(-5);
                return true;
            default:
                return false;
        }
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ActiveControl = _grid;

        _player = new PlayerService(_playerPanel.View);
        _player.Error += (_, message) =>
        {
            if (InvokeRequired)
                BeginInvoke(() => ShowPlayerError(message));
            else
                ShowPlayerError(message);
        };
        _playerPanel.Player = _player;

        // 并发在后台加载本地缓存与初始化 LibVLC，窗口打开即响应，不阻塞界面。
        var resultsTask = Task.Run(() => _checker.LoadCached().Results);
        var settingsTask = Task.Run(() => CacheStore.ReadJson<AppSettings>("settings.json"));
        var playerInitTask = _player.InitializeAsync();
        var cachedCatalogTask = _catalogService.LoadCachedAsync();

        _results = await resultsTask;
        var settings = await settingsTask;
        var playerReady = await playerInitTask;

        if (!playerReady)
            _playerPanel.ShowStatus("播放器初始化失败：请确认 VLC 运行库随程序一起发布。");
        if (settings is not null && _player.IsReady)
        {
            _player.Volume = Math.Clamp(settings.Volume, 0, 125);
            _player.Mute = settings.Muted;
        }
        _playerPanel.SyncFromPlayer();

        var cachedCatalog = await cachedCatalogTask;
        if (cachedCatalog is { Channels.Count: > 0 })
        {
            ApplyCatalog(cachedCatalog);
            if (!_results.Values.Any(r => r.IsOnline))
                _filterPanel.SetStatusFilter("全部", notify: false);
            await ApplyFilterAsync();
            _ = CacheLogosAsync();
            SetStatus($"已秒开缓存目录：{cachedCatalog.Channels.Count:N0} 个频道（可点击「更新片源」同步最新）");
        }
        else
        {
            await LoadCatalogAsync(forceRefresh: true);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_outer.Width > _outer.SplitterWidth)
            _outer.SplitterDistance = Math.Clamp(284, 0, _outer.Width - _outer.SplitterWidth);
        if (_content.Height > _content.SplitterWidth)
            _content.SplitterDistance = Math.Clamp(
                (int)(_content.Height * 0.60), 0, _content.Height - _content.SplitterWidth);
        ActiveControl = _grid;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_isFullscreen && e.KeyCode == Keys.Escape)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.M && ActiveControl is not TextBoxBase && _player is { IsReady: true })
        {
            ToggleMute();
            e.Handled = true;
        }
        else if (e.KeyCode is Keys.Up or Keys.Down && (_isFullscreen || IsPlayerFocused()))
        {
            AdjustVolume(e.KeyCode == Keys.Up ? 5 : -5);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private bool IsPlayerFocused()
    {
        var control = ActiveControl;
        while (control is not null)
        {
            if (control == _playerPanel)
                return true;
            control = control.Parent;
        }
        return false;
    }

    private void AdjustVolume(int delta)
    {
        if (_player is null || !_player.IsReady)
            return;
        var volume = Math.Clamp(_player.Volume + delta, 0, 125);
        _player.Volume = volume;
        if (volume == 0)
            _player.Mute = true;
        else if (delta > 0 && _player.Mute)
            _player.Mute = false;
        _playerPanel.SyncFromPlayer();
        _playerPanel.ShowOsd(_player.Mute ? "静音" : $"音量：{volume}%");
    }

    private void ToggleMute()
    {
        if (_player is null || !_player.IsReady)
            return;
        _player.Mute = !_player.Mute;
        _playerPanel.SyncFromPlayer();
        _playerPanel.ShowOsd(_player.Mute ? "静音" : $"音量：{_player.Volume}%");
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedWindowState = WindowState;
            _savedBorderStyle = FormBorderStyle;
            _savedBounds = Bounds;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
            _savedPlayerPadding = _playerPanel.Padding;
            _savedContent2Padding = _content.Panel2.Padding;
            _playerPanel.Padding = Padding.Empty;
            _content.Panel2.Padding = Padding.Empty;
            _playerPanel.SetFullscreenMode(true);
            _header.Visible = false;
            _outer.Panel1Collapsed = true;
            _content.Panel1Collapsed = true;
            _outer.SplitterWidth = 1;
            _content.SplitterWidth = 1;
            _isFullscreen = true;
        }
        else
        {
            _header.Visible = true;
            _outer.Panel1Collapsed = false;
            _content.Panel1Collapsed = false;
            _outer.SplitterWidth = 4;
            _content.SplitterWidth = 5;
            FormBorderStyle = _savedBorderStyle;
            Bounds = _savedBounds;
            WindowState = _savedWindowState;
            _playerPanel.Padding = _savedPlayerPadding;
            _content.Panel2.Padding = _savedContent2Padding;
            _playerPanel.SetFullscreenMode(false);
            _isFullscreen = false;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Application.RemoveMessageFilter(this);
        if (_player is { IsReady: true })
            CacheStore.WriteJson("settings.json", new AppSettings
            {
                Volume = _player.Volume,
                Muted = _player.Mute,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
        _checkCts?.Cancel();
        _loadCts?.Cancel();
        _logoCts?.Cancel();
        _filterCts?.Cancel();
        _player?.Dispose();
        _httpClient.Dispose();
        base.OnFormClosing(e);
    }

    private void ApplyCatalog(Catalog catalog)
    {
        _catalog = catalog;
        _channelCountBadge.Text = $"共 {catalog.Channels.Count:N0} 个频道";
        _filterPanel.SetOptions(
            catalog.Channels.Select(c => c.Country),
            catalog.Channels.SelectMany(c => c.Categories.Count == 0
                ? (IEnumerable<string>)new[] { "未分类" }
                : c.Categories),
            catalog.Channels.Select(c => c.Language));
    }

    private async Task LoadCatalogAsync(bool forceRefresh = false)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        _btnRefresh.Enabled = false;

        try
        {
            var catalog = await _catalogService.LoadAsync(
                CatalogService.DefaultSourceUrl,
                new Progress<string>(SetStatus),
                _loadCts.Token);

            if (!catalog.FromCache)
                _results = await Task.Run(
                    () => _checker.PruneResults(catalog.Channels.Select(c => c.Id)), _loadCts.Token);

            ApplyCatalog(catalog);
            if (!_results.Values.Any(r => r.IsOnline))
                _filterPanel.SetStatusFilter("全部", notify: false);

            await ApplyFilterAsync();
            _ = CacheLogosAsync();
            SetStatus(catalog.FromCache
                ? $"已加载缓存目录：{catalog.Channels.Count:N0} 个频道"
                : $"片源已更新：新增 {catalog.AddedSincePrevious}，移除 {catalog.RemovedSincePrevious}，现有 {catalog.Channels.Count:N0} 个频道");
        }
        catch (OperationCanceledException)
        {
            SetStatus("加载已取消");
        }
        catch (Exception ex)
        {
            SetStatus($"片源加载失败：{ex.Message}");
            MessageBox.Show(this, $"无法加载片源：{ex.Message}", "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _btnRefresh.Enabled = true;
        }
    }

    private async Task StartCheckAsync()
    {
        if (_catalog is null || !_btnCheck.Enabled)
            return;

        var targets = _view.Count > 0 ? _view.ToList() : _catalog.Channels.ToList();
        if (targets.Count == 0)
        {
            SetStatus("当前没有可检测的频道");
            return;
        }

        _checkCts?.Dispose();
        _checkCts = new CancellationTokenSource();
        _btnCheck.Enabled = false;
        _btnStop.Enabled = true;
        _progress.Value = 0;

        // 使用并发字典让表格在测活过程中实时刷新每行状态/延迟。
        var liveResults = new ConcurrentDictionary<string, CheckResult>(_results, StringComparer.OrdinalIgnoreCase);
        _results = liveResults;

        var progress = new Progress<CheckProgress>(p =>
        {
            _progress.Value = p.Total == 0 ? 0 : (int)Math.Min(100, 100L * p.Done / p.Total);
            SetStatus($"检测中 {p.Done:N0}/{p.Total:N0} · 在线 {p.Online:N0}");
            _grid.InvalidateStatusColumns();
        });

        try
        {
            _results = await _checker.CheckAsync(
                targets,
                (int)_numericConcurrency.Value,
                (int)_numericTimeout.Value * 1000,
                liveResults,
                progress,
                _checkCts.Token);

            await ApplyFilterAsync();
            var online = _results.Values.Count(r => r.IsOnline);
            SetStatus($"检测完成：{targets.Count:N0} 个频道，在线 {online:N0} 个");
        }
        catch (OperationCanceledException)
        {
            _results = new Dictionary<string, CheckResult>(liveResults, StringComparer.OrdinalIgnoreCase);
            _grid.InvalidateStatusColumns();
            SetStatus("检测已取消（已完成结果已保存）");
        }
        catch (Exception ex)
        {
            SetStatus($"检测失败：{ex.Message}");
            MessageBox.Show(this, $"检测失败：{ex.Message}", "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _btnCheck.Enabled = true;
            _btnStop.Enabled = false;
            _progress.Value = 0;
        }
    }

    private bool _logoCaching;

    private async Task CacheLogosAsync()
    {
        if (_catalog is null || _logoCaching)
            return;

        _logoCaching = true;
        _logoCts?.Dispose();
        _logoCts = new CancellationTokenSource();
        var progress = new Progress<(int Done, int Total)>(p =>
            SetStatus($"后台缓存台标 {p.Done}/{p.Total}"));

        try
        {
            var saved = await LogoStore.CacheAllAsync(
                _catalog.Channels, 8, progress, _logoCts.Token);
            if (saved > 0)
                SetStatus($"台标缓存完成：新保存 {saved} 个");
        }
        catch (OperationCanceledException)
        {
            // Ignore cancel on shutdown/refresh
        }
        catch
        {
            // Logo caching errors shouldn't disrupt viewing
        }
        finally
        {
            _logoCaching = false;
        }
    }

    private async Task ApplyFilterAsync()
    {
        if (_catalog is null)
            return;

        var criteria = _filterPanel.GetCriteria();
        var channelsSnapshot = _catalog.Channels;
        var resultsSnapshot = _results;
        var sortCol = _gridSortColumn;
        var sortAsc = _gridSortAscending;

        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _filterCts = new CancellationTokenSource();
        var token = _filterCts.Token;
        var generation = Interlocked.Increment(ref _filterGeneration);

        try
        {
            var (filtered, elapsedMs) = await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var list = FilterAndSort(channelsSnapshot, resultsSnapshot, criteria, sortCol, sortAsc, token);
                sw.Stop();
                return (list, sw.ElapsedMilliseconds);
            }, token);

            if (IsDisposed || generation != Volatile.Read(ref _filterGeneration))
                return;

            _view.Clear();
            _view.AddRange(filtered);
            _grid.SetRows(
                _view,
                emptyTitle: "没有符合当前筛选条件的频道",
                emptyHint: criteria.OnlyOnline || criteria.StatusFilter == "在线"
                    ? "当前只显示「在线」频道。可先点击「开始测活」，或点击下方按钮查看全部频道。"
                    : "可尝试缩短关键字、取消部分国家或分类勾选。",
                showResetAction: true);

            SetStatus($"显示 {_view.Count:N0} / {channelsSnapshot.Count:N0} 个频道（{elapsedMs} ms）");
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer filter input
        }
    }

    private static List<Channel> FilterAndSort(
        IReadOnlyList<Channel> source,
        IReadOnlyDictionary<string, CheckResult> results,
        FilterCriteria criteria,
        string? sortColumn,
        bool sortAscending,
        CancellationToken token)
    {
        var list = new List<Channel>(Math.Min(source.Count, 1024));
        var hasCountry = criteria.Countries.Count > 0;
        var hasCategory = criteria.Categories.Count > 0;
        var hasLanguage = criteria.Languages.Count > 0;
        var hasQuery = !string.IsNullOrWhiteSpace(criteria.Query);
        var hasLatency = criteria.LatencyMin is not null || criteria.LatencyMax is not null;

        for (var i = 0; i < source.Count; i++)
        {
            if ((i & 511) == 0)
                token.ThrowIfCancellationRequested();

            var c = source[i];
            if (hasCountry && !criteria.Countries.Contains(c.Country))
                continue;

            if (hasCategory)
            {
                var matchedCat = false;
                foreach (var cat in c.TranslatedCategories)
                {
                    if (criteria.Categories.Contains(cat))
                    {
                        matchedCat = true;
                        break;
                    }
                }
                if (!matchedCat)
                    continue;
            }

            if (hasLanguage && !criteria.Languages.Contains(c.Language))
                continue;

            results.TryGetValue(c.Id, out var res);

            if (criteria.OnlyOnline && res is not { IsOnline: true })
                continue;

            switch (criteria.StatusFilter)
            {
                case "未检测":
                    if (res is not null && res.Status != CheckStatus.Unknown)
                        continue;
                    break;
                case "在线":
                    if (res is not { IsOnline: true })
                        continue;
                    break;
                case "离线":
                    if (res is null || res.IsOnline || res.Status == CheckStatus.Unknown)
                        continue;
                    break;
            }

            if (hasLatency)
            {
                if (res is not { IsOnline: true })
                    continue;
                if (criteria.LatencyMin is not null && res.LatencyMs < criteria.LatencyMin.Value)
                    continue;
                if (criteria.LatencyMax is not null && res.LatencyMs > criteria.LatencyMax.Value)
                    continue;
            }

            if (hasQuery)
            {
                var q = criteria.Query;
                var hit = string.IsNullOrEmpty(c.SearchBlob)
                    ? Contains(c.Name, q) || Contains(c.RawName, q) || Contains(c.Id, q) ||
                      Contains(c.Country, q) || Contains(c.CountryCode, q) ||
                      Contains(c.CategoryText, q) || Contains(c.Language, q)
                    : c.SearchBlob.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!hit)
                    continue;
            }

            list.Add(c);
        }

        token.ThrowIfCancellationRequested();

        if (sortColumn is not null)
        {
            IEnumerable<Channel> sorted = sortColumn switch
            {
                "Name" => OrderByKey(list, c => c.Name, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Country" => OrderByKey(list, c => c.CountryDisplay, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Category" => OrderByKey(list, c => c.CategoryText, sortAscending, StringComparer.OrdinalIgnoreCase),
                "Status" => OrderByKey(list, c => StatusRank(results, c), sortAscending),
                "Latency" => OrderByKey(list, c => LatencyRank(results, c), sortAscending),
                _ => list
            };
            return sorted.ToList();
        }

        if (criteria.SortByLatency)
            return list.OrderBy(c => LatencyRank(results, c)).ToList();

        return list;
    }

    private void PlayChannel(Channel channel) => _ = PlayChannelAsync(channel);

    private async Task PlayChannelAsync(Channel channel)
    {
        if (_player is null || !_player.IsReady)
        {
            _playerPanel.ShowStatus("播放器不可用，请检查 VLC 运行库。");
            return;
        }
        try
        {
            _playerPanel.HideStatus();
            _playerPanel.SetNowPlaying(channel);
            SetStatus($"正在连接：{channel.Name}");
            await _player.PlayAsync(channel);
            if (!IsDisposed)
            {
                _playerPanel.SyncFromPlayer();
                SetStatus($"正在播放：{channel.Name}");
            }
        }
        catch (Exception ex)
        {
            ShowPlayerError(ex.Message);
        }
    }

    private void ShowSummary()
    {
        var text = _catalog is not null
            ? CatalogService.BuildReadableSummary(_catalog)
            : _catalogService.ReadCachedSummary() ?? "暂无分类统计";
        using var dialog = new SummaryDialog(_catalog, text);
        dialog.ShowDialog(this);
        SetStatus($"分类统计文件：{CacheStore.PathFor("catalog-summary.txt")}");
    }

    private void ShowPlayerError(string message)
    {
        _playerPanel.ShowStatus(message);
        SetStatus(message);
    }

    private void SetStatus(string text)
    {
        if (IsDisposed || _statusLabel.IsDisposed)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(() => SetStatus(text));
            return;
        }
        _statusLabel.Text = text;
    }

    private static bool Contains(string? source, string query) =>
        !string.IsNullOrEmpty(source) && source.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static IOrderedEnumerable<Channel> OrderByKey<TKey>(
        IEnumerable<Channel> query, Func<Channel, TKey> key, bool ascending, IComparer<TKey>? comparer = null) =>
        ascending
            ? (comparer is null ? query.OrderBy(key) : query.OrderBy(key, comparer))
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            : (comparer is null ? query.OrderByDescending(key) : query.OrderByDescending(key, comparer))
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>状态排序：在线 &lt; HTTP错误 &lt; 超时 &lt; 网络错误 &lt; 地址无效 &lt; 未检测。</summary>
    private static int StatusRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        results.TryGetValue(channel.Id, out var result)
            ? result.Status switch
            {
                CheckStatus.Online => 0,
                CheckStatus.HttpError => 1,
                CheckStatus.Timeout => 2,
                CheckStatus.NetworkError => 3,
                CheckStatus.InvalidUrl => 4,
                _ => 5
            }
            : 5;

    /// <summary>延迟排序：未在线/未检测排最后。</summary>
    private static long LatencyRank(IReadOnlyDictionary<string, CheckResult> results, Channel channel) =>
        results.TryGetValue(channel.Id, out var result) && result.IsOnline
            ? result.LatencyMs
            : long.MaxValue;
}
