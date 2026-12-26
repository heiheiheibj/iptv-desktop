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
    private readonly ContextMenuStrip _checkMenu = new();
    private readonly ContextMenuStrip _otherMenu = new();
    private readonly ToolStripMenuItem _updateItem = new("检查更新");
    private readonly ToolStripMenuItem _performanceItem = new("性能检查");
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
    private readonly PlaybackFailoverCoordinator _playback;
    private readonly ChannelListState _list = new();
    private readonly UiThreadWatchdog _watchdog;

    private readonly FullscreenController _fullscreen;
    private readonly CatalogController _catalogController;
    private readonly PlaylistCoordinator _playlist;
    private readonly CheckController _checkController;
    private readonly CaptionController _captionController;
    private readonly RecordingController _recordingController;

    private PlayerService? _player;
    private Channel? _currentChannel => _playback.Current;
    private CancellationTokenSource? _epgCts;
    private readonly ScheduledRecordingCoordinator _schedule;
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
        _playlist = new PlaylistCoordinator(_catalogController, merged =>
        {
            MigrateLocalChannelRecords(merged);
            ApplyCatalog(merged);
            _ = ApplyFilterAsync();
        }, (text, severity) => SetStatus(text, severity));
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
        _playback = new PlaybackFailoverCoordinator(_checkController);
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

        _schedule = new ScheduledRecordingCoordinator(_scheduledStore, channel =>
        {
            if (!_fullscreen.IsFullscreen)
                _grid.SelectChannel(channel);
            return PlayChannelAsync(channel);
        }, task => _recordingController.StartScheduledAsync(task,
            _player?.NetworkCachingMs ?? PlayerService.DefaultNetworkCachingMs,
            () => ExecuteScheduledPostAction(task.PostAction)), (message, severity) => SetStatus(message, severity));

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
        _grid.FavoriteProvider = channel => _favorites.Contains(channel.LineKey);
        _grid.FavoriteToggleRequested += (_, channel) =>
        {
            var added = _favorites.Toggle(channel.LineKey);
            _grid.Invalidate();
            SetStatus(added ? $"已加入收藏：{channel.Name}" : $"已取消收藏：{channel.Name}");
            if (_list.Favorites)
                _ = ApplyFilterAsync();
        };

        _filterPanel.Changed += (_, _) => _ = ApplyFilterAsync();
        _grid.ChannelActivated += (_, channel) => _ = PlayChannelAsync(channel);
        _grid.ScheduledRecordRequested += (_, channel) => CreateScheduledRecording(channel);
        _grid.ChannelDetailsRequested += (_, channel) => ShowChannelDetails(channel);
        _grid.EpgGuideRequested += (_, channel) => ShowEpgGuide(channel);
        _grid.ShowAllRequested += (_, _) =>
        {
            _list.Reset();
            UpdateToggleButtons();
            _filterPanel.Clear();
        };
        _grid.SortRequested += (_, req) =>
        {
            _list.SetSort(req.Column, req.Ascending);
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
            if (_player is { IsReady: true } && _currentChannel is not null && _playback.Active && !_recordingController.IsRecording)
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
        _checkMenu.Items.Add("测活全部", null, (_, _) => StartCheckWithFreshPrompt(full: true));
        _checkMenu.Items.Add("测活列表", null, (_, _) => StartCheckWithFreshPrompt(full: false));
        _btnCheck.Click += (_, _) => _checkMenu.Show(_btnCheck, new Point(0, _btnCheck.Height + 4));
        _btnStop.Click += (_, _) => _checkController.StopScan();
        _btnSummary.Click += (_, _) => ShowSummary();
        _btnTheme.Click += (_, _) => ShowThemeMenu();
        _btnScheduledRecord.Click += (_, _) => OpenScheduledRecordsManager();
        _btnImport.Click += (_, _) => ShowImportMenu();
        _schedule.Changed += UpdateScheduledButtonText;
        _scheduleTimer.Tick += async (_, _) => await _schedule.TickAsync();
        _btnTranslationSettings.Click += (_, _) => _captionController.ShowSettingsDialog(_player);
        _otherMenu.Items.Add(_updateItem);
        _otherMenu.Items.Add(_performanceItem);
        _otherMenu.Opening += (_, _) => _performanceItem.Enabled = _captionController.CanRunPerformanceCheck;
        _performanceItem.Click += (_, _) => _ = _captionController.RunPerformanceCheckAsync(
            _player, null, visible => _playerPanel.SetCaptionButtonVisible(visible));
        _updateItem.Click += (_, _) => _ = CheckForUpdatesManualAsync();
        _btnOther.Click += (_, _) => _otherMenu.Show(_btnOther, new Point(0, _btnOther.Height + 4));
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
            if (_list.Rows.Count == 0)
            {
                SetStatus("当前列表为空");
                return;
            }
            var added = 0;
            foreach (var channel in _list.Rows)
            {
                if (_favorites.Ids.Add(channel.LineKey))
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
        _list.ToggleFavorites();
        UpdateToggleButtons();
        _ = ApplyFilterAsync();
        SetStatus(_list.Favorites ? $"只看收藏：{_favorites.Ids.Count} 个频道" : "已显示全部频道");
    }

    private void ToggleRecentFilter()
    {
        _list.ToggleRecent();
        UpdateToggleButtons();
        _ = ApplyFilterAsync();
        SetStatus(_list.Recent ? $"只看最近观看：{_history.Keys.Count} 个频道" : "已显示全部频道");
    }

    private void UpdateToggleButtons()
    {
        _btnFavorites.Text = _list.Favorites ? "收藏中" : "收藏";
        _btnRecent.Text = _list.Recent ? "最近中" : "最近";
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
            MigrateLocalChannelRecords(cachedCatalog);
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
                string.Equals(c.LineKey, _lastChannelKey, StringComparison.OrdinalIgnoreCase) || c.LegacyKeys.Contains(_lastChannelKey, StringComparer.OrdinalIgnoreCase));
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
                        !(session.PlannedEndUtc <= DateTimeOffset.UtcNow) &&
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
            null,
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
            var source = player.CurrentChannel;
            void ApplyError()
            {
                if (IsDisposed || !ReferenceEquals(source, _currentChannel))
                    return;
                // 播放器初始化或更改解码设置失败，不代表当前线路失效。
                SetStatus(message, AppStatusSeverity.Warning);
                if (source is null) _playerPanel.ShowStatus(message);
                else _playerPanel.ShowOsd(message, 3600);
            }
            if (InvokeRequired) BeginInvoke(ApplyError);
            else ApplyError();
        };
        player.StatusChanged += (_, info) =>
        {
            var source = player.CurrentChannel;
            void ApplyStatus()
            {
                if (ReferenceEquals(source, _currentChannel))
                    HandlePlaybackStatus(info);
            }
            if (InvokeRequired) BeginInvoke(ApplyStatus);
            else ApplyStatus();
        };
        player.PlaybackStarted += (_, _) =>
        {
            var source = player.CurrentChannel;
            void OnStarted()
            {
                if (IsDisposed || _currentChannel is not { } ch || !ReferenceEquals(source, ch))
                    return;
                _schedule.PlaybackOutcome(ch, null);
                _playback.Started(ch);
                _lastChannelKey = ch.LineKey;
                _history.Add(ch.LineKey, ch.Name);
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
        if (_firstScanPrompted || _checkController.Results.Count > 0 || IsDisposed || _list.Rows.Count == 0)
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
            SetStatus("已跳过扫描：随时可点工具栏「测活」中的「测活全部」或「测活列表」更新频道状态。");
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
        if (_currentChannel is { } current)
            _schedule.PlaybackOutcome(current, "已停止播放");
        _playback.Stop();
        _lastChannelKey = string.Empty;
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
        if (_list.Rows.Count == 0 || _player is not { IsReady: true })
        {
            _playerPanel.ShowOsd("当前没有可切换的频道");
            return;
        }
        var next = _list.NextIndex(_currentChannel, delta);
        var channel = _list.Rows[next];
        _ = PlayChannelAsync(channel);
        if (!_fullscreen.IsFullscreen)
            _grid.SelectChannel(channel);
        _playerPanel.ShowOsd($"频道 {next + 1}/{_list.Rows.Count}：{channel.Name}");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        NetworkStatus.Changed -= OnNetworkAvailabilityChanged;
        _themeMenu.Dispose();
        _favoriteMenu.Dispose();
        _importMenu.Dispose();
        _checkMenu.Dispose();
        _otherMenu.Dispose();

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
        _schedule.Close();
        _scheduleTimer.Dispose();
        _recordingController.Dispose();
        _captionController.Dispose();
        _catalogController.CancelAll();
        _checkController.CancelAll();
        _list.Cancel();
        _epgCts?.Cancel();
        _epgApiHttpClient.Dispose();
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

    private void MigrateLocalChannelRecords(Catalog catalog)
    {
        _checkController.MigrateToCatalog(catalog.Channels);
        _favorites.MigrateToCatalog(catalog.Channels);
        _history.MigrateToCatalog(catalog.Channels);
    }

    private Task LoadCatalogAsync(bool forceRefresh = false)
    {
        return _catalogController.LoadAsync(
            forceRefresh,
            enabled => _btnRefresh.Enabled = enabled,
            catalog =>
            {
                MigrateLocalChannelRecords(catalog);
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

    private void StartCheckWithFreshPrompt(bool full)
    {
        if (!full && _list.Rows.Count == 0)
        {
            SetStatus("当前列表为空，没有可测活的频道", AppStatusSeverity.Warning);
            return;
        }

        // 混合列表只补测未检测或过期项。仅当整个目标范围都命中缓存时询问是否强制重测。
        var subset = full ? null : _list.Rows.ToArray();
        IReadOnlyList<Channel>? targets = full ? _catalogController.CurrentCatalog?.Channels : subset;
        var force = (ModifierKeys & Keys.Shift) != 0;
        if (!force && targets is { Count: > 0 } && _checkController.AreAllFresh(targets))
        {
            force = MessageBox.Show(this,
                $"这 {targets.Count:N0} 个频道在最近 6 小时内都已检测过。\n是否强制重新检测？",
                full ? "测活全部" : "测活列表", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            if (!force) return;
        }
        _ = StartCheckAsync(forceAll: force, subset: subset);
    }

    private Task StartCheckAsync(bool forceAll = false, IReadOnlyList<Channel>? subset = null) =>
        _checkController.StartScanAsync(
            _catalogController.CurrentCatalog,
            (int)_numericConcurrency.Value,
            (int)_numericTimeout.Value * 1000,
            forceAll,
            _btnCheck.Enabled,
            (canCheck, canStop, pct) =>
            {
                _btnCheck.Enabled = canCheck;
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
        try
        {
            var page = await _list.RefreshAsync(catalog.Channels, _checkController.Results, criteria,
                _favorites.Ids, _history.Keys, _playback.Penalty);
            if (IsDisposed || page is null)
                return;

            _grid.SetRows(
                _list.Rows,
                emptyTitle: "没有符合当前筛选条件的频道",
                emptyHint: _list.Favorites
                    ? "还没有收藏频道。右键任意频道选择「加入收藏」，或点击工具栏「收藏」返回全部频道。"
                    : criteria.OnlyOnline || criteria.StatusFilter == "在线"
                        ? "当前只显示「在线」频道。可先点击「测活全部」或「测活列表」，或点击下方按钮查看全部频道。"
                        : "可尝试缩短关键字、取消部分国家或分类勾选。",
                showResetAction: true);

            if (!_playback.HasFault)
                SetStatus(page.Status);
        }
        catch (Exception ex)
        {
            SetStatus($"筛选失败：{ex.Message}", AppStatusSeverity.Warning);
        }
    }

    private Task<bool> PlayChannelAsync(Channel channel) => PlayChannelAsync(channel, isFailover: false);

    private async Task<bool> PlayChannelAsync(Channel channel, bool isFailover)
    {
        if (_player is null || !_player.IsReady)
        {
            _playerPanel.ShowStatus("播放器不可用，请检查 VLC 运行库。");
            return false;
        }
        try
        {
            if (_recordingController.IsRecording && !string.Equals(_currentChannel?.LineKey, channel.LineKey, StringComparison.Ordinal))
                _recordingController.Stop(silentIfIdle: true);
            if (_currentChannel is { } previous && !ReferenceEquals(previous, channel))
                _schedule.PlaybackOutcome(previous, "已切换频道");
            _playback.Begin(channel, isFailover);
            _captionController.OnChannelSwitching();
            _playerPanel.SetPlaybackFault(null, isFatal: false);
            _playerPanel.HideStatus();
            _playerPanel.SetNowPlaying(channel);
            SetStatus($"正在连接：{channel.Name}");
            await _player.PlayAsync(channel);
            if (IsDisposed || !ReferenceEquals(_currentChannel, channel))
                return false;
            _playerPanel.SyncFromPlayer();
            _ = LoadEpgAsync(channel);
            return true;
        }
        catch (Exception ex)
        {
            if (!IsDisposed && ReferenceEquals(channel, _currentChannel))
                ShowPlayerError(ex.Message);
            return false;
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
            if (_catalogController.CurrentCatalog is { } catalog)
                _favorites.MigrateToCatalog(catalog.Channels);
            _ = ApplyFilterAsync();
            SetStatus(added > 0 ? $"已导入 {added} 个新收藏" : "没有新增收藏");
        }
        catch (Exception ex)
        {
            SetStatus($"导入失败：{ex.Message}", AppStatusSeverity.Warning);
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

    private void HandlePlaybackStatus(PlaybackStatusInfo info)
    {
        if (IsDisposed)
            return;

        var wasFault = _playback.HasFault;
        _playback.Observe(info);
        if (info.IsFault)
        {
            var severity = info.IsFatal ? AppStatusSeverity.Error : AppStatusSeverity.Warning;
            var prefix = info.IsFatal ? "✕ " : "⚠ ";
            SetStatus($"{prefix}{info.Message}", severity);
            _playerPanel.SetPlaybackFault(info.Message, info.IsFatal);
            if (info.State == PlaybackHealthState.Error)
                _playerPanel.ShowStatus(info.Message);
            if (info.IsFatal)
                HandleFatalPlaybackFailure(info.Message);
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
        _playerPanel.SetPlaybackFault(message, isFatal: true);
        _playerPanel.ShowStatus(message);
        SetStatus($"✕ {message}", AppStatusSeverity.Error);
        HandleFatalPlaybackFailure(message);
    }

    private void HandleFatalPlaybackFailure(string message)
    {
        if (_currentChannel is { } channel)
            _schedule.PlaybackOutcome(channel, message);
        _playback.Failed(message);
        _grid.InvalidateStatusColumns();
        _ = _playback.TrySwitchAsync(_catalogController.CurrentCatalog?.Channels,
            () => IsDisposed || _schedule.IsLaunching || _recordingController.IsRecording,
            alt =>
            {
                SetStatus($"⚠ 当前线路中断，自动切换备用源：{alt.Name}", AppStatusSeverity.Warning);
                _playerPanel.ShowOsd($"线路异常，自动切换备用源：{alt.Name}", 2800);
                if (!_fullscreen.IsFullscreen)
                    _grid.SelectChannel(alt);
                return PlayChannelAsync(alt, isFailover: true);
            });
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

        if (!_scheduledStore.TryAddOrUpdate(dialog.ResultTask, out var conflict))
        {
            SetStatus(conflict is null
                ? "预约未保存，请检查缓存目录权限和磁盘空间。"
                : $"预约失败：与已有任务 {conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm}）时间冲突", AppStatusSeverity.Warning);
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
        _schedule.Changed += dlg.ReloadRows;
        try { dlg.ShowDialog(this); }
        finally { _schedule.Changed -= dlg.ReloadRows; }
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

    private bool AnotherRecordingDue() =>
        _recordingController.IsRecording || _schedule.HasDueRecording();

    private void ExecuteScheduledPostAction(ScheduledPostAction action)
    {
        if (IsDisposed || action == ScheduledPostAction.None)
            return;

        if (AnotherRecordingDue())
        {
            SetStatus("下一场录制已到点，已跳过上一场的自动关闭操作");
            return;
        }

        if (action == ScheduledPostAction.CloseApp)
        {
            SetStatus("定时录制已完成，正在自动关闭软件…");
            var closeTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            closeTimer.Tick += (_, _) =>
            {
                closeTimer.Stop();
                closeTimer.Dispose();
                if (!IsDisposed && !AnotherRecordingDue())
                    Close();
            };
            closeTimer.Start();
            return;
        }

        if (action == ScheduledPostAction.ShutdownPc)
        {
            using var countdown = new ShutdownCountdownDialog();
            if (countdown.ShowDialog(this) != DialogResult.OK || AnotherRecordingDue())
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

    private void ShowSummary() => _playlist.ShowSummary(this, (dimension, value) =>
    {
        _list.Reset();
        UpdateToggleButtons();
        _filterPanel.ApplyStatisticsFilter(dimension, value);
        SetStatus($"已从统计筛选：{value}");
    });

    private void ShowImportMenu()
    {
        _importMenu.Items.Clear();
        _importMenu.Items.Add("更新在线片源 (F5)", null, (_, _) => _ = LoadCatalogAsync(forceRefresh: true));
        _importMenu.Items.Add("分类统计摘要…", null, (_, _) => ShowSummary());
        _importMenu.Items.Add(new ToolStripSeparator());
        _importMenu.Items.Add("导入本地 M3U / M3U8 文件…", null, (_, _) => _ = _playlist.ImportLocalM3uAsync(this));
        _importMenu.Items.Add("导入 M3U 订阅链接 (URL)…", null, (_, _) => _ = _playlist.ImportUrlM3uAsync(this));

        _importMenu.Items.Add("导出", null, (_, _) => _playlist.ExportCurrentPlaylist(this, _list.Rows));
        var customOnlyItem = new ToolStripMenuItem("只看自定义导入频道")
        {
            Checked = _list.Custom
        };
        customOnlyItem.Click += (_, _) =>
        {
            _list.ToggleCustom();
            UpdateToggleButtons();
            _ = ApplyFilterAsync();
            SetStatus(_list.Custom ? "筛选模式：仅显示自定义导入频道" : "已恢复显示全部来源频道");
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
                if (!catalog.FromCache && catalog.Channels.Count > 0)
                {
                    if (_list.Custom) _list.ToggleCustom();
                    MigrateLocalChannelRecords(catalog);
                    _checkController.PruneToCatalog(catalog.Channels, persist: true);
                }
                ApplyCatalog(catalog);
                _ = ApplyFilterAsync();
            },
            _ => { });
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

        if (isBackground && (_playback.HasFault || _playback.Active))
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

                _updateItem.Text = $"检查更新（新版 v{result.LatestVersionText}）";
                _btnOther.SetDisplay("其它", Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft);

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
        _updateItem.Enabled = false;
        SetStatus("正在检查 GitHub 最新版本…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await UpdateService.CheckForUpdatesAsync(cancellationToken: cts.Token).ConfigureAwait(true);
            if (IsDisposed)
                return;

            if (result.HasUpdate)
            {
                _updateItem.Text = $"检查更新（新版 v{result.LatestVersionText}）";
                _btnOther.SetDisplay("其它", Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft);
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
                _updateItem.Enabled = true;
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
            SetStatus($"已跳过 v{result.LatestVersionText} 弹窗提醒，可随时点击「其它」菜单中的检查更新");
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
