using System.Drawing.Drawing2D;
using LibVLCSharp.WinForms;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop.Controls;

public sealed class PlayerPanel : UserControl, Theme.IThemeAware, Theme.IThemeManaged
{
    private readonly Panel _stage = new();
    private readonly Panel _idleStage = new();
    private readonly Panel _overlay = new();
    private readonly Panel _controlBar = new();
    private readonly TableLayoutPanel _controlLayout = new();
    private readonly Label _status = new();
    private readonly Label _nowPlaying = new();
    private readonly Label _volumeLabel = new();
    private readonly Label _osd = new();
    private readonly System.Windows.Forms.Timer _osdTimer = new();
    private readonly Button _btnPause = new();
    private readonly Button _btnStop = new();
    private readonly Button _btnFullscreen = new();
    private readonly Button _btnRecord = new();
    private readonly ContextMenuStrip _recordMenu = new();
    private readonly Button _btnCache = new();
    private readonly ContextMenuStrip _cacheMenu = new();
    private readonly Button _btnCaption = new();
    private readonly Button _btnVideo = new();
    private readonly Button _btnMute = new();
    private readonly VolumeSlider _volume = new();

    private int _networkCachingMs = PlayerService.DefaultNetworkCachingMs;
    private bool _isPlaying;
    private bool _isRecording;
    private bool _recordConvertMp4;
    private int _timedRecordMinutes;
    private DateTimeOffset? _scheduledEndUtc;
    private bool _isPaused;
    private bool _isMuted;
    private bool _isFullscreen;
    private string? _faultText;
    private bool _faultIsFatal;

    public event EventHandler? FullscreenRequested;
    public event EventHandler? PauseToggleRequested;
    public event EventHandler? StopRequested;
    public event EventHandler? CaptionToggleRequested;
    public event EventHandler? CaptionSettingsRequested;
    public event EventHandler? VideoSettingsRequested;
    public event EventHandler<int>? NetworkCachingChanged;
    public event EventHandler? RecordToggleRequested;
    public event EventHandler? OpenRecordingsFolderRequested;
    public event EventHandler? ChangeRecordingFolderRequested;
    public event EventHandler<bool>? RecordConvertMp4Changed;
    public event EventHandler<int>? TimedRecordMinutesChanged;
    public event EventHandler? SnapshotRequested;

    public PlayerService? Player { get; set; }

    public VideoView View { get; }

    public void SetRecordConvertMp4(bool enabled) => _recordConvertMp4 = enabled;
    public void SetTimedRecordMinutes(int minutes, DateTimeOffset? scheduledEndUtc = null)
    {
        _timedRecordMinutes = Math.Max(0, minutes);
        _scheduledEndUtc = scheduledEndUtc;
    }

    public void SetRecordingState(bool recording, TimeSpan elapsed)
    {
        _isRecording = recording;
        if (recording)
        {
            _btnRecord.Text = $"● {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
            _btnRecord.BackColor = Theme.Error;
            _btnRecord.ForeColor = Theme.OnAccentText;
            _btnRecord.FlatAppearance.BorderColor = Theme.Error;
            _btnRecord.FlatAppearance.MouseOverBackColor = Theme.ErrorHover;
        }
        else
        {
            _btnRecord.Text = "录像";
            _btnRecord.BackColor = Theme.PlayerControl;
            _btnRecord.ForeColor = Theme.PlayerText;
            _btnRecord.FlatAppearance.BorderColor = Theme.PlayerBorder;
            _btnRecord.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        }
        RefreshNowPlayingText();
    }

    public void SetNetworkCachingMs(int ms)
    {
        _networkCachingMs = Math.Clamp(ms, PlayerService.MinNetworkCachingMs, PlayerService.MaxNetworkCachingMs);
        var sec = Math.Round(_networkCachingMs / 1000.0, 1);
        _btnCache.Text = $"缓冲 {sec:0.#}s";
    }

    public Rectangle GetVideoScreenBounds() => View.Visible
        ? View.RectangleToScreen(View.ClientRectangle)
        : _stage.RectangleToScreen(_stage.ClientRectangle);

