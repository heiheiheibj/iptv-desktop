using System.Runtime.InteropServices;
using IptvDesktop.Config;

namespace IptvDesktop.Subtitle;

/// <summary>
/// Independent top-most WinForms window displaying Simplified Chinese subtitles only.
/// Supports mouse dragging (when click-through is disabled), click-through toggle (WS_EX_TRANSPARENT),
/// configurable font size/color/opacity, and min/max display durations via BeginInvoke.
/// </summary>
public sealed class SubtitleForm : Form
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 0x02;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly Label _label;
    private Font _subtitleFont;
    private readonly System.Windows.Forms.Timer _minTimer = new();
    private readonly System.Windows.Forms.Timer _maxTimer = new();
    private readonly SynchronizationContext? _uiContext;

    private SubtitleOptions.SubtitleDisplayOptions _options;
    private DateTime _shownAtUtc = DateTime.MinValue;
    private string? _pendingText;
    private bool _clickThrough;
    private bool _userVisible = true;
    private bool _paused;
    private bool _hasCustomPosition;
    private int _lastAnchorWidth = 1100;
    private int _lastEffectiveFontSize;

    public SubtitleForm(SubtitleOptions.SubtitleDisplayOptions? options = null)
    {
        _options = options ?? new SubtitleOptions.SubtitleDisplayOptions();
        _clickThrough = _options.ClickThrough;
        _uiContext = SynchronizationContext.Current;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        Opacity = Math.Clamp(_options.BackgroundOpacity, 0.2, 0.95);
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        Padding = new Padding(14, 8, 14, 8);
        Size = new Size(760, 86);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

        _subtitleFont = CreateFont(_options.FontFamily, _options.FontSize);
        _label = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            ForeColor = ResolveTextColor(_options.TextColor),
            Font = _subtitleFont,
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true,
            UseMnemonic = false,
            Text = string.Empty
        };
        _lastEffectiveFontSize = _options.FontSize;

        _label.MouseDown += OnDragMouseDown;
        MouseDown += OnDragMouseDown;
        Controls.Add(_label);

        _minTimer.Tick += (_, _) => OnMinTimerTick();
        _maxTimer.Tick += (_, _) => OnMaxTimerTick();

        // 确保 HWND 在 UI 线程上创建；否则后台线程首次调用时 InvokeRequired 为 false，
        // 会把窗口句柄建在无消息泵的工作线程上，导致字幕框灰白无字。
        if (_uiContext is WindowsFormsSynchronizationContext)
            CreateHandle();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (_clickThrough)
                cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public bool ClickThrough => _clickThrough;
    public bool HasCustomPosition => _hasCustomPosition;

    private bool DispatchToUiThread(Action action)
    {
        if (IsDisposed)
            return true;

        if (InvokeRequired)
        {
            BeginInvoke(action);
            return true;
        }

        if (_uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            _uiContext.Post(_ =>
            {
                if (!IsDisposed)
                    action();
            }, null);
            return true;
        }

        return false;
    }

    public void ApplyOptions(SubtitleOptions.SubtitleDisplayOptions options)
    {
        if (DispatchToUiThread(() => ApplyOptions(options)))
            return;

        _options = options;
        Opacity = Math.Clamp(options.BackgroundOpacity, 0.2, 0.95);
        _label.ForeColor = ResolveTextColor(options.TextColor);
        ApplyEffectiveFontSize(_lastAnchorWidth, forceUpdate: true);
        SetClickThrough(options.ClickThrough);
    }

    public void SetClickThrough(bool enabled)
    {
        if (DispatchToUiThread(() => SetClickThrough(enabled)))
            return;

        _clickThrough = enabled;
        Cursor = enabled ? Cursors.Default : Cursors.SizeAll;
        if (IsHandleCreated)
        {
            int style = GetWindowLong(Handle, GWL_EXSTYLE);
            style = enabled ? (style | WS_EX_TRANSPARENT) : (style & ~WS_EX_TRANSPARENT);
            SetWindowLong(Handle, GWL_EXSTYLE, style);
        }
    }

    public void SetUserVisible(bool visible)
    {
        if (DispatchToUiThread(() => SetUserVisible(visible)))
            return;

        _userVisible = visible;
        if (!visible)
            Hide();
        else if (!string.IsNullOrEmpty(_label.Text))
            Show();
    }

    public void ResetCustomPosition(Rectangle videoScreenBounds)
    {
        if (DispatchToUiThread(() => ResetCustomPosition(videoScreenBounds)))
            return;

        _hasCustomPosition = false;
        UpdateAnchorBounds(videoScreenBounds);
    }

    public void ShowSubtitle(string chineseText) => ShowSubtitle(chineseText, immediate: false);

    public void ShowSubtitle(string chineseText, bool immediate)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(chineseText))
            return;

        if (DispatchToUiThread(() => ShowSubtitle(chineseText, immediate)))
            return;

        string normalized = ClampLines(
            chineseText.Trim(),
            _options.ShowBilingual ? Math.Max(_options.MaxLines, 3) : _options.MaxLines);
        if (string.IsNullOrEmpty(normalized))
            return;

        if (!immediate)
        {
            var now = DateTime.UtcNow;
            if (Visible && !string.IsNullOrEmpty(_label.Text))
            {
                double elapsedMs = (now - _shownAtUtc).TotalMilliseconds;
                if (elapsedMs < _options.MinDisplayMs)
                {
                    _pendingText = normalized;
                    int remainingMs = Math.Max(30, (int)Math.Ceiling(_options.MinDisplayMs - elapsedMs));
                    _minTimer.Stop();
                    _minTimer.Interval = remainingMs;
                    _minTimer.Start();
                    return;
                }
            }
        }

        DisplayImmediate(normalized);
    }

    public void ClearSubtitle()
    {
        if (DispatchToUiThread(ClearSubtitle))
            return;

        _minTimer.Stop();
        _maxTimer.Stop();
        _pendingText = null;
        _label.Text = string.Empty;
        if (Visible)
            Hide();
    }

    public void SetPaused(bool paused)
    {
        if (DispatchToUiThread(() => SetPaused(paused)))
            return;

        _paused = paused;
        if (paused)
        {
            _maxTimer.Stop();
        }
        else if (Visible && !string.IsNullOrEmpty(_label.Text))
        {
            _maxTimer.Interval = _options.MaxDisplayMs;
            _maxTimer.Start();
        }
    }

    public void UpdateAnchorBounds(Rectangle videoScreenBounds)
    {
        if (videoScreenBounds.Width < 120 || videoScreenBounds.Height < 80)
            return;

        if (DispatchToUiThread(() => UpdateAnchorBounds(videoScreenBounds)))
            return;

        _lastAnchorWidth = videoScreenBounds.Width;
        ApplyEffectiveFontSize(videoScreenBounds.Width);

        if (_hasCustomPosition)
            return;

        int effectiveLines = _options.ShowBilingual ? Math.Max(_options.MaxLines, 3) : _options.MaxLines;
        int width = Math.Clamp(videoScreenBounds.Width - 64, 240, 960);
        int lineHeight = Math.Max(20, (int)Math.Ceiling(_label.Font.GetHeight()) + 4);
        int height = Math.Clamp(lineHeight * effectiveLines + 14, 42, Math.Max(56, videoScreenBounds.Height / 3));
        int x = videoScreenBounds.X + (videoScreenBounds.Width - width) / 2;
        int y = videoScreenBounds.Bottom - height - Math.Max(10, videoScreenBounds.Height / 20);

        if (Bounds != new Rectangle(x, y, width, height))
            SetBounds(x, y, width, height);
    }

    public static int ComputeEffectiveFontSize(int baseFontSize, int videoWidth)
    {
        const float fullScaleWidth = 1100f;
        float scale = videoWidth >= fullScaleWidth
            ? 1.0f
            : Math.Clamp(videoWidth / fullScaleWidth, 0.65f, 1.0f);
        return Math.Clamp((int)Math.Round(baseFontSize * scale), 13, Math.Max(13, baseFontSize));
    }

    private void ApplyEffectiveFontSize(int videoWidth, bool forceUpdate = false)
    {
        int effectiveSize = ComputeEffectiveFontSize(_options.FontSize, videoWidth);
        if (!forceUpdate && effectiveSize == _lastEffectiveFontSize)
            return;

        // WinForms 发现字体等值时会继续使用原对象，保存其它设置时不能把它释放。
        var replacement = CreateFont(_options.FontFamily, effectiveSize);
        if (_subtitleFont.Equals(replacement))
        {
            replacement.Dispose();
            return;
        }

        var previous = _subtitleFont;
        _label.Font = replacement;
        _subtitleFont = replacement;
        _lastEffectiveFontSize = effectiveSize;
        previous.Dispose();
    }

    private void DisplayImmediate(string text)
    {
        _minTimer.Stop();
        _pendingText = null;
        _label.Text = text;
        _shownAtUtc = DateTime.UtcNow;

        if (_userVisible && !Visible)
            Show();
        else if (_userVisible && Visible)
            Refresh();

        _maxTimer.Stop();
        if (!_paused)
        {
            _maxTimer.Interval = _options.MaxDisplayMs;
            _maxTimer.Start();
        }
    }

    private void OnMinTimerTick()
    {
        _minTimer.Stop();
        var pending = _pendingText;
        _pendingText = null;
        if (!string.IsNullOrEmpty(pending))
            DisplayImmediate(pending);
    }

    private void OnMaxTimerTick()
    {
        _maxTimer.Stop();
        if (_paused)
            return;

        if (!string.IsNullOrEmpty(_pendingText))
        {
            OnMinTimerTick();
            return;
        }

        _label.Text = string.Empty;
        if (Visible)
            Hide();
    }

    private void OnDragMouseDown(object? sender, MouseEventArgs e)
    {
        if (_clickThrough || e.Button != MouseButtons.Left)
            return;

        _hasCustomPosition = true;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    private static Color ResolveTextColor(string? colorName) =>
        string.Equals(colorName, "Yellow", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(colorName, "LightYellow", StringComparison.OrdinalIgnoreCase)
            ? Color.FromArgb(255, 246, 150)
            : Color.White;

    private static Font CreateFont(string family, int size)
    {
        var clamped = Math.Clamp(size, 12, 48);
        try
        {
            return new Font(string.IsNullOrWhiteSpace(family) ? "Microsoft YaHei" : family, clamped, FontStyle.Bold, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Microsoft YaHei UI", clamped, FontStyle.Bold, GraphicsUnit.Pixel);
        }
    }

    private static string ClampLines(string text, int maxLines)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length <= maxLines)
            return string.Join(Environment.NewLine, lines);
        return string.Join(Environment.NewLine, lines.Take(maxLines));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _minTimer.Dispose();
            _maxTimer.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
            _subtitleFont.Dispose();
    }
}
