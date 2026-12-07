using System.Diagnostics;
using IptvDesktop.Controllers;
using IptvDesktop.Controls;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop;

public partial class MainForm : Form
{
    /// <summary>左侧筛选面板默认分隔位置（像素）。</summary>
    private const int LeftPaneSplitterDistance = 284;
    /// <summary>播放器区域默认占下方内容区的高度比例。</summary>
    private const double PlayerAreaRatio = 0.60;

    private readonly ContextMenuStrip _themeMenu = new();
    private readonly ContextMenuStrip _favoriteMenu = new();
    private readonly ContextMenuStrip _importMenu = new();
    private readonly HashSet<string> _failedUrlsForChannel = new(StringComparer.OrdinalIgnoreCase);
    private readonly FavoriteStore _favorites = new();
    private readonly HistoryStore _history = new();
    private readonly ScheduledRecordStore _scheduledStore = new();
    private readonly System.Windows.Forms.Timer _scheduleTimer = new() { Interval = 1000 };
    private readonly HttpClient _httpClient = CatalogService.CreateHttpClient();
    // EPG API 地址来自用户配置（可信源），且域名可能解析到 127/8 段公网地址，
    // 不能走防 SSRF 的 guarded handler，否则会被误判为回环地址而拒绝连接。
    private readonly HttpClient _epgApiHttpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly EpgService _epg;
    private readonly EpgApiClient _epgApi;
    private readonly TimeShiftProbeService? _timeShiftProbe;
    private readonly ChannelStabilityTracker _stabilityTracker = new();
    private readonly List<Channel> _view = new();
    private readonly UiThreadWatchdog _watchdog;

    private readonly FullscreenController _fullscreen;
    private readonly CatalogController _catalogController;
    private readonly CheckController _checkController;
    private readonly CaptionController _captionController;
    private readonly RecordingController _recordingController;

    private PlayerService? _player;
    private Channel? _currentChannel;
    private Channel? _connectingChannel;
    private Stopwatch? _playConnectWatch;
    private CancellationTokenSource? _epgCts;
    private CancellationTokenSource? _filterCts;
    private long _filterGeneration;
    private string? _gridSortColumn;
    private bool _gridSortAscending = true;
    private bool _onlyFavorites;
    private bool _onlyRecent;
    private bool _onlyCustomImported;
    private bool _hasPlaybackFault;
    private bool _isChannelActive;
    private bool _isAutoFailingOver;
    private bool _isLaunchingScheduledTask;
    private string _themeId = "light";
    private string? _themeFile;
    private bool _firstScanPrompted;
    private bool _firstSubtitleCheckDone;
    private bool _autoResumeLastChannel = true;
    private string _lastChannelKey = string.Empty;
    private CancellationTokenSource? _updateCts;
    private bool _updateChecking;
    private string _skippedUpdateVersion = string.Empty;

    public MainForm()
    {
        InitializeComponent();
        KeyPreview = true;

        _epgApi = new EpgApiClient(_epgApiHttpClient, () => NetworkStatus.IsOnline, AppSettingsStore.Load);
        _epg = new EpgService(_httpClient, () => NetworkStatus.IsOnline, _epgApi);
        _catalogController = new CatalogController(
            new CatalogService(_httpClient),
            () => IsDisposed,
            (text, severity, isBackground) => SetStatus(text, severity, isBackground));
        var startupSettings = AppSettingsStore.Load();
        if (startupSettings.TimeShiftProbeEnabled)
            _timeShiftProbe = new TimeShiftProbeService(null, new TimeShiftCache(), startupSettings);
        _checkController = new CheckController(
            new ChannelChecker(_httpClient, timeShiftProbe: _timeShiftProbe),
            () => IsDisposed,
            (text, severity, isBackground) => SetStatus(text, severity, isBackground),
            work => InvokeRequired
                ? (Task)Invoke(work)
                : work());
        _captionController = new CaptionController(
            this,
            _playerPanel,
            (text, severity, isBackground) => SetStatus(text, severity, isBackground));
        _recordingController = new RecordingController(
            this,
            _playerPanel,
            (text, severity, isBackground) => SetStatus(text, severity, isBackground));
        _recordingController.SetSubtitleHoldMs(_captionController.Options.Subtitle.SrtHoldMs);
        _captionController.OptionsSaved += options =>
            _recordingController.SetSubtitleHoldMs(options.Subtitle.SrtHoldMs);
        _fullscreen = new FullscreenController(this, _outer, _content, _header, _playerPanel)
        {
            SwitchChannelRequested = SwitchChannel,
            AdjustVolumeRequested = AdjustVolume,
            ToggleMuteRequested = ToggleMute,
            TogglePauseRequested = TogglePause,
            ToggleRecordRequested = () =>
                _recordingController.Toggle(_currentChannel, _player?.NetworkCachingMs ?? PlayerService.DefaultNetworkCachingMs),
            ToggleCaptionRequested = () =>
            {
                if (_captionController.IsFeatureAvailable)
                    _ = _captionController.ToggleAsync(_player);
            },
            SnapshotRequested = TakeSnapshot,
            StopPlaybackRequested = StopPlayback,
            RefreshCatalogRequested = () => _ = LoadCatalogAsync(forceRefresh: true),
            FocusSearchRequested = _filterPanel.FocusSearch
        };

        _watchdog = new UiThreadWatchdog(() =>
            $"频道={_currentChannel?.Name ?? "-"} 正在测活={_catalogController.IsLoading || _checkController.IsScanning}");

        WireEvents();

        // 构造完成即给出可交互的加载占位，避免白屏等待。
        _grid.SetRows(
            Array.Empty<Channel>(),
            "正在加载频道目录…",
            "正在读取本地缓存并准备播放器，请稍候。");
        _channelCountBadge.Text = "正在读取缓存…";
    }