    public void SetCaptionButtonVisible(bool visible)
    {
        _btnCaption.Visible = visible;
        if (_controlLayout.ColumnStyles.Count > 1)
            _controlLayout.ColumnStyles[1].Width = visible ? 68 : 0;
    }

    public void SetCaptionActive(bool active, string? languageCode = null)
    {
        if (!active)
        {
            _btnCaption.Text = "字幕";
            _btnCaption.ForeColor = Theme.PlayerText;
            return;
        }

        var tag = languageCode?.Trim().ToLowerInvariant() switch
        {
            "ja" => "日",
            "ko" => "韩",
            "yue" => "粤",
            _ => "英"
        };
        _btnCaption.Text = $"字幕·{tag}";
        _btnCaption.ForeColor = Theme.Online;
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        _btnPause.Text = paused ? "继续" : "暂停";
        _btnPause.ForeColor = paused ? Theme.WarningText : Theme.PlayerText;
    }

    public PlayerPanel()
    {
        Theme.EnableDoubleBuffering(this);
        Dock = DockStyle.Fill;
        BackColor = Theme.Player;
        Padding = new Padding(0);

        _stage.Dock = DockStyle.Fill;
        _stage.BackColor = Theme.Player;
        Theme.EnableDoubleBuffering(_stage);

        View = new VideoView
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Player
        };
        View.DoubleClick += (_, _) => FullscreenRequested?.Invoke(this, EventArgs.Empty);
        // VLC 原生子窗口在待机时会越界绘制出黑块，待机期间直接隐藏，播放时再显示。
        View.Visible = false;
        _stage.Controls.Add(View);

        _idleStage.Dock = DockStyle.Fill;
        _idleStage.BackColor = Theme.Player;
        Theme.EnableDoubleBuffering(_idleStage);
        _idleStage.Paint += (_, e) => AppAssets.DrawIdlePlayerStage(e.Graphics, _idleStage.ClientRectangle);
        _idleStage.Resize += (_, _) => _idleStage.Invalidate();
        _idleStage.DoubleClick += (_, _) => FullscreenRequested?.Invoke(this, EventArgs.Empty);
        _stage.Controls.Add(_idleStage);
        _idleStage.BringToFront();

        _overlay.Dock = DockStyle.Fill;
        _overlay.BackColor = Color.FromArgb(205, Theme.Player);
        _overlay.Visible = false;
        _status.Dock = DockStyle.Fill;
        _status.TextAlign = ContentAlignment.MiddleCenter;
        _status.ForeColor = Theme.PlayerText;
        _status.Font = Theme.Font(10.5f, FontStyle.Bold);
        _overlay.Controls.Add(_status);
        _stage.Controls.Add(_overlay);

        _osd.Dock = DockStyle.Bottom;
        _osd.Height = 34;
        _osd.BackColor = Color.FromArgb(215, Theme.PlayerElevated);
        _osd.ForeColor = Theme.PlayerText;
        _osd.Font = Theme.Font(9.5f, FontStyle.Bold);
        _osd.TextAlign = ContentAlignment.MiddleCenter;
        _osd.AutoEllipsis = true;
        _osd.Padding = new Padding(12, 0, 12, 0);
        _osd.Visible = false;
        _stage.Controls.Add(_osd);

        BuildControlBar();

        Controls.Add(_stage);
        Controls.Add(_controlBar);

