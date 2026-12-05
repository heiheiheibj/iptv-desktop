using System.Collections.Concurrent;
using System.Diagnostics;
using IptvDesktop.Config;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.Subtitle;
using IptvDesktop.UI;

namespace IptvDesktop;

public partial class MainForm : Form, IMessageFilter
{
    private enum StatusSeverity
    {
        Normal,
        Playing,
        Warning,
        Error
    }

    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104; // Alt 组合键走系统按键消息
    /// <summary>左侧筛选面板默认分隔位置（像素）。</summary>
    private const int LeftPaneSplitterDistance = 284;
    /// <summary>播放器区域默认占下方内容区的高度比例。</summary>
    private const double PlayerAreaRatio = 0.60;

    private readonly ContextMenuStrip _themeMenu = new();
    private readonly ContextMenuStrip _subtitleMenu = new();
    private readonly FavoriteStore _favorites = new();
    private readonly HistoryStore _history = new();
    private bool _onlyRecent;
    private readonly HttpClient _httpClient = CatalogService.CreateHttpClient();
    private readonly CatalogService _catalogService;
    private readonly ChannelChecker _checker;
    private readonly EpgService _epg;
    private readonly List<Channel> _view = new();
    private ConcurrentDictionary<string, CheckResult> _results = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _epgCts;
    private int _checkGeneration;
    private int _loadGeneration;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _logoCts;
    private CancellationTokenSource? _filterCts;
    private long _filterGeneration;
    private Catalog? _catalog;
    private PlayerService? _player;
    private string? _gridSortColumn;
    private bool _gridSortAscending = true;
    private Channel? _currentChannel;
    private bool _onlyFavorites;
    private bool _degradedNoCatalog;
    private bool _autoRetriedNoCatalog;
    private bool _loadInProgress;
    private bool _isFullscreen;
    private bool _hasPlaybackFault;
    private bool _isChannelActive;
    private readonly UiThreadWatchdog _watchdog;
    private FormWindowState _savedWindowState;
    private FormBorderStyle _savedBorderStyle;
    private Rectangle _savedBounds;
    private Padding _savedPlayerPadding;
    private Padding _savedContent2Padding;
    private string _themeId = "light";
    private string? _themeFile;
    private bool _firstScanPrompted;
    private SubtitleOptions _subtitleOptions = SubtitleOptionsStore.Load();
    private SubtitleCoordinator? _subtitleCoordinator;
    private bool _subtitleToggling;
    private bool _subtitleWindowVisible = true;
    private readonly System.Windows.Forms.Timer _subtitleAnchorTimer = new() { Interval = 150 };