    private void WireEvents()
    {
        _grid.ResultProvider = _checkController.TryGetResult;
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
        _grid.ChannelActivated += (_, channel) => _ = PlayChannelAsync(channel);
        _grid.ScheduledRecordRequested += (_, channel) => CreateScheduledRecording(channel);
        _grid.ChannelDetailsRequested += (_, channel) => ShowChannelDetails(channel);
        _grid.EpgGuideRequested += (_, channel) => ShowEpgGuide(channel);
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
        _grid.RetryRequested += (_, _) => _ = LoadCatalogAsync(forceRefresh: true);

        _playerPanel.FullscreenRequested += (_, _) => _fullscreen.Toggle();
        _playerPanel.PauseToggleRequested += (_, _) => TogglePause();
        _playerPanel.StopRequested += (_, _) => StopPlayback();
        _playerPanel.CaptionToggleRequested += (_, _) => _ = _captionController.ToggleAsync(_player);
        _playerPanel.CaptionSettingsRequested += (_, _) =>
            _captionController.ShowContextMenu(_player, Cursor.Position);
        _playerPanel.VideoSettingsRequested += (_, _) =>
            _captionController.ShowVideoContextMenu(_player, Cursor.Position);
        _playerPanel.RecordToggleRequested += (_, _) =>
            _recordingController.Toggle(_currentChannel, _player?.NetworkCachingMs ?? PlayerService.DefaultNetworkCachingMs);
        _playerPanel.OpenRecordingsFolderRequested += (_, _) => _recordingController.OpenRecordingsFolder();
        _playerPanel.ChangeRecordingFolderRequested += (_, _) => _recordingController.ChooseRecordingFolder();
        _playerPanel.RecordConvertMp4Changed += (_, enabled) =>
        {
            _recordingController.SetConvertToMp4(enabled, notifyIfMissingFfmpeg: true);
            AppSettingsStore.Update(s => s.RecordConvertToMp4 = enabled);
        };
        _playerPanel.TimedRecordMinutesChanged += (_, mins) => _recordingController.SetTimedStopMinutes(mins);
        _playerPanel.SnapshotRequested += (_, _) => TakeSnapshot();
        _playerPanel.SizeChanged += (_, _) => _recordingController.RefreshOverlayPosition();
        LocationChanged += (_, _) => _recordingController.RefreshOverlayPosition();
        _captionController.SubtitleCommitted += text => _recordingController.AppendSubtitle(text);
        _recordingController.DirectoryChanged += dir => AppSettingsStore.Update(s =>
        {
            s.RecordingDirectoryHistory ??= new List<string>();
            if (!string.IsNullOrWhiteSpace(s.RecordingDirectory) &&
                !s.RecordingDirectoryHistory.Any(x => string.Equals(x, s.RecordingDirectory, StringComparison.OrdinalIgnoreCase)))
            {
                s.RecordingDirectoryHistory.Add(s.RecordingDirectory);
            }
            s.RecordingDirectory = dir;
            if (string.IsNullOrWhiteSpace(dir))
                return;
            if (!s.RecordingDirectoryHistory.Any(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase)))
                s.RecordingDirectoryHistory.Add(dir);
        });
        _playerPanel.NetworkCachingChanged += (_, ms) =>
        {
            if (_player is not null)
                _player.NetworkCachingMs = ms;
            AppSettingsStore.Update(s => s.NetworkCachingMs = ms);
            var sec = Math.Round(ms / 1000.0, 1);
            if (_player is { IsReady: true } && _currentChannel is not null && _isChannelActive && !_recordingController.IsRecording)
            {
                _ = _player.ReloadCurrentChannelAsync();
                SetStatus($"直播流提前缓冲已设为 {sec:0.#} 秒（已立即重载当前频道生效）");
                _playerPanel.ShowOsd($"直播缓冲：{sec:0.#} 秒（已立即生效）", 2600);
            }
            else
            {
                SetStatus($"直播流提前缓冲已设为 {sec:0.#} 秒（下次换台或重播生效）");
                _playerPanel.ShowOsd($"直播缓冲：{sec:0.#} 秒（下次换台生效）", 2600);
            }
        };

        _btnRefresh.Click += (_, _) => _ = LoadCatalogAsync(forceRefresh: true);
        _btnCheck.Click += (_, _) => StartCheckWithFreshPrompt(full: true);
        _btnCheckList.Click += (_, _) => StartCheckWithFreshPrompt(full: false);
        _btnStop.Click += (_, _) => _checkController.StopScan();
        _btnSummary.Click += (_, _) => ShowSummary();
        _btnTheme.Click += (_, _) => ShowThemeMenu();
        _btnScheduledRecord.Click += (_, _) => OpenScheduledRecordsManager();
        _btnImport.Click += (_, _) => ShowImportMenu();
        _scheduleTimer.Tick += (_, _) => _ = CheckDueScheduledTasksAsync();
        _btnExport.Click += (_, _) => ExportCurrentPlaylist();
        _btnPerfCheck.Click += (_, _) => _ = _captionController.RunPerformanceCheckAsync(
            _player, _btnPerfCheck, visible => _playerPanel.SetCaptionButtonVisible(visible));
        _btnUpdate.Click += (_, _) => _ = CheckForUpdatesManualAsync();
        _btnFavorites.Click += (_, _) => ToggleFavoritesFilter();
        _btnRecent.Click += (_, _) => ToggleRecentFilter();

        BuildFavoriteContextMenu();
        _btnFavorites.ContextMenuStrip = _favoriteMenu;