        _osdTimer.Interval = 3600;
        _osdTimer.Tick += (_, _) =>
        {
            _osdTimer.Stop();
            if (_isFullscreen && !string.IsNullOrEmpty(_faultText))
                ApplyFaultOsd();
            else
                _osd.Visible = false;
        };
    }

    public void ApplyTheme(ThemePalette previous, ThemePalette current) => ApplyPlayerTheme();

    /// <summary>
    /// 播放器区域在所有皮肤下保持深色影院风：直接按当前 Theme.Player* 重新赋值，
    /// 不走通用值映射（同色值跨角色会映射错位）。
    /// </summary>
    private void ApplyPlayerTheme()
    {
        BackColor = Theme.Player;
        _stage.BackColor = Theme.Player;
        _idleStage.BackColor = Theme.Player;
        _overlay.BackColor = Color.FromArgb(205, Theme.Player);
        _status.ForeColor = Theme.PlayerText;
        if (string.IsNullOrEmpty(_faultText))
        {
            _osd.BackColor = Color.FromArgb(215, Theme.PlayerElevated);
            _osd.ForeColor = Theme.PlayerText;
        }

        _controlBar.BackColor = Theme.PlayerElevated;
        _controlLayout.BackColor = Theme.PlayerElevated;
        _nowPlaying.ForeColor = _isPlaying ? Theme.PlayerText : Theme.PlayerMuted;
        _volumeLabel.ForeColor = Theme.PlayerMuted;

        ApplyIconButtonTheme(_btnStop);
        ApplyIconButtonTheme(_btnMute);

        _btnFullscreen.BackColor = Theme.PlayerControl;
        _btnFullscreen.ForeColor = Theme.PlayerText;
        _btnFullscreen.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnFullscreen.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnFullscreen.FlatAppearance.MouseDownBackColor = Theme.PlayerControlHover;
        _btnCaption.BackColor = Theme.PlayerControl;
        _btnCaption.ForeColor = Theme.PlayerText;
        _btnCaption.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnVideo.BackColor = Theme.PlayerControl;
        _btnVideo.ForeColor = Theme.PlayerText;
        _btnVideo.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnPause.BackColor = Theme.PlayerControl;
        _btnPause.ForeColor = _isPaused ? Theme.WarningText : Theme.PlayerText;
        _btnPause.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnPause.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnCache.BackColor = Theme.PlayerControl;
        _btnCache.ForeColor = Theme.PlayerText;
        _btnCache.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnCache.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        if (!_isRecording)
        {
            _btnRecord.BackColor = Theme.PlayerControl;
            _btnRecord.ForeColor = Theme.PlayerText;
            _btnRecord.FlatAppearance.BorderColor = Theme.PlayerBorder;
            _btnRecord.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        }

        _volume.Invalidate();
        _idleStage.Invalidate();
        _controlBar.Invalidate(true);
    }

    private static void ApplyIconButtonTheme(Button btn)
    {
        btn.BackColor = Theme.PlayerElevated;
        btn.ForeColor = Theme.PlayerText;
        btn.FlatAppearance.MouseOverBackColor = Theme.PlayerControl;
        btn.FlatAppearance.MouseDownBackColor = Theme.PlayerElevated;
    }

    private void BuildControlBar()
    {
        _controlBar.Dock = DockStyle.Bottom;
        _controlBar.Height = 46;
        _controlBar.BackColor = Theme.PlayerElevated;
        _controlBar.Padding = new Padding(12, 0, 12, 0);
        Theme.EnableDoubleBuffering(_controlBar);
        _controlBar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.PlayerBorder, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _controlBar.Width, 0);
        };

        _controlLayout.Dock = DockStyle.Fill;
        _controlLayout.ColumnCount = 11;
        _controlLayout.RowCount = 1;
        _controlLayout.BackColor = Theme.PlayerElevated;
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); // 0: Now playing
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 68));  // 1: Caption
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));  // 2: Record
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));  // 3: Network cache
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));  // 4: Pause/Resume
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));  // 5: Stop
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));  // 6: Mute
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 146)); // 7: Volume slider
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));  // 8: Volume %
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));  // 9: Fullscreen
        _controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));  // 10: Video decode

        _nowPlaying.Dock = DockStyle.Fill;
        _nowPlaying.ForeColor = Theme.PlayerMuted;
        _nowPlaying.Font = Theme.Font(9, FontStyle.Bold);
        _nowPlaying.TextAlign = ContentAlignment.MiddleLeft;
        _nowPlaying.AutoEllipsis = true;
        _nowPlaying.Text = "未选择频道";
        _nowPlaying.Padding = new Padding(16, 0, 8, 0);
        _nowPlaying.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var dotColor = _isPlaying ? Theme.Online : Theme.PlayerMuted;
            using var b = new SolidBrush(dotColor);
            e.Graphics.FillEllipse(b, 2, (_nowPlaying.Height - 8) / 2f, 8, 8);
        };

        _btnCaption.Text = "字幕";
        _btnCaption.Dock = DockStyle.Fill;
        _btnCaption.FlatStyle = FlatStyle.Flat;
        _btnCaption.BackColor = Theme.PlayerControl;
        _btnCaption.ForeColor = Theme.PlayerText;
        _btnCaption.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnCaption.Cursor = Cursors.Hand;
        _btnCaption.Margin = new Padding(4, 8, 0, 8);
        _btnCaption.AccessibleName = "开启或关闭实时字幕";
        _epgTooltip.SetToolTip(_btnCaption, "左键：开启/关闭实时中文字幕\n右键：选择翻译语言（英文 / 日语 / 韩语 / 粤语）及性能检查");
        _btnCaption.Click += (_, _) => CaptionToggleRequested?.Invoke(this, EventArgs.Empty);
        _btnCaption.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) CaptionSettingsRequested?.Invoke(this, EventArgs.Empty);
        };

        _btnVideo.Text = "画面";
        _btnVideo.Dock = DockStyle.Fill;
        _btnVideo.FlatStyle = FlatStyle.Flat;
        _btnVideo.BackColor = Theme.PlayerControl;
        _btnVideo.ForeColor = Theme.PlayerText;
        _btnVideo.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnVideo.Cursor = Cursors.Hand;
        _btnVideo.Margin = new Padding(4, 8, 0, 8);
        _btnVideo.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnVideo.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnVideo.AccessibleName = "画面硬件解码与反交错设置";
        _epgTooltip.SetToolTip(_btnVideo, "硬件解码 / 反交错设置（纯净版同样可用）");
        _btnVideo.Click += (_, _) => VideoSettingsRequested?.Invoke(this, EventArgs.Empty);
        _btnVideo.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) VideoSettingsRequested?.Invoke(this, EventArgs.Empty);
        };

        _btnRecord.Text = "录像";
        _btnRecord.Dock = DockStyle.Fill;
        _btnRecord.FlatStyle = FlatStyle.Flat;
        _btnRecord.BackColor = Theme.PlayerControl;
        _btnRecord.ForeColor = Theme.PlayerText;
        _btnRecord.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnRecord.Cursor = Cursors.Hand;
        _btnRecord.Margin = new Padding(4, 8, 0, 8);
        _btnRecord.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnRecord.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnRecord.AccessibleName = "开始或停止录像";
        _btnRecord.Click += (_, _) => RecordToggleRequested?.Invoke(this, EventArgs.Empty);
        _btnRecord.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) ShowRecordMenu();
        };

        _btnCache.Text = "缓冲 3s";
        _btnCache.Dock = DockStyle.Fill;
        _btnCache.FlatStyle = FlatStyle.Flat;
        _btnCache.BackColor = Theme.PlayerControl;
        _btnCache.ForeColor = Theme.PlayerText;
        _btnCache.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnCache.Cursor = Cursors.Hand;
        _btnCache.Margin = new Padding(4, 8, 0, 8);
        _btnCache.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnCache.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnCache.AccessibleName = "调整直播流缓冲时长";
        _btnCache.Click += (_, _) => ShowCacheMenu();

        _btnPause.Text = "暂停";
        _btnPause.Dock = DockStyle.Fill;
        _btnPause.FlatStyle = FlatStyle.Flat;
        _btnPause.BackColor = Theme.PlayerControl;
        _btnPause.ForeColor = Theme.PlayerText;
        _btnPause.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnPause.Cursor = Cursors.Hand;
        _btnPause.Margin = new Padding(4, 8, 0, 8);
        _btnPause.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnPause.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnPause.AccessibleName = "暂停或继续播放";
        _btnPause.Visible = false;
        _btnPause.Click += (_, _) => PauseToggleRequested?.Invoke(this, EventArgs.Empty);

        ConfigureIconButton(_btnStop, VectorIconKind.Stop, "停止播放");
        _btnStop.Visible = false;
        _btnStop.Click += (_, _) =>
        {
            StopRequested?.Invoke(this, EventArgs.Empty);
            SetNowPlaying(null);
        };

        ConfigureIconButton(_btnMute, VectorIconKind.VolumeOn, "静音 / 取消静音");
        _btnMute.Paint += (_, e) =>
        {
            var kind = _isMuted || _volume.Value == 0 ? VectorIconKind.VolumeMute : VectorIconKind.VolumeOn;
            var color = _isMuted ? Theme.Error : Theme.PlayerText;
            AppAssets.DrawIcon(e.Graphics, kind, new RectangleF((_btnMute.Width - 16) / 2f, (_btnMute.Height - 16) / 2f, 16, 16), color, 1.7f);
        };
        _btnMute.Click += (_, _) =>
        {
            if (Player is null) return;
            Player.Mute = !Player.Mute;
            SyncFromPlayer();
        };

        _volume.Minimum = 0;
        _volume.Maximum = 125;
        _volume.Value = 100;
        _volume.Dock = DockStyle.Fill;
        _volume.Margin = new Padding(4, 10, 4, 10);
        _volume.ValueChanged += (_, _) =>
        {
            _volumeLabel.Text = $"{_volume.Value}%";
            ApplyVolume();
            _btnMute.Invalidate();
        };

        _volumeLabel.Dock = DockStyle.Fill;
        _volumeLabel.ForeColor = Theme.PlayerMuted;
        _volumeLabel.Font = Theme.Font(8.5f, FontStyle.Bold);
        _volumeLabel.TextAlign = ContentAlignment.MiddleLeft;
        _volumeLabel.Text = "100%";

        _btnFullscreen.Text = "  全屏";
        _btnFullscreen.Dock = DockStyle.Fill;
        _btnFullscreen.FlatStyle = FlatStyle.Flat;
        _btnFullscreen.BackColor = Theme.PlayerControl;
        _btnFullscreen.ForeColor = Theme.PlayerText;
        _btnFullscreen.Font = Theme.Font(8.5f, FontStyle.Bold);
        _btnFullscreen.Cursor = Cursors.Hand;
        _btnFullscreen.Margin = new Padding(4, 8, 0, 8);
        _btnFullscreen.FlatAppearance.BorderColor = Theme.PlayerBorder;
        _btnFullscreen.FlatAppearance.MouseOverBackColor = Theme.PlayerControlHover;
        _btnFullscreen.TextAlign = ContentAlignment.MiddleRight;
        _btnFullscreen.Padding = new Padding(0, 0, 10, 0);
        _btnFullscreen.Paint += (_, e) =>
        {
            AppAssets.DrawIcon(e.Graphics, VectorIconKind.Fullscreen,
                new RectangleF(10, (_btnFullscreen.Height - 14) / 2f, 14, 14), Theme.PlayerText, 1.6f);
        };
        _btnFullscreen.Click += (_, _) => FullscreenRequested?.Invoke(this, EventArgs.Empty);

        _controlLayout.Controls.Add(_nowPlaying, 0, 0);
        _controlLayout.Controls.Add(_btnCaption, 1, 0);
        _controlLayout.Controls.Add(_btnRecord, 2, 0);
        _controlLayout.Controls.Add(_btnCache, 3, 0);
        _controlLayout.Controls.Add(_btnPause, 4, 0);
        _controlLayout.Controls.Add(_btnStop, 5, 0);
        _controlLayout.Controls.Add(_btnMute, 6, 0);
        _controlLayout.Controls.Add(_volume, 7, 0);
        _controlLayout.Controls.Add(_volumeLabel, 8, 0);
        _controlLayout.Controls.Add(_btnFullscreen, 9, 0);
        _controlLayout.Controls.Add(_btnVideo, 10, 0);
        _controlBar.Controls.Add(_controlLayout);
    }

    private void ShowRecordMenu()
    {
        _recordMenu.Items.Clear();
        _recordMenu.Items.Add("画面截图 (F12)", null, (_, _) => SnapshotRequested?.Invoke(this, EventArgs.Empty));
        _recordMenu.Items.Add(new ToolStripSeparator());
        _recordMenu.Items.Add("打开录像文件夹", null, (_, _) => OpenRecordingsFolderRequested?.Invoke(this, EventArgs.Empty));
        _recordMenu.Items.Add("更改录像保存目录…", null, (_, _) => ChangeRecordingFolderRequested?.Invoke(this, EventArgs.Empty));

        var timedMenu = new ToolStripMenuItem(_scheduledEndUtc is { } end
            ? $"按预约时间停录（{end.LocalDateTime:MM-dd HH:mm:ss}）" : "定时停录")
        {
            Enabled = !_scheduledEndUtc.HasValue
        };
        foreach (var (mins, label) in new (int Mins, string Label)[]
        {
            (0, "不定时（手动停止）"),
            (15, "15 分钟后自动停录"),
            (30, "30 分钟后自动停录"),
            (60, "60 分钟后自动停录")
        })
        {
            var item = new ToolStripMenuItem(label) { Checked = _timedRecordMinutes == mins };
            item.Click += (_, _) =>
            {
                _timedRecordMinutes = mins;
                TimedRecordMinutesChanged?.Invoke(this, mins);
            };
            timedMenu.DropDownItems.Add(item);
        }
        _recordMenu.Items.Add(timedMenu);

        _recordMenu.Items.Add(new ToolStripSeparator());
        var mp4Item = new ToolStripMenuItem("录完自动无损转存 MP4（需本机 FFmpeg）") { Checked = _recordConvertMp4 };
        mp4Item.Click += (_, _) =>
        {
            _recordConvertMp4 = !_recordConvertMp4;
            RecordConvertMp4Changed?.Invoke(this, _recordConvertMp4);
        };
        _recordMenu.Items.Add(mp4Item);
        _recordMenu.Show(Cursor.Position);
    }

    private void ShowCacheMenu()
    {
        _cacheMenu.Items.Clear();
        foreach (var (ms, label) in new (int Ms, string Label)[]
        {
            (1000, "1 秒（极速换台）"),
            (2000, "2 秒（均衡）"),
            (3000, "3 秒（默认 · 抗抖动）"),
            (5000, "5 秒（海外台/弱网）"),
            (8000, "8 秒（极限稳流）"),
            (12000, "12 秒（极弱网/跨国源）")
        })
        {
            var item = new ToolStripMenuItem(label) { Checked = _networkCachingMs == ms };
            item.Click += (_, _) =>
            {
                SetNetworkCachingMs(ms);
                NetworkCachingChanged?.Invoke(this, ms);
            };
            _cacheMenu.Items.Add(item);
        }
        _cacheMenu.Show(Cursor.Position);
    }

    private static void ConfigureIconButton(Button btn, VectorIconKind kind, string tooltip)
    {
        btn.Dock = DockStyle.Fill;
        btn.FlatStyle = FlatStyle.Flat;
        btn.BackColor = Theme.PlayerElevated;
        btn.ForeColor = Theme.PlayerText;
        btn.Cursor = Cursors.Hand;
        btn.Margin = new Padding(2, 7, 2, 7);
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = Theme.PlayerControl;
        btn.AccessibleName = tooltip;
        if (kind == VectorIconKind.Stop)
        {
            btn.Paint += (_, e) =>
                AppAssets.DrawIcon(e.Graphics, VectorIconKind.Stop,
                    new RectangleF((btn.Width - 14) / 2f, (btn.Height - 14) / 2f, 14, 14), Theme.PlayerMuted, 1.7f);
        }
    }

    private Channel? _playingChannel;
    private string? _epgText;
    private readonly ToolTip _epgTooltip = new() { ShowAlways = true };

    public void SetNowPlaying(Channel? channel)
    {
        _playingChannel = channel;
        _epgText = null;
        if (channel is null)
        {
            _isPlaying = false;
            _faultText = null;
            _faultIsFatal = false;
            _nowPlaying.Text = "未选择频道";
            _nowPlaying.ForeColor = Theme.PlayerMuted;
            _btnPause.Visible = false;
            SetPaused(false);
            _btnStop.Visible = false;
            View.Visible = false;
            _idleStage.Visible = true;
            _idleStage.BringToFront();
            if (_isFullscreen && !_osdTimer.Enabled)
                _osd.Visible = false;
        }
        else
        {
            _isPlaying = true;
            RefreshNowPlayingText();
            _nowPlaying.ForeColor = Theme.PlayerText;
            _btnPause.Visible = true;
            SetPaused(false);
            _btnStop.Visible = true;
            View.Visible = true;
            _idleStage.Visible = false;
        }
        _nowPlaying.Invalidate();
    }

    private void RefreshNowPlayingText()
    {
        if (_playingChannel is null)
            return;
        var baseText = $"正在播放：{_playingChannel.Name}  ·  {_playingChannel.CountryDisplay}";
        var prefix = _isRecording ? "[● 正在录像] " : string.Empty;
        _nowPlaying.Text = prefix + (string.IsNullOrEmpty(_epgText) ? baseText : $"{baseText}  ·  {_epgText}");
    }

    /// <summary>设置当前/下一节目信息（由 EPG 服务异步回填）。</summary>
    public void SetEpg(string? current, string? next, string? description = null)
    {
        if (_playingChannel is null || IsDisposed)
            return;
        _epgText = string.IsNullOrWhiteSpace(current)
            ? null
            : string.IsNullOrWhiteSpace(next)
                ? $"当前：{current}"
                : $"当前：{current}  ·  下一：{next}";
        _epgTooltip.SetToolTip(_nowPlaying, description ?? _epgText ?? string.Empty);
        RefreshNowPlayingText();
        _nowPlaying.Invalidate();
    }

    /// <summary>按播放器当前音量/静音状态同步滑块与按钮显示。</summary>
    public void SyncFromPlayer()
    {
        if (Player is null)
            return;
        var clamped = Math.Clamp(Player.Volume, _volume.Minimum, _volume.Maximum);
        if (_volume.Value != clamped)
            _volume.Value = clamped;
        _volumeLabel.Text = $"{_volume.Value}%";
        _isMuted = Player.Mute;
        _btnMute.Invalidate();
    }

    private void ApplyVolume()
    {
        if (Player is not null)
            Player.Volume = _volume.Value;
    }

    /// <summary>显示 OSD 提示，默认 3.6 秒后自动隐藏；若全屏且存在故障则恢复故障提示。</summary>
    public void ShowOsd(string text, int durationMs = 3600)
    {
        _osd.BackColor = Color.FromArgb(215, Theme.PlayerElevated);
        _osd.ForeColor = Theme.PlayerText;
        _osd.Text = text;
        _osd.Visible = true;
        _osd.BringToFront();
        _osdTimer.Stop();
        _osdTimer.Interval = durationMs;
        _osdTimer.Start();
    }

    /// <summary>设置或清除全屏底部 OSD 区域的播放故障提示。</summary>
    public void SetPlaybackFault(string? message, bool isFatal, bool notifyRecovery = false)
    {
        var hadFault = !string.IsNullOrEmpty(_faultText);
        _faultText = string.IsNullOrWhiteSpace(message) ? null : message;
        _faultIsFatal = isFatal && _faultText is not null;

        if (!_isFullscreen)
            return;

        if (_faultText is not null)
        {
            _osdTimer.Stop();
            ApplyFaultOsd();
        }
        else if (hadFault)
        {
            if (notifyRecovery)
                ShowOsd("● 网络已恢复，继续播放", 2000);
            else if (!_osdTimer.Enabled)
                _osd.Visible = false;
        }
    }

    private void ApplyFaultOsd()
    {
        if (string.IsNullOrEmpty(_faultText))
            return;

        if (_faultIsFatal)
        {
            _osd.BackColor = Theme.PlayerFaultBackground;
            _osd.ForeColor = Theme.PlayerFaultForeground;
            _osd.Text = $"✕ {_faultText}";
        }
        else
        {
            _osd.BackColor = Theme.PlayerWarnBackground;
            _osd.ForeColor = Theme.PlayerWarnForeground;
            _osd.Text = $"⚠ {_faultText}";
        }
        _osd.Visible = true;
        _osd.BringToFront();
    }

    /// <summary>切换全屏模式：隐藏控制栏并显示快捷键或故障提示，退出时恢复。</summary>
    public void SetFullscreenMode(bool fullscreen)
    {
        _isFullscreen = fullscreen;
        _controlBar.Visible = !fullscreen;
        if (fullscreen)
        {
            if (!string.IsNullOrEmpty(_faultText))
                ApplyFaultOsd();
            else
                ShowOsd("双击或按 ESC 退出全屏 ｜ ↑ 加大音量 ｜ ↓ 降低音量直至静音 ｜ M 静音 / 取消静音");
        }
        else
        {
            _osdTimer.Stop();
            _osd.Visible = false;
        }
    }

    public void ShowStatus(string message)
    {
        _status.Text = message;
        _overlay.Visible = true;
        _overlay.BringToFront();
        if (_osd.Visible)
            _osd.BringToFront();
    }

    public void HideStatus() => _overlay.Visible = false;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _osdTimer.Dispose();
            _cacheMenu.Dispose();
            _recordMenu.Dispose();
            _epgTooltip.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class VolumeSlider : Control
    {
        private int _minimum;
        private int _maximum = 125;
        private int _value = 100;
        private bool _dragging;
        private bool _hovered;

        public event EventHandler? ValueChanged;

        public int Minimum { get => _minimum; set { _minimum = value; Invalidate(); } }
        public int Maximum { get => _maximum; set { _maximum = value; Invalidate(); } }

        public int Value
        {
            get => _value;
            set
            {
                var clamped = Math.Clamp(value, _minimum, _maximum);
                if (clamped == _value) return;
                _value = clamped;
                Invalidate();
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public VolumeSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            BackColor = Theme.PlayerElevated;
            TabStop = true;
            AccessibleName = "音量";
            AccessibleRole = AccessibleRole.Slider;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var step = (e.Modifiers & Keys.Shift) != 0 ? 10 : 5;
            switch (e.KeyCode)
            {
                case Keys.Left:
                case Keys.Down:
                    Value -= step; e.Handled = true; break;
                case Keys.Right:
                case Keys.Up:
                    Value += step; e.Handled = true; break;
                case Keys.Home:
                    Value = Minimum; e.Handled = true; break;
                case Keys.End:
                    Value = Maximum; e.Handled = true; break;
            }
            if (e.Handled)
                Invalidate();
        }

        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                Capture = true;
                UpdateFromX(e.X);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
                UpdateFromX(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Value += e.Delta > 0 ? 5 : -5;
        }

        private void UpdateFromX(int x)
        {
            const int pad = 7;
            var span = Math.Max(1, Width - pad * 2);
            var ratio = Math.Clamp((x - pad) / (float)span, 0f, 1f);
            Value = _minimum + (int)Math.Round(ratio * (_maximum - _minimum));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            const int pad = 7;
            var trackW = Math.Max(10, Width - pad * 2);
            var cy = Height / 2f;
            var ratio = _maximum > _minimum ? (_value - _minimum) / (float)(_maximum - _minimum) : 0f;
            var fillW = trackW * ratio;

            var trackRect = new Rectangle(pad, (int)(cy - 2.5f), trackW, 5);
            using (var trackPath = Theme.RoundedRect(trackRect, 2))
            using (var trackBrush = new SolidBrush(Theme.PlayerControlHover))
                g.FillPath(trackBrush, trackPath);

            if (fillW > 2)
            {
                var fillRect = new Rectangle(pad, (int)(cy - 2.5f), Math.Max(4, (int)Math.Round(fillW)), 5);
                using var fillPath = Theme.RoundedRect(fillRect, 2);
                using var fillBrush = new LinearGradientBrush(
                    new PointF(pad, cy), new PointF(pad + trackW, cy),
                    Theme.Primary, Theme.Accent);
                g.FillPath(fillBrush, fillPath);
            }

            var thumbR = _dragging || _hovered ? 6.5f : 5.5f;
            var tx = pad + fillW;
            using var thumbBrush = new SolidBrush(Color.White);
            using var thumbBorder = new Pen(Theme.Primary, 1.5f);
            g.FillEllipse(thumbBrush, tx - thumbR, cy - thumbR, thumbR * 2, thumbR * 2);
            g.DrawEllipse(thumbBorder, tx - thumbR, cy - thumbR, thumbR * 2, thumbR * 2);
        }
    }
}