    public MainForm()
    {
        InitializeComponent();
        KeyPreview = true;
        _watchdog = new UiThreadWatchdog(() =>
            $"频道={_currentChannel?.Name ?? "-"} 正在测活={_loadInProgress || _checkCts is not null}");

        _catalogService = new CatalogService(_httpClient);
        _checker = new ChannelChecker(_httpClient);
        _epg = new EpgService(_httpClient, () => NetworkStatus.IsOnline);

        _grid.ResultProvider = channel =>
            _results.TryGetValue(channel.Key, out var result) ? result : null;
        _grid.FavoriteProvider = channel => _favorites.Contains(channel.Key);
        _grid.FavoriteToggleRequested += (_, channel) =>
        {
            var added = _favorites.Toggle(channel.Key);
            _grid.Invalidate();
            SetStatus(added ? $"已加入收藏：{channel.Name}" : $"已取消收藏：{channel.Name}");
            if (_onlyFavorites)
                _ = ApplyFilterAsync();
        };

        _filterPanel.Changed += (_, _) => _ = ApplyFilterAsync();
        _grid.ChannelActivated += (_, channel) => PlayChannel(channel);
        _grid.ChannelDetailsRequested += (_, channel) => ShowChannelDetails(channel);
        _grid.ShowAllRequested += (_, _) =>
        {
            _onlyFavorites = false;
            _onlyRecent = false;
            UpdateToggleButtons();
            _filterPanel.Clear();
        };
        _grid.SortRequested += (_, req) =>
        {
            _gridSortColumn = req.Column;
            _gridSortAscending = req.Ascending;
            _ = ApplyFilterAsync();
        };
        _playerPanel.FullscreenRequested += (_, _) => ToggleFullscreen();
        _playerPanel.PauseToggleRequested += (_, _) => TogglePause();
        _playerPanel.StopRequested += (_, _) => StopPlayback();
        _playerPanel.CaptionToggleRequested += (_, _) => _ = ToggleCaptionAsync();
        _playerPanel.CaptionSettingsRequested += (_, _) => ShowCaptionContextMenu();
        _subtitleAnchorTimer.Tick += (_, _) =>
        {
            if (_subtitleCoordinator is { IsEnabled: true } coord)
                coord.UpdateVideoBounds(_playerPanel.GetVideoScreenBounds());
        };

        _btnRefresh.Click += (_, _) => _ = LoadCatalogAsync(forceRefresh: true);
        // 扫描全部频道（中国优先）；普通点击只测过期频道（6 小时 TTL），Shift+点击强制全量重测。
        _btnCheck.Click += (_, _) =>
            _ = StartCheckAsync(forceAll: (ModifierKeys & Keys.Shift) != 0);
        _btnStop.Click += (_, _) => _checkCts?.Cancel();
        _btnSummary.Click += (_, _) => ShowSummary();
        _btnTheme.Click += (_, _) => ShowThemeMenu();
        _btnFavorites.Click += (_, _) =>
        {
            _onlyFavorites = !_onlyFavorites;
            if (_onlyFavorites) _onlyRecent = false;
            UpdateToggleButtons();
            _ = ApplyFilterAsync();
            SetStatus(_onlyFavorites
                ? $"只看收藏：{_favorites.Ids.Count} 个频道"
                : "已显示全部频道");
        };
        var favoriteMenu = new ContextMenuStrip();
        favoriteMenu.Items.Add("导出收藏…", null, (_, _) => ExportFavorites());
        favoriteMenu.Items.Add("导入收藏…", null, (_, _) => ImportFavorites());
        favoriteMenu.Items.Add($"收藏当前列表（最多 {ChannelListFilter.MaxVisibleRows:N0}）", null, (_, _) =>
        {
            if (_view.Count == 0)
            {
                SetStatus("当前列表为空");
                return;
            }
            var added = 0;
            foreach (var channel in _view)
                if (_favorites.Ids.Add(channel.Key))
                    added++;
            _favorites.Save();
            SetStatus(added > 0 ? $"已收藏当前列表 {added} 个频道" : "当前列表频道均已收藏");
        });
        favoriteMenu.Items.Add(new ToolStripSeparator());
        favoriteMenu.Items.Add("清空收藏", null, (_, _) =>
        {
            if (_favorites.Ids.Count == 0)
                return;
            if (MessageBox.Show(this, $"确定清空全部 {_favorites.Ids.Count} 个收藏？", "清空收藏",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            _favorites.Ids.Clear();
            _favorites.Save();
            _ = ApplyFilterAsync();
            SetStatus("已清空收藏");
        });
        _btnFavorites.ContextMenuStrip = favoriteMenu;
        _btnRecent.Click += (_, _) =>
        {
            _onlyRecent = !_onlyRecent;
            if (_onlyRecent) _onlyFavorites = false;
            UpdateToggleButtons();
            _ = ApplyFilterAsync();
            SetStatus(_onlyRecent ? $"只看最近观看：{_history.Keys.Count} 个频道" : "已显示全部频道");
        };
        _btnExport.Click += (_, _) => ExportCurrentPlaylist();

        _grid.RetryRequested += (_, _) => _ = LoadCatalogAsync(forceRefresh: true);
        NetworkStatus.Changed += OnNetworkAvailabilityChanged;

        // 构造完成即给出可交互的加载占位，避免白屏等待。
        _grid.SetRows(
            Array.Empty<Channel>(),
            "正在加载频道目录…",
            "正在读取本地缓存并准备播放器，请稍候。");
        _channelCountBadge.Text = "正在读取缓存…";

        Application.AddMessageFilter(this);
    }

    /// <summary>收藏/最近切换按钮的统一文案刷新。</summary>
    private void UpdateToggleButtons()
    {
        _btnFavorites.Text = _onlyFavorites ? "收藏中" : "收藏";
        _btnRecent.Text = _onlyRecent ? "最近中" : "最近";
        _btnFavorites.Invalidate();
        _btnRecent.Invalidate();
    }

    private void ShowThemeMenu()
    {
        _themeMenu.Items.Clear();

        foreach (var palette in Theme.BuiltIn)
            AddThemeMenuItem(palette, themeFile: null);

        var customThemes = Theme.LoadCustomThemes();
        if (customThemes.Count > 0)
            _themeMenu.Items.Add(new ToolStripSeparator());
        foreach (var palette in customThemes)
            AddThemeMenuItem(palette, themeFile: palette.Id + ".json");

        _themeMenu.Show(Cursor.Position);
    }

    private void AddThemeMenuItem(ThemePalette palette, string? themeFile)
    {
        var isCurrent = string.IsNullOrEmpty(_themeFile)
            ? themeFile is null && palette.Id.Equals(_themeId, StringComparison.OrdinalIgnoreCase)
            : themeFile is not null && themeFile.Equals(_themeFile, StringComparison.OrdinalIgnoreCase);
        var item = new ToolStripMenuItem(palette.DisplayName) { Checked = isCurrent };
        item.Click += (_, _) => SelectTheme(palette.Id, themeFile);
        _themeMenu.Items.Add(item);
    }

    private void SelectTheme(string themeId, string? themeFile)
    {
        _themeId = themeId;
        _themeFile = themeFile;
        AppSettingsStore.Update(s =>
        {
            s.ThemeId = themeId;
            s.ThemeFile = themeFile;
        });
        // 实时切换：先记录旧调色板，控件树中构造时写入的颜色按角色映射为新主题颜色。
        var previous = Theme.Current;
        Theme.Apply(Theme.ResolveFromSettings(themeId, themeFile));
        ApplyThemeToWindow(previous);
        SetStatus($"皮肤已切换：{Theme.Current.DisplayName}");
    }

    /// <summary>把整棵控件树（含 SplitContainer 的两个面板）的颜色刷新为新主题并重绘。</summary>
    private void ApplyThemeToWindow(ThemePalette previous)
    {
        Theme.ApplyToTree(this, previous);
        _outer.BackColor = Theme.MapColor(_outer.BackColor, previous, Theme.Current);
        _outer.Panel1.BackColor = Theme.MapColor(_outer.Panel1.BackColor, previous, Theme.Current);
        _outer.Panel2.BackColor = Theme.MapColor(_outer.Panel2.BackColor, previous, Theme.Current);
        _content.BackColor = Theme.MapColor(_content.BackColor, previous, Theme.Current);
        _content.Panel1.BackColor = Theme.MapColor(_content.Panel1.BackColor, previous, Theme.Current);
        _content.Panel2.BackColor = Theme.MapColor(_content.Panel2.BackColor, previous, Theme.Current);
        Theme.ApplyWindowChrome(this);
        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyWindowChrome(this);
    }

    /// <summary>
    /// 全局键盘过滤：全屏时视频由 VLC 原生子窗口渲染并持有焦点，
    /// 按键不经过 WinForms 控件事件，必须在消息分发前拦截。
    /// 常规窗口下只全局接管 PgUp/PgDn 换台（输入控件内不拦截）。
    /// Enter 组合键在此统一处理：Alt+Enter 切换全屏；Ctrl+Enter 吞掉，
    /// 避免误触发仍处于焦点状态的全屏按钮而退出全屏。
    /// </summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WmKeyDown && m.Msg != WmSysKeyDown)
            return false;

        var key = (Keys)m.WParam.ToInt64() & Keys.KeyCode;
        var modifiers = ModifierKeys;
        if (key == Keys.Enter && (modifiers & (Keys.Alt | Keys.Control)) != 0)
        {
            if ((modifiers & Keys.Alt) != 0 && (modifiers & Keys.Control) == 0)
                ToggleFullscreen();
            return true;
        }
        if (_isFullscreen && key == Keys.Enter)
            return true; // 全屏下裸 Enter 也不应触发残留焦点的全屏按钮

        if (!_isFullscreen)
        {
            if (key is Keys.Prior or Keys.Next && !IsTypingControlFocused())
            {
                SwitchChannel(key == Keys.Prior ? -1 : 1);
                return true;
            }
            return false;
        }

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
            case Keys.Prior:  // PageUp：上一个频道
                SwitchChannel(-1);
                return true;
            case Keys.Next:   // PageDown：下一个频道
                SwitchChannel(1);
                return true;
            case Keys.Back:   // 全屏下停止播放
                StopPlayback();
                return true;
            default:
                return false;
        }
    }