        NetworkStatus.Changed += OnNetworkAvailabilityChanged;
    }

    private void BuildFavoriteContextMenu()
    {
        _favoriteMenu.Items.Add("导出收藏…", null, (_, _) => ExportFavorites());
        _favoriteMenu.Items.Add("导入收藏…", null, (_, _) => ImportFavorites());
        _favoriteMenu.Items.Add($"收藏当前列表（最多 {ChannelListFilter.MaxVisibleRows:N0}）", null, (_, _) =>
        {
            if (_view.Count == 0)
            {
                SetStatus("当前列表为空");
                return;
            }
            var added = 0;
            foreach (var channel in _view)
            {
                if (_favorites.Ids.Add(channel.Key))
                    added++;
            }
            _favorites.Save();
            SetStatus(added > 0 ? $"已收藏当前列表 {added} 个频道" : "当前列表频道均已收藏");
        });
        _favoriteMenu.Items.Add(new ToolStripSeparator());
        _favoriteMenu.Items.Add("清空收藏", null, (_, _) =>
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
    }

    private void ToggleFavoritesFilter()
    {
        _onlyFavorites = !_onlyFavorites;
        if (_onlyFavorites)
            _onlyRecent = false;
        UpdateToggleButtons();
        _ = ApplyFilterAsync();
        SetStatus(_onlyFavorites ? $"只看收藏：{_favorites.Ids.Count} 个频道" : "已显示全部频道");
    }

    private void ToggleRecentFilter()
    {
        _onlyRecent = !_onlyRecent;
        if (_onlyRecent)
            _onlyFavorites = false;
        UpdateToggleButtons();
        _ = ApplyFilterAsync();
        SetStatus(_onlyRecent ? $"只看最近观看：{_history.Keys.Count} 个频道" : "已显示全部频道");
    }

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

        var previous = Theme.Current;
        Theme.Apply(Theme.ResolveFromSettings(themeId, themeFile));
        ApplyThemeToWindow(previous);
        SetStatus($"皮肤已切换：{Theme.Current.DisplayName}");
    }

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

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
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
            SetStatus($"启动初始化出现问题：{ex.Message}", AppStatusSeverity.Warning);
        }
    }

    private async Task LoadCoreAsync()
    {
        SetStatus("正在读取本地缓存…");
        ActiveControl = _grid;

        _player = new PlayerService(_playerPanel.View, _captionController.Options);
        AttachPlayerEvents(_player);
        _playerPanel.Player = _player;

        var resultsTask = Task.Run(() => _checkController.LoadCachedFromDisk());
        var settingsTask = Task.Run(AppSettingsStore.Load);
        var playerInitTask = _player.InitializeAsync();
        var cachedCatalogTask = _catalogController.LoadCachedAsync();

        _checkController.LoadCachedResults(await resultsTask);
        var settings = await settingsTask;
        var playerReady = await playerInitTask;

        _playerPanel.SetCaptionButtonVisible(_captionController.IsFeatureAvailable);
        _btnPerfCheck.Visible = _captionController.HasSubtitleAssets;
        if (!playerReady)
            _playerPanel.ShowStatus("播放器初始化失败：请确认 VLC 运行库随程序一起发布。");

        _themeId = settings?.ThemeId ?? Theme.Current.Id;
        _themeFile = settings?.ThemeFile;
        _firstScanPrompted = settings?.FirstScanPrompted ?? false;
        _firstSubtitleCheckDone = settings?.FirstSubtitleCheckDone ?? false;
        _skippedUpdateVersion = settings?.SkippedUpdateVersion ?? string.Empty;
        _autoResumeLastChannel = settings?.AutoResumeLastChannel ?? true;
        _lastChannelKey = settings?.LastChannelKey ?? string.Empty;
        var cachingMs = settings?.NetworkCachingMs ?? PlayerService.DefaultNetworkCachingMs;
        _player.NetworkCachingMs = cachingMs;
        _playerPanel.SetNetworkCachingMs(cachingMs);
        _recordingController.SetDirectory(settings?.RecordingDirectory);
        _recordingController.SetConvertToMp4(settings?.RecordConvertToMp4 ?? false);
        _fullscreen.RestoreWindowPlacement(settings);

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
            _catalogController.SetInitialCatalog(cachedCatalog);
            ApplyCatalog(cachedCatalog);
            if (!_checkController.HasAnyOnlineResult())
                _filterPanel.SetStatusFilter("全部", notify: false);
            await ApplyFilterAsync();
            _ = _catalogController.StartLogoCachingAsync(cachedCatalog);
            SetStatus(CatalogController.FormatCatalogStatus(cachedCatalog));
        }
        else
        {
            await LoadCatalogAsync(forceRefresh: false);
        }

        if (_autoResumeLastChannel &&
            !string.IsNullOrWhiteSpace(_lastChannelKey) &&
            _player.IsReady &&
            _catalogController.CurrentCatalog is { Channels.Count: > 0 } loadedCat)
        {
            var lastChannel = loadedCat.Channels.FirstOrDefault(c =>
                string.Equals(c.Key, _lastChannelKey, StringComparison.OrdinalIgnoreCase));
            if (lastChannel is not null)
            {
                _grid.SelectChannel(lastChannel);
                BeginInvoke(() => _ = PlayChannelAsync(lastChannel));
            }
        }

        _scheduledStore.Load();
        UpdateScheduledButtonText();
        _scheduleTimer.Start();

        BeginInvoke(PromptRecoverableRecordings);

        if (CacheStore.IsUsingFallbackTempDirectory)
        {
            SetStatus($"⚠ 主配置目录不可写，配置已暂存系统临时目录（清理后可能丢失）：{CacheStore.CacheDirectory}", AppStatusSeverity.Warning);
        }

        BeginInvoke(() => _ = RunFirstLaunchOnboardingAsync());
        if (settings?.AutoCheckUpdates ?? true)
            BeginInvoke(() => _ = RunAutoUpdateCheckAsync());
    }

    private void PromptRecoverableRecordings()
    {
        if (IsDisposed)
            return;
        IReadOnlyList<RecordingSessionState> sessions;
        try
        {
            sessions = _recordingController.GetRecoverableSessions();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 扫描中断录像失败：{ex.Message}");
            return;
        }
        foreach (var session in sessions)
        {
            if (IsDisposed)
                return;
            ShowRecordingRecoveryPrompt(session);
        }
    }

    private void ShowRecordingRecoveryPrompt(RecordingSessionState session)
    {
        var minutes = session.Segments.Sum(s => Math.Max(0, s.VideoDurationMs)) / 60000.0;
        var canResume = !string.IsNullOrWhiteSpace(session.Channel.Url) &&
                        session.Status == RecordingSessionStatus.Interrupted &&
                        !_recordingController.IsRecording;

        using var dialog = new Form
        {
            Text = "恢复中断的录像",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(460, 236),
            BackColor = Theme.Surface,
            ForeColor = Theme.Text
        };
        dialog.Controls.Add(new Label
        {
            Location = new Point(20, 14),
            Size = new Size(420, 32),
            Text = $"检测到上次录像未完成：{session.Channel.Name}（已录 {minutes:F1} 分钟）",
            BackColor = Theme.Surface,
            ForeColor = Theme.Text
        });
        var countdownLabel = new Label
        {
            Location = new Point(20, 48),
            Size = new Size(420, 20),
            Text = canResume ? "60 秒后自动续录…" : "请手动选择处理方式",
            BackColor = Theme.Surface,
            ForeColor = Theme.TextSecondary
        };
        dialog.Controls.Add(countdownLabel);

        var postActionText = session.OriginalPostAction switch
        {
            ScheduledPostAction.CloseApp => "关闭软件",
            ScheduledPostAction.ShutdownPc => "关闭电脑",
            _ => string.Empty
        };
        CheckBox? postActionCheck = null;
        if (!string.IsNullOrEmpty(postActionText))
        {
            postActionCheck = new CheckBox
            {
                Location = new Point(20, 76),
                Size = new Size(420, 24),
                Text = $"续录完成后仍执行原定时动作「{postActionText}」",
                Checked = false,
                BackColor = Theme.Surface,
                ForeColor = Theme.Text
            };
            dialog.Controls.Add(postActionCheck);
        }

        var y = 118;
        using var countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        void AddButton(string text, Point location, Func<bool> onClick)
        {
            var button = new Button
            {
                Text = text, Location = location, Size = new Size(130, 36),
                BackColor = Theme.SurfaceMuted, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat
            };
            button.Click += (_, _) =>
            {
                countdownTimer.Stop();
                if (!onClick())
                    return; // 续录失败时保持弹窗打开，让用户可改选
                dialog.DialogResult = DialogResult.OK;
                dialog.Close();
            };
            dialog.Controls.Add(button);
        }

        Func<bool> resume = () =>
        {
            var checkedPost = postActionCheck?.Checked ?? false;
            return _recordingController.ResumeSession(
                session.SessionId,
                checkedPost,
                checkedPost ? () => ExecuteScheduledPostAction(session.OriginalPostAction) : null);
        };

        if (canResume)
            AddButton("续录", new Point(20, y), resume);
        AddButton("保存已录片段", new Point(canResume ? 165 : 20, y), () =>
        {
            var result = _recordingController.SaveRecoveredSession(session.SessionId);
            if (result is null)
            {
                SetStatus("保存中断录像失败，已保留会话，可改选续录或丢弃", AppStatusSeverity.Warning, false);
                return false;
            }
            return true;
        });
        AddButton("丢弃", new Point(canResume ? 310 : 165, y), () =>
        {
            _recordingController.DiscardRecoveredSession(session.SessionId);
            SetStatus("已丢弃中断的录像会话", AppStatusSeverity.Normal, false);
            return true;
        });

        if (canResume)
        {
            var secondsLeft = 60;
            countdownTimer.Tick += (_, _) =>
            {
                if (dialog.IsDisposed || !dialog.Visible)
                {
                    countdownTimer.Stop();
                    return;
                }
                secondsLeft--;
                if (secondsLeft > 0)
                {
                    countdownLabel.Text = $"{secondsLeft} 秒后自动续录…";
                    return;
                }
                countdownTimer.Stop();
                // 超时视为用户勾选原定时动作（若存在）；失败时恢复用户原选择
                var wasChecked = postActionCheck?.Checked ?? false;
                if (postActionCheck is not null)
                    postActionCheck.Checked = true;
                if (resume())
                {
                    dialog.DialogResult = DialogResult.OK;
                    dialog.Close();
                }
                else
                {
                    if (postActionCheck is not null)
                        postActionCheck.Checked = wasChecked;
                    countdownLabel.Text = "自动续录失败，请手动选择";
                }
            };
            countdownTimer.Start();
        }

        dialog.ShowDialog(this);
        countdownTimer.Stop();
    }

    private async Task RunFirstLaunchOnboardingAsync()
    {
        ShowFirstRunCheckPrompt();
        if (IsDisposed || !_captionController.HasSubtitleAssets)
            return;

        if (_firstSubtitleCheckDone)
        {
            await _captionController.RefreshNewlyReadyOllamaOnStartupAsync(
                _player,
                visible =>
                {
                    if (!IsDisposed)
                        _playerPanel.SetCaptionButtonVisible(visible);
                });
            return;
        }

        _firstSubtitleCheckDone = true;
        AppSettingsStore.Update(s => s.FirstSubtitleCheckDone = true);
        await _captionController.RunFirstLaunchSetupAsync(
            _player,
            _btnPerfCheck,
            visible =>
            {
                if (!IsDisposed)
                    _playerPanel.SetCaptionButtonVisible(visible);
            });
    }

    private void AttachPlayerEvents(PlayerService player)
    {
        player.Error += (_, message) =>
        {
            if (InvokeRequired) BeginInvoke(() => ShowPlayerError(message));
            else ShowPlayerError(message);
        };
        player.StatusChanged += (_, info) =>
        {
            if (InvokeRequired) BeginInvoke(() => HandlePlaybackStatus(info));
            else HandlePlaybackStatus(info);
        };
        player.PlaybackStarted += (_, _) =>
        {
            void OnStarted()
            {
                if (IsDisposed || _currentChannel is not { } ch)
                    return;
                _stabilityTracker.RecordSuccess(ch.Url);
                long? connectMs = null;
                if (_playConnectWatch is { } watch && ReferenceEquals(_connectingChannel, ch))
                {
                    watch.Stop();
                    connectMs = watch.ElapsedMilliseconds;
                    _playConnectWatch = null;
                    _connectingChannel = null;
                }
                _checkController.RecordPlaybackOutcome(ch, CheckStatus.Online, connectMs);
                _grid.InvalidateStatusColumns();
            }
            if (InvokeRequired) BeginInvoke(OnStarted);
            else OnStarted();
        };
        player.PauseChanged += (_, paused) =>
        {
            void UpdatePause()
            {
                _playerPanel.SetPaused(paused);
                _captionController.OnPaused(paused);
            }
            if (InvokeRequired) BeginInvoke(UpdatePause);
            else UpdatePause();
        };
        player.ChannelSwitching += (_, _) => _captionController.OnChannelSwitching();
        player.VideoPipelineRebuilt += (_, _) =>
        {
            void Rebind()
            {
                _captionController.OnPlayerPipelineRebuilt(_player);
            }
            if (InvokeRequired) BeginInvoke(Rebind);
            else Rebind();
        };
        player.AudioFallbackNotice += (_, message) =>
        {
            void Notify()
            {
                _captionController.OnAudioFallback();
                SetStatus($"⚠ {message}", AppStatusSeverity.Warning);
                MessageBox.Show(this, message, "音频输出提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (InvokeRequired) BeginInvoke(Notify);
            else Notify();
        };
    }

    private void ShowFirstRunCheckPrompt()
    {
        if (_firstScanPrompted || _checkController.Results.Count > 0 || IsDisposed || _view.Count == 0)
            return;

        _firstScanPrompted = true;
        AppSettingsStore.Update(s => s.FirstScanPrompted = true);
        var answer = MessageBox.Show(this,
            "第一次使用本程序，建议先完整扫描一次频道在线状态。\n\n" +
            "扫描结果会自动保存，下次启动直接显示；以后只在你双击某个频道、或再次点击绿色「开始检测」按钮时才更新状态。\n\n" +
            "现在开始扫描吗？",
            "IPTV 直播选台 · 首次使用", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1);

        if (answer == DialogResult.Yes)
            _ = StartCheckAsync();
        else
            SetStatus("已跳过扫描：随时可点工具栏的「测活全部」或「测活列表」更新频道状态。");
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Control && e.Shift && e.KeyCode == Keys.E)
        {
            using var dialog = new EpgSettingsDialog();
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _epgApi.ResetAuthState();
                SetStatus("EPG 与时移设置已保存（时移参数在下次启动时生效）");
            }
            e.Handled = true;
            return;
        }
        if (_fullscreen.HandleFormKeyDown(e, _player is { IsReady: true }))
            return;
        base.OnKeyDown(e);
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
        _lastChannelKey = string.Empty;
        _hasPlaybackFault = false;
        _isChannelActive = false;
        _playerPanel.SetPlaybackFault(null, isFatal: false);
        _playerPanel.HideStatus();
        _player?.Stop();
        _captionController.OnStopped();
        _recordingController.Stop(silentIfIdle: true);
        SetStatus("已停止播放");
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

    private void ToggleMute()
    {
        if (_player is null || !_player.IsReady)
            return;
        _player.Mute = !_player.Mute;
        _playerPanel.SyncFromPlayer();
        _playerPanel.ShowOsd(_player.Mute ? "静音" : $"音量：{_player.Volume}%");
    }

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
        _ = PlayChannelAsync(channel);
        if (!_fullscreen.IsFullscreen)
            _grid.SelectChannel(channel);
        _playerPanel.ShowOsd($"频道 {next + 1}/{_view.Count}：{channel.Name}");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        NetworkStatus.Changed -= OnNetworkAvailabilityChanged;
        _themeMenu.Dispose();
        _favoriteMenu.Dispose();
        _importMenu.Dispose();

        _history.Flush();
        _checkController.FlushPendingSave();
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
            s.FirstSubtitleCheckDone = _firstSubtitleCheckDone;
            s.RecordingDirectory = _recordingController.Directory;
            s.RecordConvertToMp4 = _recordingController.ConvertToMp4;
            s.AutoResumeLastChannel = _autoResumeLastChannel;
            s.LastChannelKey = _lastChannelKey;
            _fullscreen.SaveWindowPlacement(s);
        });

        _fullscreen.Dispose();
        _scheduleTimer.Stop();
        _scheduleTimer.Dispose();
        _recordingController.Dispose();
        _captionController.Dispose();
        _catalogController.CancelAll();
        _checkController.CancelAll();
        _filterCts?.Cancel();
        _epgCts?.Cancel();
        _updateCts?.Cancel();

        var activeTasks = _catalogController.GetActiveTasks()
            .Concat(_checkController.GetActiveTasks())
            .ToArray();
        _player?.Dispose();
        _watchdog.Dispose();
        AppLog.Flush(500);

        if (activeTasks.Length == 0)
        {
            _timeShiftProbe?.Dispose();
            _httpClient.Dispose();
        }
        else
        {
            _ = Task.WhenAny(Task.WhenAll(activeTasks), Task.Delay(500))
                .ContinueWith(_ =>
                {
                    _timeShiftProbe?.Dispose();
                    _httpClient.Dispose();
                }, TaskScheduler.Default);
        }

        base.OnFormClosing(e);
    }

    private void ApplyCatalog(Catalog catalog)
    {
        _channelCountBadge.Text = $"共 {catalog.Channels.Count:N0} 个频道";
        _filterPanel.SetOptions(
            catalog.Channels.Select(c => c.Country),
            catalog.Channels.SelectMany(c => c.Categories.Count == 0
                ? (IEnumerable<string>)new[] { "未分类" }
                : c.Categories),
            catalog.Channels.Select(c => c.Language));
    }

    private Task LoadCatalogAsync(bool forceRefresh = false)
    {
        return _catalogController.LoadAsync(
            forceRefresh,
            enabled => _btnRefresh.Enabled = enabled,
            catalog =>
            {
                _checkController.PruneToCatalog(
                    catalog.Channels,
                    persist: !catalog.FromCache && catalog.Channels.Count > 0);
                ApplyCatalog(catalog);
                if (!_checkController.HasAnyOnlineResult())
                    _filterPanel.SetStatusFilter("全部", notify: false);
                _ = ApplyFilterAsync();
                if (catalog.Channels.Count > 0)
                    _ = _catalogController.StartLogoCachingAsync(catalog);
            },
            degraded =>
            {
                _grid.SetRows(
                    Array.Empty<Channel>(),
                    degraded.DegradedReason is null ? "片源加载失败" : "暂时没有频道目录",
                    $"{degraded.DegradedReason}。网络恢复后可点击下方按钮重试。",
                    showRetryAction: true);
            });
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
            _checkController.CancelAll();
            _catalogController.OnNetworkAvailabilityChanged(false);
            SetStatus("网络已断开：缓存目录仍可浏览，测活与台标缓存已暂停。", AppStatusSeverity.Warning);
            return;
        }

        if (_catalogController.OnNetworkAvailabilityChanged(true))
        {
            SetStatus("网络已恢复，正在重试片源…");
            _ = LoadCatalogAsync(forceRefresh: true);
            return;
        }

        SetStatus("网络已恢复，可点击「更新片源」同步最新频道。");
    }

    /// <summary>是否存在 6 小时内检测过的频道（用于「是否强制重测」询问）。</summary>
    private bool HasFreshCheckResults() =>
        _checkController.Results.Values.Any(r => r.IsFresh(Services.ChannelChecker.FreshTtl));

    private void StartCheckWithFreshPrompt(bool full)
    {
        if (!full && _view.Count == 0)
        {
            SetStatus("当前列表为空，没有可测活的频道", AppStatusSeverity.Warning);
            return;
        }

        // Shift+点击直接强制；普通点击若有 6 小时内结果，先询问是否强制重测。
        if ((ModifierKeys & Keys.Shift) != 0)
        {
            _ = StartCheckAsync(forceAll: true, subset: full ? null : _view.ToArray());
            return;
        }
        if (HasFreshCheckResults())
        {
            bool force = MessageBox.Show(this,
                full
                    ? "最近 6 小时内已经测过频道。\n是否强制重新检测全部频道？\n（选“否”则本次不测）"
                    : $"最近 6 小时内已经测过频道。\n是否强制重新检测当前列表的 {_view.Count:N0} 个频道？\n（选“否”则本次不测）",
                full ? "测活全部" : "测活列表", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (!force) return; // 「否」= 算了，本次不测
            _ = StartCheckAsync(forceAll: true, subset: full ? null : _view.ToArray());
            return;
        }
        _ = StartCheckAsync(forceAll: false, subset: full ? null : _view.ToArray());
    }

    private Task StartCheckAsync(bool forceAll = false, IReadOnlyList<Channel>? subset = null) =>
        _checkController.StartScanAsync(
            _catalogController.CurrentCatalog,
            (int)_numericConcurrency.Value,
            (int)_numericTimeout.Value * 1000,
            forceAll,
            _btnCheck.Enabled && _btnCheckList.Enabled,
            (canCheck, canStop, pct) =>
            {
                _btnCheck.Enabled = canCheck;
                _btnCheckList.Enabled = canCheck;
                _btnStop.Enabled = canStop;
                _progress.Value = pct;
            },
            ApplyFilterAsync,
            _grid.InvalidateStatusColumns,
            subset);

    private async Task ApplyFilterAsync()
    {
        var catalog = _catalogController.CurrentCatalog;
        if (catalog is null)
            return;

        var criteria = _filterPanel.GetCriteria();
        // 收藏夹：列出全部收藏内容，不受国家/分类/语言/状态/搜索等任何条件影响。
        criteria.IgnoreAllFilters = _onlyFavorites;
        criteria.IgnoreCountries = _onlyFavorites;
        criteria.OnlyCustomImported = _onlyFavorites ? false : _onlyCustomImported;
        var filterIds = _onlyFavorites
            ? new HashSet<string>(_favorites.Ids, StringComparer.OrdinalIgnoreCase)
            : _onlyRecent
                ? new HashSet<string>(_history.Keys, StringComparer.OrdinalIgnoreCase)
                : null;
        IReadOnlyList<Channel> channelsSnapshot = filterIds is null
            ? catalog.Channels
            : catalog.Channels.Where(c => filterIds.Contains(c.Key)).ToArray();
        var resultsSnapshot = _checkController.Results;
        var sortCol = _gridSortColumn;
        var sortAsc = _gridSortAscending;

        var prev = _filterCts;
        var filterCts = _filterCts = new CancellationTokenSource();
        prev?.Cancel();
        var token = filterCts.Token;
        var generation = Interlocked.Increment(ref _filterGeneration);

        try
        {
            var (filtered, elapsedMs) = await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var list = ChannelListFilter.FilterAndSort(
                    channelsSnapshot,
                    resultsSnapshot,
                    criteria,
                    sortCol,
                    sortAsc,
                    token,
                    url => _stabilityTracker.GetPenalty(url));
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
                        ? "当前只显示「在线」频道。可先点击「测活全部」或「测活列表」，或点击下方按钮查看全部频道。"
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
        }
        catch (Exception ex)
        {
            SetStatus($"筛选失败：{ex.Message}", AppStatusSeverity.Warning);
        }
    }

    private Task PlayChannelAsync(Channel channel) => PlayChannelAsync(channel, isFailover: false);

    private async Task PlayChannelAsync(Channel channel, bool isFailover)
    {
        if (!isFailover)
            _failedUrlsForChannel.Clear();
        if (!string.IsNullOrWhiteSpace(channel.Url))
            _failedUrlsForChannel.Add(channel.Url);

        if (_player is null || !_player.IsReady)
        {
            _playerPanel.ShowStatus("播放器不可用，请检查 VLC 运行库。");
            return;
        }
        try
        {
            if (_recordingController.IsRecording && !string.Equals(_currentChannel?.Key, channel.Key, StringComparison.Ordinal))
                _recordingController.Stop(silentIfIdle: true);
            _currentChannel = channel;
            _connectingChannel = channel;
            _playConnectWatch = Stopwatch.StartNew();
            _lastChannelKey = channel.Key;
            _history.Add(channel.Key, channel.Name);
            _hasPlaybackFault = false;
            _isChannelActive = true;
            _captionController.OnChannelSwitching();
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
            var prev = _epgCts;
            var epgCts = _epgCts = new CancellationTokenSource();
            prev?.Cancel();
            var (current, next) = await _epg.GetNowNextAsync(
                    _catalogController.CurrentCatalog?.EpgUrl, channel.Id, epgCts.Token)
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
        }
        catch (Exception ex)
        {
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
            SetStatus($"导出失败：{ex.Message}", AppStatusSeverity.Warning);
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
            SetStatus($"导入失败：{ex.Message}", AppStatusSeverity.Warning);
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
            PlaylistExportService.WriteM3u(dialog.FileName, _view);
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
        var catalog = _catalogController.CurrentCatalog;
        var status = _checkController.TryGetResult(channel);
        using var dialog = new ChannelDetailsDialog(channel, status, catalog?.EpgUrl, _epg);
        dialog.ShowDialog(this);
    }

    private void ShowEpgGuide(Channel channel)
    {
        using var dialog = new EpgGuideDialog(channel, _epg);
        dialog.ShowDialog(this);
    }

    private void ShowSummary()
    {
        var catalog = _catalogController.CurrentCatalog;
        var baseText = catalog is not null
            ? CatalogService.BuildReadableSummary(catalog)
            : _catalogController.ReadCachedSummary() ?? "暂无分类统计";
        var text = PlaylistExportService.BuildSummaryWithHistory(baseText, _catalogController.ReadHistory());

        using var dialog = new SummaryDialog(catalog, text)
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
            if (info.State == PlaybackHealthState.Stalled && _currentChannel is { } stalledCh)
                _stabilityTracker.RecordStall(stalledCh.Url);

            var severity = info.IsFatal ? AppStatusSeverity.Error : AppStatusSeverity.Warning;
            var prefix = info.IsFatal ? "✕ " : "⚠ ";
            SetStatus($"{prefix}{info.Message}", severity);
            _playerPanel.SetPlaybackFault(info.Message, info.IsFatal);
            if (info.State == PlaybackHealthState.Error)
                _playerPanel.ShowStatus(info.Message);
            if (info.IsFatal)
            {
                if (_currentChannel is { } failedCh)
                {
                    _stabilityTracker.RecordFailure(failedCh.Url);
                    if (_playConnectWatch is { IsRunning: true } && ReferenceEquals(_connectingChannel, failedCh))
                    {
                        _playConnectWatch.Stop();
                        _playConnectWatch = null;
                        _connectingChannel = null;
                        _checkController.RecordPlaybackOutcome(failedCh, CheckStatus.NetworkError, error: info.Message);
                        _grid.InvalidateStatusColumns();
                    }
                }
                _ = TryAutoFailoverAsync();
            }
        }
        else
        {
            var severity = info.State == PlaybackHealthState.Playing
                ? AppStatusSeverity.Playing
                : AppStatusSeverity.Normal;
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
        if (_currentChannel is { } failedCh)
        {
            _stabilityTracker.RecordFailure(failedCh.Url);
            if (_playConnectWatch is { IsRunning: true } && ReferenceEquals(_connectingChannel, failedCh))
            {
                _playConnectWatch.Stop();
                _playConnectWatch = null;
                _connectingChannel = null;
                _checkController.RecordPlaybackOutcome(failedCh, CheckStatus.NetworkError, error: message);
                _grid.InvalidateStatusColumns();
            }
        }
        _hasPlaybackFault = true;
        _playerPanel.SetPlaybackFault(message, isFatal: true);
        _playerPanel.ShowStatus(message);
        SetStatus($"✕ {message}", AppStatusSeverity.Error);
        _ = TryAutoFailoverAsync();
    }

    private async Task TryAutoFailoverAsync()
    {
        if (IsDisposed || _isAutoFailingOver || _currentChannel is null || _recordingController.IsRecording)
            return;
        if (_failedUrlsForChannel.Count >= 3)
            return;

        var channels = _catalogController.CurrentCatalog?.Channels;
        if (channels is null || channels.Count == 0)
            return;

        var alt = CatalogService.FindAlternateSource(
            channels,
            _currentChannel,
            _failedUrlsForChannel,
            _checkController.TryGetResult,
            url => _stabilityTracker.GetPenalty(url));
        if (alt is null)
            return;

        _isAutoFailingOver = true;
        try
        {
            SetStatus($"⚠ 当前线路中断，自动切换备用源：{alt.Name}", AppStatusSeverity.Warning);
            _playerPanel.ShowOsd($"线路异常，自动切换备用源：{alt.Name}", 2800);
            if (!_fullscreen.IsFullscreen)
                _grid.SelectChannel(alt);
            await PlayChannelAsync(alt, isFailover: true);
        }
        finally
        {
            _isAutoFailingOver = false;
        }
    }

    private void TakeSnapshot()
    {
        if (_player is null || !_player.IsReady || _currentChannel is null)
        {
            _playerPanel.ShowOsd("请先播放频道后再截图", 2000);
            return;
        }

        var path = _player.TakeSnapshot(null, _currentChannel.Name);
        if (string.IsNullOrEmpty(path))
        {
            _playerPanel.ShowOsd("截图失败（画面尚未就绪）", 2200);
            SetStatus("画面截图失败（请确认视频已出画面）", AppStatusSeverity.Warning);
            return;
        }

        _playerPanel.ShowOsd($"已截图：{Path.GetFileName(path)}", 2400);
        SetStatus($"画面截图已保存：{path}", AppStatusSeverity.Playing);
    }

    private void CreateScheduledRecording(Channel channel)
    {
        using var dialog = new ScheduledRecordDialog(channel, checkOverlap: _scheduledStore.FindOverlappingTask);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.ResultTask is null)
            return;

        if (!_scheduledStore.TryAddOrUpdate(dialog.ResultTask, out var conflict) && conflict is not null)
        {
            SetStatus($"预约失败：与已有任务 {conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm}）时间冲突", AppStatusSeverity.Warning);
            return;
        }
        UpdateScheduledButtonText();
        SetStatus($"已预约定时录制：{channel.Name} · {dialog.ResultTask.StartAtLocal:MM-dd HH:mm:ss}（{dialog.ResultTask.DurationMinutes} 分钟，{ScheduledRecordTask.FormatPostAction(dialog.ResultTask.PostAction)}）");
    }

    private void OpenScheduledRecordsManager()
    {
        if (_scheduledStore.Count == 0)
        {
            MessageBox.Show(
                this,
                "当前没有定时录制任务。\n\n请在中间频道列表中选择一个电视台，点击鼠标右键 →「定时录制此频道…」，即可设置开始时间、录制时长以及录完是否自动关闭软件或关电脑。",
                "定时录制",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var dlg = new ScheduledTasksDialog(_scheduledStore, UpdateScheduledButtonText);
        dlg.ShowDialog(this);
        UpdateScheduledButtonText();
    }

    private void UpdateScheduledButtonText()
    {
        if (_btnScheduledRecord.IsDisposed)
            return;
        var count = _scheduledStore.Count;
        _btnScheduledRecord.Text = count > 0 ? $"定时录制 ({count})" : "定时录制";
        _btnScheduledRecord.Invalidate();
    }

    private async Task CheckDueScheduledTasksAsync()
    {
        if (IsDisposed || _isLaunchingScheduledTask)
            return;

        var task = _scheduledStore.PopNextDue(DateTime.Now);
        if (task is null)
            return;

        _isLaunchingScheduledTask = true;
        try
        {
            UpdateScheduledButtonText();
            SetStatus($"● 定时录制到点启动：{task.Channel.Name}（计划 {task.DurationMinutes} 分钟）", AppStatusSeverity.Playing);
            if (!_fullscreen.IsFullscreen)
                _grid.SelectChannel(task.Channel);
            await PlayChannelAsync(task.Channel);
            if (!IsDisposed)
            {
                _recordingController.StartScheduled(
                    task.Channel,
                    _player?.NetworkCachingMs ?? PlayerService.DefaultNetworkCachingMs,
                    task.DurationMinutes,
                    () => ExecuteScheduledPostAction(task.PostAction),
                    task.PostAction,
                    task.Id);
            }
        }
        finally
        {
            _isLaunchingScheduledTask = false;
        }
    }

    private void ExecuteScheduledPostAction(ScheduledPostAction action)
    {
        if (IsDisposed || action == ScheduledPostAction.None)
            return;

        if (action == ScheduledPostAction.CloseApp)
        {
            SetStatus("定时录制已完成，正在自动关闭软件…");
            var closeTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            closeTimer.Tick += (_, _) =>
            {
                closeTimer.Stop();
                closeTimer.Dispose();
                if (!IsDisposed)
                    Close();
            };
            closeTimer.Start();
            return;
        }

        if (action == ScheduledPostAction.ShutdownPc)
        {
            using var countdown = new ShutdownCountdownDialog();
            if (countdown.ShowDialog(this) != DialogResult.OK)
            {
                SetStatus("已取消定时录完自动关机");
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("shutdown", "/s /t 5")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                Close();
            }
            catch (Exception ex)
            {
                SetStatus($"自动关机命令执行失败：{ex.Message}", AppStatusSeverity.Warning);
            }
        }
    }

    private void ShowImportMenu()
    {
        _importMenu.Items.Clear();
        _importMenu.Items.Add("更新在线片源 (F5)", null, (_, _) => _ = LoadCatalogAsync(forceRefresh: true));
        _importMenu.Items.Add("分类统计摘要…", null, (_, _) => ShowSummary());
        _importMenu.Items.Add(new ToolStripSeparator());
        _importMenu.Items.Add("导入本地 M3U / M3U8 文件…", null, (_, _) => _ = ImportLocalM3uAsync());
        _importMenu.Items.Add("导入 M3U 订阅链接 (URL)…", null, (_, _) => _ = ImportUrlM3uAsync());

        var customOnlyItem = new ToolStripMenuItem("只看自定义导入频道")
        {
            Checked = _onlyCustomImported
        };
        customOnlyItem.Click += (_, _) =>
        {
            _onlyCustomImported = !_onlyCustomImported;
            if (_onlyCustomImported)
            {
                _onlyFavorites = false;
                _onlyRecent = false;
                UpdateToggleButtons();
            }
            _ = ApplyFilterAsync();
            SetStatus(_onlyCustomImported ? "筛选模式：仅显示自定义导入频道" : "已恢复显示全部来源频道");
        };
        _importMenu.Items.Add(customOnlyItem);

        _importMenu.Items.Add(new ToolStripSeparator());
        var resumeItem = new ToolStripMenuItem("启动时自动续播上次观看频道")
        {
            Checked = _autoResumeLastChannel
        };
        resumeItem.Click += (_, _) =>
        {
            _autoResumeLastChannel = !_autoResumeLastChannel;
            AppSettingsStore.Update(s => s.AutoResumeLastChannel = _autoResumeLastChannel);
            SetStatus(_autoResumeLastChannel ? "已开启：启动自动续播上次频道" : "已关闭：启动保持待机画面");
        };
        _importMenu.Items.Add(resumeItem);

        _importMenu.Items.Add(new ToolStripSeparator());
        _importMenu.Items.Add("重新加载内置片源（清除自定义合入）", null, (_, _) => _ = ReloadBundledCatalogAsync());
        _importMenu.Show(_btnImport, new Point(0, _btnImport.Height + 4));
    }

    private async Task ImportLocalM3uAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入本地 M3U 播放列表",
            Filter = "M3U 播放列表 (*.m3u;*.m3u8)|*.m3u;*.m3u8|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        await MergeM3uSourceAsync(dialog.FileName);
    }

    private async Task ImportUrlM3uAsync()
    {
        var url = PromptForInputText("导入 M3U 订阅链接", "请输入 http:// 或 https:// 开头的 M3U 播放列表地址：");
        if (string.IsNullOrWhiteSpace(url))
            return;
        await MergeM3uSourceAsync(url.Trim());
    }

    private async Task MergeM3uSourceAsync(string source)
    {
        try
        {
            SetStatus($"正在读取片源：{source}…");
            var added = await _catalogController.ImportCustomM3uAsync(source, merged =>
            {
                ApplyCatalog(merged);
                _ = ApplyFilterAsync();
            });
            SetStatus(added > 0
                ? $"已合入 {added:N0} 个新频道并保存到本地目录"
                : "未发现新的不重复频道（已全部存在）");
        }
        catch (Exception ex)
        {
            SetStatus($"导入片源失败：{ex.Message}", AppStatusSeverity.Warning);
            MessageBox.Show(this, $"导入片源失败：\n{ex.Message}", "导入片源", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task ReloadBundledCatalogAsync()
    {
        var bundled = CatalogService.BundledM3uPath;
        if (!File.Exists(bundled))
        {
            SetStatus("未找到随包内置 M3U，将尝试从默认网络源重新加载");
            await LoadCatalogAsync(forceRefresh: true);
            return;
        }
        await _catalogController.LoadAsync(
            forceRefresh: false,
            enabled => _btnRefresh.Enabled = enabled,
            catalog =>
            {
                ApplyCatalog(catalog);
                _ = ApplyFilterAsync();
            },
            _ => { });
    }

    private string? PromptForInputText(string title, string prompt)
    {
        using var dlg = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(460, 148),
            BackColor = Theme.Surface,
            ForeColor = Theme.Text
        };
        var lbl = new Label
        {
            Text = prompt,
            Location = new Point(16, 16),
            AutoSize = true,
            ForeColor = Theme.Text
        };
        var box = new TextBox
        {
            Location = new Point(16, 44),
            Width = 428,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };
        var ok = new Button
        {
            Text = "确定导入",
            DialogResult = DialogResult.OK,
            Location = new Point(256, 94),
            Size = new Size(92, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText
        };
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(356, 94),
            Size = new Size(88, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text
        };
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        dlg.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        return dlg.ShowDialog(this) == DialogResult.OK ? box.Text : null;
    }

    private void SetStatus(string text) => SetStatus(text, AppStatusSeverity.Normal);

    private void SetStatus(string text, AppStatusSeverity severity = AppStatusSeverity.Normal, bool isBackground = false)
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
            case AppStatusSeverity.Error:
                _statusLabel.ForeColor = Theme.ErrorText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            case AppStatusSeverity.Warning:
                _statusLabel.ForeColor = Theme.WarningText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            case AppStatusSeverity.Playing:
                _statusLabel.ForeColor = Theme.OnlineText;
                _statusLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
                break;
            default:
                _statusLabel.ForeColor = Theme.TextSecondary;
                _statusLabel.Font = Theme.Font(8.5f);
                break;
        }
    }

    private async Task RunAutoUpdateCheckAsync()
    {
        if (IsDisposed)
            return;

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        try
        {
            await Task.Delay(4000, ct).ConfigureAwait(false);
            if (IsDisposed || !NetworkStatus.IsOnline)
                return;

            var result = await UpdateService.CheckForUpdatesAsync(cancellationToken: ct).ConfigureAwait(false);
            if (IsDisposed || ct.IsCancellationRequested || !result.HasUpdate)
                return;

            BeginInvoke(() =>
            {
                if (IsDisposed)
                    return;

                _btnUpdate.SetDisplay(
                    $"新版 v{result.LatestVersionText}",
                    Theme.PrimarySoft,
                    Theme.Primary,
                    Theme.SelectionBg,
                    Theme.Primary);

                if (string.Equals(result.LatestVersionText, _skippedUpdateVersion, StringComparison.OrdinalIgnoreCase))
                    return;

                ShowUpdateDialog(result);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Update] 启动静默检查更新失败：{ex.Message}");
        }
    }

    private async Task CheckForUpdatesManualAsync()
    {
        if (_updateChecking || IsDisposed)
            return;

        _updateChecking = true;
        _btnUpdate.Enabled = false;
        var prevText = _btnUpdate.Text;
        SetStatus("正在检查 GitHub 最新版本…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await UpdateService.CheckForUpdatesAsync(cancellationToken: cts.Token).ConfigureAwait(true);
            if (IsDisposed)
                return;

            if (result.HasUpdate)
            {
                _btnUpdate.SetDisplay(
                    $"新版 v{result.LatestVersionText}",
                    Theme.PrimarySoft,
                    Theme.Primary,
                    Theme.SelectionBg,
                    Theme.Primary);
                SetStatus($"发现新版本 v{result.LatestVersionText}");
                ShowUpdateDialog(result);
            }
            else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                SetStatus($"检查更新失败：{result.ErrorMessage}", AppStatusSeverity.Warning);
                if (MessageBox.Show(
                        this,
                        $"检查更新失败：{result.ErrorMessage}\n\n是否打开 GitHub 发布页查看最新版本？",
                        "检查更新",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    try { UpdateService.OpenReleasePage(result.ReleaseUrl); } catch { }
                }
            }
            else
            {
                SetStatus($"当前已是最新版本 v{result.CurrentVersionText}");
                MessageBox.Show(
                    this,
                    $"当前已是最新版本（v{result.CurrentVersionText}）。",
                    "检查更新",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                SetStatus($"检查更新失败：{ex.Message}", AppStatusSeverity.Warning);
                MessageBox.Show(this, $"检查更新失败：\n{ex.Message}", "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _updateChecking = false;
            if (!IsDisposed)
            {
                _btnUpdate.Enabled = true;
                if (_btnUpdate.Text == prevText)
                    _btnUpdate.Invalidate();
            }
        }
    }

    private void ShowUpdateDialog(UpdateCheckResult result)
    {
        if (IsDisposed)
            return;

        using var dlg = new UpdateDialog(result);
        dlg.ShowDialog(this);

        if (dlg.SkippedVersionRequested)
        {
            _skippedUpdateVersion = result.LatestVersionText;
            AppSettingsStore.Update(s => s.SkippedUpdateVersion = _skippedUpdateVersion);
            SetStatus($"已跳过 v{result.LatestVersionText} 弹窗提醒，可随时点击「新版」按钮更新");
            return;
        }

        if (dlg.UpdateReadyToRestart && !string.IsNullOrWhiteSpace(dlg.ExtractedPatchDir))
        {
            try
            {
                UpdateService.LaunchUpdater(dlg.ExtractedPatchDir);
                Close();
            }
            catch (Exception ex)
            {
                AppLog.Error("[Update] 启动更新替换脚本失败", ex);
                MessageBox.Show(
                    this,
                    $"启动更新程序失败：\n{ex.Message}\n\n也可前往 GitHub 发布页手动覆盖。",
                    "软件更新",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }
}