    private bool IsTypingControlFocused()
    {
        var control = ActiveControl;
        while (control is not null)
        {
            if (control is TextBoxBase or NumericUpDown or ComboBox)
                return true;
            control = control.Parent;
        }
        return false;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // async void OnLoad 会让未捕获异常直接炸到全局处理器，改为 async Task + 兜底日志。
        _ = OnLoadCoreAsync();
    }

    private async Task OnLoadCoreAsync()
    {
        try
        {
            await LoadCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("启动初始化失败", ex);
            SetStatus($"启动初始化出现问题：{ex.Message}", StatusSeverity.Warning);
        }
    }

    private async Task LoadCoreAsync()
    {
        SetStatus("正在读取本地缓存…");
        ActiveControl = _grid;

        _player = new PlayerService(_playerPanel.View, _subtitleOptions);
        _player.Error += (_, message) =>
        {
            if (InvokeRequired)
                BeginInvoke(() => ShowPlayerError(message));
            else
                ShowPlayerError(message);
        };
        _player.StatusChanged += (_, info) =>
        {
            if (InvokeRequired)
                BeginInvoke(() => HandlePlaybackStatus(info));
            else
                HandlePlaybackStatus(info);
        };
        _player.PauseChanged += (_, paused) =>
        {
            void UpdatePause()
            {
                _playerPanel.SetPaused(paused);
                _subtitleCoordinator?.OnPaused(paused);
            }
            if (InvokeRequired)
                BeginInvoke(UpdatePause);
            else
                UpdatePause();
        };
        _player.ChannelSwitching += (_, _) => _subtitleCoordinator?.OnChannelSwitching();
        _player.AudioFallbackNotice += (_, message) =>
        {
            void Notify()
            {
                if (_subtitleCoordinator is { IsEnabled: true })
                {
                    _subtitleCoordinator.Disable();
                    _subtitleAnchorTimer.Stop();
                    _playerPanel.SetCaptionActive(false);
                }
                SetStatus($"⚠ {message}", StatusSeverity.Warning);
                MessageBox.Show(this, message, "音频输出提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (InvokeRequired) BeginInvoke(Notify);
            else Notify();
        };
        _playerPanel.Player = _player;

        // 并发在后台加载本地缓存与初始化 LibVLC，窗口打开即响应，不阻塞界面。
        var resultsTask = Task.Run(() => _checker.LoadCached().Results);
        var settingsTask = Task.Run(AppSettingsStore.Load);
        var playerInitTask = _player.InitializeAsync();
        var cachedCatalogTask = _catalogService.LoadCachedAsync();

        _results = new ConcurrentDictionary<string, CheckResult>(await resultsTask, StringComparer.OrdinalIgnoreCase);
        var settings = await settingsTask;
        var playerReady = await playerInitTask;

        _playerPanel.SetCaptionButtonVisible(SubtitleOptions.IsSubtitleFeatureAvailable(_subtitleOptions));

        if (!playerReady)
            _playerPanel.ShowStatus("播放器初始化失败：请确认 VLC 运行库随程序一起发布。");
        _themeId = settings?.ThemeId ?? Theme.Current.Id;
        _themeFile = settings?.ThemeFile;
        _firstScanPrompted = settings?.FirstScanPrompted ?? false;
        RestoreWindowPlacement(settings);
        if (settings is not null && _player.IsReady)
        {
            _player.Volume = Math.Clamp(settings.Volume, 0, PlayerService.MaxVolume);
            _player.Mute = settings.Muted;
        }
        _playerPanel.SyncFromPlayer();

        var cachedCatalog = await cachedCatalogTask;
        if (!NetworkStatus.IsOnline && cachedCatalog is not null)
            cachedCatalog.DegradedReason = "当前离线，显示缓存目录";

        if (cachedCatalog is { Channels.Count: > 0 })
        {
            ApplyCatalog(cachedCatalog);
            if (!_results.Values.Any(r => r.IsOnline))
                _filterPanel.SetStatusFilter("全部", notify: false);
            await ApplyFilterAsync();
            _ = CacheLogosAsync();
            SetStatus(FormatCatalogStatus(cachedCatalog));
        }
        else
        {
            // 无缓存首次启动：优先读随包内置的 M3U，不强制联网。
            await LoadCatalogAsync(forceRefresh: false);
        }

        // 首启引导等窗口显示后再弹，避免阻塞 OnLoad 的缓存/播放器初始化。
        BeginInvoke(ShowFirstRunCheckPrompt);
    }

    /// <summary>恢复上次关闭时的窗口位置与大小；显示器已拔掉或尺寸非法时保持默认居中。</summary>
    private void RestoreWindowPlacement(AppSettings? settings)
    {
        if (settings is null || string.IsNullOrWhiteSpace(settings.WindowBounds))
            return;
        var parts = settings.WindowBounds.Split(',');
        if (parts.Length != 4
            || !parts.All(p => int.TryParse(p.Trim(), out _)))
            return;
        var bounds = new Rectangle(
            int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
        if (bounds.Width < MinimumSize.Width || bounds.Height < MinimumSize.Height)
            return;
        // 防止上次关闭后显示器配置变化导致窗口完全落在屏幕外。
        var probe = new Rectangle(bounds.X, bounds.Y, 120, 60);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(probe)))
            return;
        Bounds = bounds;
        if (Enum.IsDefined(typeof(FormWindowState), settings.WindowStateSaved))
            WindowState = (FormWindowState)settings.WindowStateSaved;
    }

    private void ShowFirstRunCheckPrompt()
    {
        if (_firstScanPrompted || _results.Count > 0 || IsDisposed || _view.Count == 0)
            return;

        _firstScanPrompted = true;
        MarkFirstScanPrompted();
        var answer = MessageBox.Show(this,
            "第一次使用本程序，建议先完整扫描一次频道在线状态。\n\n" +
            "扫描结果会自动保存，下次启动直接显示；以后只在你双击某个频道、或再次点击绿色「开始检测」按钮时才更新状态。\n\n" +
            "现在开始扫描吗？",
            "IPTV 直播选台 · 首次使用", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1);

        if (answer == DialogResult.Yes)
        {
            _ = StartCheckAsync();
        }
        else
        {
            SetStatus("已跳过扫描：随时可点工具栏绿色的「开始检测」更新频道状态。");
        }
    }

    /// <summary>只更新首次引导标记，保留其它设置原值。</summary>
    private static void MarkFirstScanPrompted()
    {
        AppSettingsStore.Update(s => s.FirstScanPrompted = true);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_outer.Width > _outer.SplitterWidth)
            _outer.SplitterDistance = Math.Clamp(LeftPaneSplitterDistance, 0, _outer.Width - _outer.SplitterWidth);
        if (_content.Height > _content.SplitterWidth)
            _content.SplitterDistance = Math.Clamp(
                (int)(_content.Height * PlayerAreaRatio), 0, _content.Height - _content.SplitterWidth);
        ActiveControl = _grid;
    }

    private void TogglePause()
    {
        if (_player is null || !_player.IsReady || _currentChannel is null)
            return;
        var paused = _player.TogglePause();
        _playerPanel.SetPaused(paused);
        SetStatus(paused ? $"已暂停：{_currentChannel.Name}" : $"继续播放：{_currentChannel.Name}");
    }

    private void StopPlayback()
    {
        _currentChannel = null;
        _hasPlaybackFault = false;
        _isChannelActive = false;
        _playerPanel.SetPlaybackFault(null, isFatal: false);
        _playerPanel.HideStatus();
        _player?.Stop();
        _subtitleCoordinator?.OnStopped();
        SetStatus("已停止播放");
    }

    private async Task ToggleCaptionAsync()
    {
        if (_subtitleToggling)
            return;

        if (_subtitleCoordinator is { IsEnabled: true } active)
        {
            active.Disable();
            _subtitleAnchorTimer.Stop();
            _playerPanel.SetCaptionActive(false);
            SetStatus("实时字幕已关闭");
            return;
        }

        if (_player is null || !_player.IsReady || _player.AudioOutput is not { IsAttached: true } audioOutput)
        {
            SetStatus("实时字幕不可用：音频回调未就绪（可能已回退原生音频输出）", StatusSeverity.Warning);
            return;
        }

        _subtitleToggling = true;
        if (!SubtitleOptions.HasModelForLanguage(_subtitleOptions, _subtitleOptions.Speech.Language) &&
            SubtitleOptions.HasModelForLanguage(_subtitleOptions, "en"))
        {
            _subtitleOptions.Speech.Language = "en";
            SubtitleOptionsStore.Save(_subtitleOptions);
        }
        var langName = SubtitleOptions.GetLanguageDisplayName(_subtitleOptions.Speech.Language);
        SetStatus($"正在加载 Whisper {langName}识别模型…");
        try
        {
            if (_subtitleCoordinator is null)
            {
                _subtitleCoordinator = new SubtitleCoordinator(_subtitleOptions, audioOutput);
                _subtitleCoordinator.StatusMessage += msg =>
                {
                    if (!IsDisposed)
                        BeginInvoke(() => SetStatus(msg, StatusSeverity.Warning));
                };
            }

            _subtitleCoordinator.SubtitleWindow.SetUserVisible(_subtitleWindowVisible);
            _subtitleCoordinator.SubtitleWindow.UpdateAnchorBounds(_playerPanel.GetVideoScreenBounds());
            await _subtitleCoordinator.EnableAsync();
            if (_player.IsPaused)
                _subtitleCoordinator.OnPaused(true);

            _subtitleAnchorTimer.Start();
            _playerPanel.SetCaptionActive(true, _subtitleOptions.Speech.Language);
            _playerPanel.ShowOsd($"实时字幕已开启（{langName}），约 5 秒后开始显示中文字幕…", 4800);
            if (!string.IsNullOrWhiteSpace(_subtitleOptions.Translation.Endpoint) &&
                !string.IsNullOrWhiteSpace(_subtitleOptions.Translation.Model))
            {
                SetStatus($"实时中文字幕已开启（{langName} · 约 5 秒后开始显示）");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("开启实时字幕失败", ex);
            _subtitleCoordinator?.Disable();
            _subtitleAnchorTimer.Stop();
            _playerPanel.SetCaptionActive(false);
            SetStatus($"实时字幕启动失败：{ex.Message}", StatusSeverity.Warning);
            MessageBox.Show(this, $"实时字幕启动失败：\n{ex.Message}", "实时字幕", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _subtitleToggling = false;
        }
    }

    private void ShowCaptionContextMenu()
    {
        _subtitleMenu.Items.Clear();
        var current = SubtitleOptions.NormalizeLanguage(_subtitleOptions.Speech.Language);

        void AddLangItem(string code, string label)
        {
            bool hasModel = SubtitleOptions.HasModelForLanguage(_subtitleOptions, code);
            var text = hasModel ? label : $"{label}（未放置模型）";
            var item = new ToolStripMenuItem(text) { Checked = current == code };
            item.Click += (_, _) => _ = SwitchSubtitleLanguageAsync(code);
            _subtitleMenu.Items.Add(item);
        }

        AddLangItem("en", "识别语言：英文 (en · base.en)");
        AddLangItem("ja", "识别语言：日语 (ja · small)");
        AddLangItem("ko", "识别语言：韩语 (ko · small)");
        _subtitleMenu.Items.Add(new ToolStripSeparator());
        _subtitleMenu.Items.Add("字幕与翻译设置…", null, (_, _) => ShowCaptionSettings());

        _subtitleMenu.Show(Cursor.Position);
    }

    private async Task SwitchSubtitleLanguageAsync(string languageCode)
    {
        var normalized = SubtitleOptions.NormalizeLanguage(languageCode);
        var langName = SubtitleOptions.GetLanguageDisplayName(normalized);
        if (_subtitleToggling)
            return;

        if (!SubtitleOptions.HasModelForLanguage(_subtitleOptions, normalized))
        {
            var needed = normalized == "en" ? _subtitleOptions.Speech.ModelPath : _subtitleOptions.Speech.MultilingualModelPath;
            SetStatus($"缺少{langName}识别模型：{needed}", StatusSeverity.Warning);
            MessageBox.Show(
                this,
                $"当前未找到{langName}识别模型：{needed}\n\n请将日韩语字幕扩展包中的 Models 目录复制到程序根目录后重试。",
                "缺少语音模型",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        _subtitleOptions.Speech.Language = normalized;
        SubtitleOptionsStore.Save(_subtitleOptions);

        if (_subtitleCoordinator is null || !_subtitleCoordinator.IsEnabled)
        {
            SetStatus($"字幕识别语言已切换为：{langName}（开启字幕时生效）");
            _playerPanel.ShowOsd($"已选择{langName}字幕识别", 2400);
            return;
        }

        _subtitleToggling = true;
        SetStatus($"正在切换字幕语言至 {langName}…");
        try
        {
            await _subtitleCoordinator.SwitchLanguageAsync(normalized);
            _playerPanel.SetCaptionActive(true, normalized);
            _playerPanel.ShowOsd($"已切换为{langName}识别，约 5 秒后更新字幕…", 4200);
            SetStatus($"实时中文字幕已切换为：{langName}");
        }
        catch (Exception ex)
        {
            AppLog.Error($"切换字幕语言失败 ({normalized})", ex);
            SetStatus($"切换字幕语言失败：{ex.Message}", StatusSeverity.Warning);
            MessageBox.Show(this, $"切换字幕语言失败：\n{ex.Message}", "实时字幕", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _subtitleToggling = false;
        }
    }

    private void ShowCaptionSettings()
    {
        var prevLang = SubtitleOptions.NormalizeLanguage(_subtitleOptions.Speech.Language);
        using var dialog = new SubtitleSettingsDialog(_subtitleOptions, _subtitleWindowVisible);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        dialog.ApplyTo(_subtitleOptions);
        SubtitleOptionsStore.Save(_subtitleOptions);
        _subtitleWindowVisible = dialog.ShowSubtitleWindow;

        _player?.UpdateSubtitleOptions(_subtitleOptions);
        if (_subtitleCoordinator is not null)
        {
            _subtitleCoordinator.ApplyDisplayOptions();
            _subtitleCoordinator.SubtitleWindow.SetUserVisible(_subtitleWindowVisible);
            if (dialog.ResetPositionRequested)
                _subtitleCoordinator.SubtitleWindow.ResetCustomPosition(_playerPanel.GetVideoScreenBounds());

            var newLang = SubtitleOptions.NormalizeLanguage(_subtitleOptions.Speech.Language);
            if (newLang != prevLang)
                _ = SwitchSubtitleLanguageAsync(newLang);
        }

        SetStatus("实时字幕与翻译设置已保存");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!_isFullscreen && e.Control && e.KeyCode == Keys.F)
        {
            _filterPanel.FocusSearch();
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F5)
        {
            _ = LoadCatalogAsync(forceRefresh: true);
            e.Handled = true;
            return;
        }
        // 空格不再劫持为停止播放（避免浏览列表时误停）；全屏下用 Backspace 停止。
        // 全屏快捷键（Esc/M/上下键/PgUp/PgDn）统一由 PreFilterMessage 处理：
        // 全屏时 VLC 子窗口抢焦点，普通键盘事件不可靠；这里只保留常规窗口下的分支。
        if (!_isFullscreen && e.KeyCode == Keys.M && ActiveControl is not TextBoxBase && _player is { IsReady: true })
        {
            ToggleMute();
            e.Handled = true;
        }
        else if (!_isFullscreen && e.KeyCode is Keys.Up or Keys.Down && IsPlayerFocused())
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
        var volume = Math.Clamp(_player.Volume + delta, 0, PlayerService.MaxVolume);
        _player.Volume = volume;
        if (volume == 0)
            _player.Mute = true;
        else if (delta > 0 && _player.Mute)
            _player.Mute = false;
        _playerPanel.SyncFromPlayer();
        _playerPanel.ShowOsd(_player.Mute ? "静音" : $"音量：{volume}%");
    }

    /// <summary>在当前筛选结果中切换频道，到头/到尾循环。</summary>
    private void SwitchChannel(int delta)
    {
        if (_view.Count == 0 || _player is not { IsReady: true })
        {
            _playerPanel.ShowOsd("当前没有可切换的频道");
            return;
        }
        var currentIndex = _currentChannel is null
            ? -1
            : _view.FindIndex(c => c.Key.Equals(_currentChannel.Key, StringComparison.OrdinalIgnoreCase));
        var next = currentIndex < 0
            ? (delta > 0 ? 0 : _view.Count - 1)
            : (currentIndex + delta + _view.Count) % _view.Count;
        var channel = _view[next];
        PlayChannel(channel);
        // 全屏时列表处于折叠状态：定位列表既无意义，又可能设置 CurrentCell 抛异常/抢走视频焦点。
        if (!_isFullscreen)
            _grid.SelectChannel(channel);
        _playerPanel.ShowOsd($"频道 {next + 1}/{_view.Count}：{channel.Name}");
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
        NetworkStatus.Changed -= OnNetworkAvailabilityChanged;
        _themeMenu.Dispose();
        _subtitleMenu.Dispose();
        // 防抖窗口内的最近观看也要落盘；设置统一走增量写，不整体覆盖。
        _history.Flush();
        AppSettingsStore.Update(s =>
        {
            if (_player is { IsReady: true })
            {
                s.Volume = _player.Volume;
                s.Muted = _player.Mute;
            }
            s.ThemeId = _themeId;
            s.ThemeFile = _themeFile;
            s.FirstScanPrompted = _firstScanPrompted;
            if (!_isFullscreen && WindowState != FormWindowState.Minimized)
            {
                // 最大化时 RestoreBounds 才是还原后的位置。
                var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                s.WindowBounds = $"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}";
                s.WindowStateSaved = (int)WindowState;
            }
        });
        _subtitleAnchorTimer.Stop();
        _subtitleAnchorTimer.Dispose();
        _subtitleCoordinator?.Disable();
        _checkCts?.Cancel();
        _loadCts?.Cancel();
        _logoCts?.Cancel();
        _filterCts?.Cancel();
        _epgCts?.Cancel();
        // 给在飞的测活/台标/筛选任务一点收尾时间，避免它们用到已 Dispose 的 HttpClient。
        Thread.Sleep(300);
        _player?.Dispose();
        _subtitleCoordinator?.Dispose();
        _httpClient.Dispose();
        _watchdog.Dispose();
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

    /// <summary>取消旧 CTS 并返回新 CTS（旧实例不 Dispose，交由 GC）；调用方把返回值赋回字段。</summary>
    private static CancellationTokenSource CancelSwap(CancellationTokenSource? previous)
    {
        previous?.Cancel();
        return new CancellationTokenSource();
    }

    private async Task LoadCatalogAsync(bool forceRefresh = false)
    {
        var loadCts = _loadCts = CancelSwap(_loadCts);
        var generation = ++_loadGeneration;
        _btnRefresh.Enabled = false;
        _loadInProgress = true;

        try
        {
            var catalog = await _catalogService.LoadAsync(
                CatalogService.DefaultSourceUrl,
                new Progress<string>(SetStatus),
                loadCts.Token,
                preferBundled: !forceRefresh);

            // 基于内存结果做裁剪，不读磁盘；写盘延后到 generation 校验后，避免旧任务覆盖新结果。
            var validKeys = catalog.Channels.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pruned = new ConcurrentDictionary<string, CheckResult>(
                _results.Where(kv => validKeys.Contains(kv.Key)), StringComparer.OrdinalIgnoreCase);
            if (generation != _loadGeneration)
                return;
            if (!catalog.FromCache && catalog.Channels.Count > 0)
            {
                _results = pruned;
                _ = Task.Run(() => _checker.SaveResults(pruned));
            }

            ApplyCatalog(catalog);
            _degradedNoCatalog = catalog.Channels.Count == 0;
            if (!_degradedNoCatalog)
                _autoRetriedNoCatalog = false;

            if (!_results.Values.Any(r => r.IsOnline))
                _filterPanel.SetStatusFilter("全部", notify: false);

            await ApplyFilterAsync();
            if (_degradedNoCatalog && catalog.DegradedReason is { Length: > 0 } reason)
            {
                _grid.SetRows(
                    Array.Empty<Channel>(),
                    "暂时没有频道目录",
                    $"{reason}。网络恢复后可点击下方按钮重试。",
                    showRetryAction: true);
            }
            else
            {
                _ = CacheLogosAsync();
            }

            SetStatus(FormatCatalogStatus(catalog));
        }
        catch (OperationCanceledException)
        {
            if (generation == _loadGeneration)
                SetStatus("加载已取消");
        }
        catch (Exception ex)
        {
            AppLog.Error($"片源加载失败（forceRefresh={forceRefresh}）", ex);
            if (generation != _loadGeneration)
                return;
            _degradedNoCatalog = _catalog is not { Channels.Count: > 0 };
            SetStatus($"片源加载失败：{ex.Message}");
            if (_degradedNoCatalog)
            {
                _grid.SetRows(
                    Array.Empty<Channel>(),
                    "片源加载失败",
                    $"{ex.Message}。可点击下方按钮重试。",
                    showRetryAction: true);
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                _loadInProgress = false;
                _btnRefresh.Enabled = true;
            }
        }
    }

    private static string FormatCatalogStatus(Catalog catalog)
    {
        if (catalog.DegradedReason is { Length: > 0 } reason)
            return $"{reason}：{catalog.Channels.Count:N0} 个频道";
        return catalog.FromCache
            ? $"已加载缓存目录：{catalog.Channels.Count:N0} 个频道"
            : $"片源已更新：新增 {catalog.AddedSincePrevious}，移除 {catalog.RemovedSincePrevious}，现有 {catalog.Channels.Count:N0} 个频道";
    }

    private void OnNetworkAvailabilityChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnNetworkAvailabilityChanged(sender, e));
            return;
        }

        if (!NetworkStatus.IsOnline)
        {
            _checkCts?.Cancel();
            _logoCts?.Cancel();
            SetStatus("网络已断开：缓存目录仍可浏览，测活与台标缓存已暂停。", StatusSeverity.Warning);
            return;
        }

        if (_degradedNoCatalog && !_autoRetriedNoCatalog && !_loadInProgress)
        {
            _autoRetriedNoCatalog = true;
            SetStatus("网络已恢复，正在重试片源…");
            _ = LoadCatalogAsync(forceRefresh: true);
            return;
        }

        SetStatus("网络已恢复，可点击「更新片源」同步最新频道。");
    }

    private async Task StartCheckAsync(bool forceAll = false)
    {
        if (_catalog is null || !_btnCheck.Enabled)
            return;
        if (!NetworkStatus.IsOnline)
        {
            SetStatus("当前离线，已跳过测活；网络恢复后可重试。", StatusSeverity.Warning);
            return;
        }

        // 「开始检测」扫描全部频道（不受当前筛选影响），中国大陆/港澳台优先、其它国家随后；
        // 普通点击只测过期/未检测频道，Shift+点击忽略 TTL 强制全部重测。
        var targets = ChannelListFilter.OrderForChecking(_catalog.Channels);
        if (targets.Count == 0)
        {
            SetStatus("当前没有可检测的频道");
            return;
        }

        // 取消仍在运行的旧测活，避免旧结果晚到覆盖新任务。
        var checkCts = _checkCts = CancelSwap(_checkCts);
        var generation = ++_checkGeneration;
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

        var startedUtc = DateTimeOffset.UtcNow;
        try
        {
            var checkedResults = await _checker.CheckAsync(
                targets,
                (int)_numericConcurrency.Value,
                (int)_numericTimeout.Value * 1000,
                liveResults,
                progress,
                checkCts.Token,
                freshTtl: forceAll ? null : ChannelChecker.FreshTtl);
            if (generation != _checkGeneration)
                return; // 已被更新的测活取代
            _results = new ConcurrentDictionary<string, CheckResult>(checkedResults, StringComparer.OrdinalIgnoreCase);

            await ApplyFilterAsync();
            var online = _results.Values.Count(r => r.IsOnline);
            var checkedNow = checkedResults.Values.Count(r => r.CheckedAtUtc >= startedUtc);
            SetStatus($"检测完成：本次检测 {checkedNow:N0} / 全部 {targets.Count:N0} 个频道，在线 {online:N0} 个");
        }
        catch (OperationCanceledException)
        {
            if (generation != _checkGeneration)
                return;
            _results = new ConcurrentDictionary<string, CheckResult>(liveResults, StringComparer.OrdinalIgnoreCase);
            _grid.InvalidateStatusColumns();
            SetStatus("检测已取消（已完成结果已保存）");
        }
        catch (Exception ex)
        {
            AppLog.Error("频道测活失败", ex);
            if (generation == _checkGeneration)
                SetStatus($"检测失败：{ex.Message}", StatusSeverity.Warning);
        }
        finally
        {
            if (generation == _checkGeneration)
            {
                _btnCheck.Enabled = true;
                _btnStop.Enabled = false;
                _progress.Value = 0;
            }
        }
    }

    private bool _logoCaching;

    private async Task CacheLogosAsync()
    {
        if (_catalog is null || _logoCaching)
            return;
        if (!NetworkStatus.IsOnline)
        {
            SetStatus("当前离线，已跳过台标缓存。", isBackground: true);
            return;
        }

        _logoCaching = true;
        var logoCts = _logoCts = CancelSwap(_logoCts);
        // 刷新发布包种子索引（发布包升级/目录变更后仍可命中，不重复下载）。
        LogoStore.RefreshSeedNames();
        // 存量缓存一次性迁移：旧版落盘的大原图洗成小图（有标记文件，只跑一次）。
        _ = Task.Run(() => LogoStore.NormalizeExistingCache());
        var progress = new Progress<(int Done, int Total)>(p =>
            SetStatus($"后台缓存台标 {p.Done}/{p.Total}", isBackground: true));

        try
        {
            var saved = await LogoStore.CacheAllAsync(
                _catalog.Channels, 8, progress, logoCts.Token);
            if (saved > 0)
                SetStatus($"台标缓存完成：新保存 {saved} 个", isBackground: true);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancel on shutdown/refresh
        }
        catch (Exception ex)
        {
            // Logo caching errors shouldn't disrupt viewing
            AppLog.Warn($"台标缓存失败：{ex.Message}");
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
        var filterIds = _onlyFavorites
            ? new HashSet<string>(_favorites.Ids, StringComparer.OrdinalIgnoreCase)
            : _onlyRecent
                ? new HashSet<string>(_history.Keys, StringComparer.OrdinalIgnoreCase)
                : null;
        IReadOnlyList<Channel> channelsSnapshot = filterIds is null
            ? _catalog.Channels
            : _catalog.Channels.Where(c => filterIds.Contains(c.Key)).ToArray();
        var resultsSnapshot = _results;
        var sortCol = _gridSortColumn;
        var sortAsc = _gridSortAscending;

        var filterCts = _filterCts = CancelSwap(_filterCts);
        var token = filterCts.Token;
        var generation = Interlocked.Increment(ref _filterGeneration);

        try
        {
            var (filtered, elapsedMs) = await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var list = ChannelListFilter.FilterAndSort(channelsSnapshot, resultsSnapshot, criteria, sortCol, sortAsc, token);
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
                emptyHint: _onlyFavorites
                    ? "还没有收藏频道。右键任意频道选择「加入收藏」，或点击工具栏「收藏」返回全部频道。"
                    : criteria.OnlyOnline || criteria.StatusFilter == "在线"
                        ? "当前只显示「在线」频道。可先点击「开始测活」，或点击下方按钮查看全部频道。"
                        : "可尝试缩短关键字、取消部分国家或分类勾选。",
                showResetAction: true);

            if (!_hasPlaybackFault)
            {
                var maxRows = ChannelListFilter.MaxVisibleRows;
                var truncated = _view.Count >= maxRows && channelsSnapshot.Count > maxRows;
                SetStatus(truncated
                    ? $"显示前 {_view.Count:N0} / {channelsSnapshot.Count:N0} 个频道（列表上限 {maxRows}，可用搜索缩小范围；{elapsedMs} ms）"
                    : $"显示 {_view.Count:N0} / {channelsSnapshot.Count:N0} 个频道（{elapsedMs} ms）");
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer filter input
        }
        catch (Exception ex)
        {
            SetStatus($"筛选失败：{ex.Message}", StatusSeverity.Warning);
        }
    }

    private void PlayChannel(Channel channel) => _ = PlayChannelAsync(channel);

    /// <summary>播放某台时只复检该台状态并落盘；其它台沿用上次扫描/复检的缓存结果。</summary>
    private void RefreshChannelStatus(Channel channel)
    {
        if (!NetworkStatus.IsOnline || !_btnCheck.Enabled || IsDisposed)
            return;

        var timeoutMs = (int)_numericTimeout.Value * 1000;
        var snapshot = _results;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _checker.CheckOneAndSaveAsync(channel, timeoutMs, snapshot).ConfigureAwait(false);
                if (IsDisposed || !IsHandleCreated)
                    return;
                BeginInvoke(() =>
                {
                    if (IsDisposed)
                        return;
                    _results[channel.Key] = result;
                    _grid.InvalidateStatusColumns();
                    if (_filterPanel.GetCriteria().StatusFilter != "全部")
                        _ = ApplyFilterAsync();
                });
            }
            catch (Exception ex)
            {
                // 单台复检失败不影响播放，但留下日志便于排障。
                AppLog.Warn($"频道复检失败：{channel.Name}：{ex.Message}");
            }
        });
    }

    private async Task PlayChannelAsync(Channel channel)
    {
        RefreshChannelStatus(channel);
        if (_player is null || !_player.IsReady)
        {
            _playerPanel.ShowStatus("播放器不可用，请检查 VLC 运行库。");
            return;
        }
        try
        {
            _currentChannel = channel;
            _history.Add(channel.Key, channel.Name);
            _hasPlaybackFault = false;
            _isChannelActive = true;
            _subtitleCoordinator?.OnChannelSwitching();
            _playerPanel.SetPlaybackFault(null, isFatal: false);
            _playerPanel.HideStatus();
            _playerPanel.SetNowPlaying(channel);
            SetStatus($"正在连接：{channel.Name}");
            await _player.PlayAsync(channel);
            if (!IsDisposed)
                _playerPanel.SyncFromPlayer();
            _ = LoadEpgAsync(channel);
        }
        catch (Exception ex)
        {
            ShowPlayerError(ex.Message);
        }
    }

    private async Task LoadEpgAsync(Channel channel)
    {
        try
        {
            // 用独立 CTS：片源加载的取消不应中断 EPG，避免标题栏节目信息永久消失。
            var epgCts = _epgCts = CancelSwap(_epgCts);
            var (current, next) = await _epg.GetNowNextAsync(_catalog?.EpgUrl, channel.Id, epgCts.Token)
                .ConfigureAwait(false);
            if (IsDisposed || !ReferenceEquals(_currentChannel, channel))
                return;
            BeginInvoke(() =>
            {
                if (!IsDisposed && ReferenceEquals(_currentChannel, channel))
                    _playerPanel.SetEpg(current?.Title, next?.Title, current?.Description);
            });
        }
        catch (OperationCanceledException)
        {
            // 关闭或换台取消，属正常路径。
        }
        catch (Exception ex)
        {
            // EPG 拉取失败不影响播放。
            AppLog.Warn($"EPG 拉取失败：{channel.Name}：{ex.Message}");
        }
    }

    private void ExportFavorites()
    {
        if (_favorites.Ids.Count == 0)
        {
            SetStatus("暂无收藏可导出");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Title = "导出收藏频道",
            Filter = "文本文件 (*.txt)|*.txt",
            FileName = $"iptv-favorites-{DateTime.Now:yyyyMMdd}.txt"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, _favorites.Export(), new System.Text.UTF8Encoding(false));
            SetStatus($"已导出 {_favorites.Ids.Count} 个收藏");
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}", StatusSeverity.Warning);
        }
    }

    private void ImportFavorites()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入收藏频道",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            var added = _favorites.Import(File.ReadAllText(dialog.FileName));
            _ = ApplyFilterAsync();
            SetStatus(added > 0 ? $"已导入 {added} 个新收藏" : "没有新增收藏");
        }
        catch (Exception ex)
        {
            SetStatus($"导入失败：{ex.Message}", StatusSeverity.Warning);
        }
    }

    private void ExportCurrentPlaylist()
    {
        if (_view.Count == 0)
        {
            SetStatus("当前列表为空，没有可导出的频道");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Title = "导出当前频道列表",
            Filter = "M3U 播放列表 (*.m3u)|*.m3u|文本文件 (*.txt)|*.txt",
            FileName = $"iptv-{DateTime.Now:yyyyMMdd-HHmm}.m3u"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            var lines = new List<string>(_view.Count * 2 + 1) { "#EXTM3U" };
            foreach (var channel in _view)
            {
                static string Attr(string? value) => (value ?? string.Empty).Replace("\"", "&quot;");
                var ua = channel.Headers.FirstOrDefault(h => h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).Value;
                var referer = channel.Headers.FirstOrDefault(h => h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)).Value;
                lines.Add($"#EXTINF:-1 tvg-id=\"{Attr(channel.Id)}\" tvg-logo=\"{Attr(channel.Logo)}\" " +
                          $"tvg-country=\"{Attr(channel.CountryCode)}\" tvg-language=\"{Attr(channel.Language)}\" " +
                          $"group-title=\"{Attr(channel.CategoryText)}\"" +
                          (string.IsNullOrWhiteSpace(ua) ? string.Empty : $" http-user-agent=\"{Attr(ua)}\"") +
                          (string.IsNullOrWhiteSpace(referer) ? string.Empty : $" http-referrer=\"{Attr(referer)}\"") +
                          $",{channel.Name}");
                lines.Add(channel.Url);
            }
            File.WriteAllLines(dialog.FileName, lines, new System.Text.UTF8Encoding(false));
            SetStatus($"已导出 {_view.Count:N0} 个频道：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", "IPTV 播放器",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowChannelDetails(Channel channel)
    {
        var status = _results.TryGetValue(channel.Key, out var result) ? result : null;
        using var dialog = new ChannelDetailsDialog(channel, status, _catalog?.EpgUrl, _epg);
        dialog.ShowDialog(this);
    }

    private void ShowSummary()
    {
        var text = _catalog is not null
            ? CatalogService.BuildReadableSummary(_catalog)
            : _catalogService.ReadCachedSummary() ?? "暂无分类统计";
        var history = _catalogService.ReadHistory();
        if (history.Count > 0)
        {
            text += Environment.NewLine + Environment.NewLine + "【片源变更历史（最近 60 次）】";
            text += Environment.NewLine + string.Join(Environment.NewLine, history
                .OrderByDescending(h => h.AtUtc)
                .Select(h => $"{h.AtUtc.LocalDateTime:yyyy-MM-dd HH:mm}  新增 {h.Added}  移除 {h.Removed}  现有 {h.Total}"));
        }
        using var dialog = new SummaryDialog(_catalog, text)
        {
            OnNavigate = (dimension, value) =>
            {
                _filterPanel.ApplyStatisticsFilter(dimension, value);
                SetStatus($"已从统计筛选：{dimension} = {value}");
            }
        };
        dialog.ShowDialog(this);
        SetStatus($"分类统计文件：{CacheStore.PathFor("catalog-summary.txt")}");
    }

    private void HandlePlaybackStatus(PlaybackStatusInfo info)
    {
        if (IsDisposed)
            return;

        var wasFault = _hasPlaybackFault;
        _hasPlaybackFault = info.IsFault;
        _isChannelActive = info.State is not PlaybackHealthState.Idle;

        if (info.IsFault)
        {
            var severity = info.IsFatal ? StatusSeverity.Error : StatusSeverity.Warning;
            var prefix = info.IsFatal ? "✕ " : "⚠ ";
            SetStatus($"{prefix}{info.Message}", severity);
            _playerPanel.SetPlaybackFault(info.Message, info.IsFatal);
            if (info.State == PlaybackHealthState.Error)
                _playerPanel.ShowStatus(info.Message);
        }
        else
        {
            var severity = info.State == PlaybackHealthState.Playing
                ? StatusSeverity.Playing
                : StatusSeverity.Normal;
            SetStatus(info.Message, severity);
            _playerPanel.SetPlaybackFault(
                null,
                isFatal: false,
                notifyRecovery: wasFault && info.State == PlaybackHealthState.Playing);
            if (info.State is PlaybackHealthState.Playing or PlaybackHealthState.Connecting or PlaybackHealthState.Idle)
                _playerPanel.HideStatus();
        }
    }

    private void ShowPlayerError(string message)
    {
        _hasPlaybackFault = true;
        _playerPanel.SetPlaybackFault(message, isFatal: true);
        _playerPanel.ShowStatus(message);
        SetStatus($"✕ {message}", StatusSeverity.Error);
    }

    private void SetStatus(string text) => SetStatus(text, StatusSeverity.Normal);

    private void SetStatus(string text, StatusSeverity severity = StatusSeverity.Normal, bool isBackground = false)
    {
        if (IsDisposed || _statusLabel.IsDisposed)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(() => SetStatus(text, severity, isBackground));
            return;
        }

        if (isBackground && (_hasPlaybackFault || _isChannelActive))
            return;

        _statusLabel.Text = text;
        switch (severity)
        {
            case StatusSeverity.Error:
                _statusLabel.ForeColor = Theme.ErrorText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            case StatusSeverity.Warning:
                _statusLabel.ForeColor = Theme.WarningText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            case StatusSeverity.Playing:
                _statusLabel.ForeColor = Theme.OnlineText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            default:
                _statusLabel.ForeColor = Theme.TextSecondary;
                _statusLabel.Font = Theme.Font(8.5f);
                break;
        }
    }

}
