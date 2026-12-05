using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace IptvDesktop.UI;

/// <summary>
/// 录像期间悬浮在播放器画面左上角的常驻提示胶囊（正在录像 + 计时），
/// 以 Owned Window + 鼠标穿透挂载在主窗体之上，在普通与全屏模式下均不会被 VLC 原生视频句柄遮挡。
/// </summary>
public sealed class RecordingBadgeForm : Form
{
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private string _text = "正在录像 00:00";

    public RecordingBadgeForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(24, 24, 27);
        Opacity = 0.88;
        Size = new Size(148, 28);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public void UpdateStatus(TimeSpan elapsed, Rectangle videoScreenBounds, IWin32Window owner) =>
        UpdateStatus(elapsed, 0, videoScreenBounds, owner, timedLimit: null);

    public void UpdateStatus(
        TimeSpan elapsed,
        long fileBytes,
        Rectangle videoScreenBounds,
        IWin32Window owner,
        TimeSpan? timedLimit = null)
    {
        if (IsDisposed)
            return;

        if (videoScreenBounds.Width < 120 || videoScreenBounds.Height < 60)
        {
            HideBadge();
            return;
        }

        var timePart = timedLimit is { } lim
            ? $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}/{(int)lim.TotalMinutes:00}:{lim.Seconds:00}"
            : $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        _text = fileBytes > 0
            ? $"正在录像 {timePart} · {IptvDesktop.Services.RecordingService.FormatBytes(fileBytes)}"
            : $"正在录像 {timePart}";
        var width = Math.Max(142, TextRenderer.MeasureText(_text, Theme.Font(8.5f, FontStyle.Bold)).Width + 32);
        var target = new Rectangle(videoScreenBounds.X + 14, videoScreenBounds.Y + 14, width, 28);
        if (Bounds != target)
            Bounds = target;

        if (!Visible)
            Show(owner);
        Invalidate();
    }

    public void HideBadge()
    {
        if (!IsDisposed && Visible)
            Hide();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        using var border = new Pen(Color.FromArgb(220, 239, 68, 68), 1.5f);
        g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        using var dotBrush = new SolidBrush(Color.FromArgb(239, 68, 68));
        g.FillEllipse(dotBrush, 10, (Height - 9) / 2f, 9, 9);

        var textRect = new Rectangle(24, 0, Math.Max(0, Width - 28), Height);
        TextRenderer.DrawText(
            g,
            _text,
            Theme.Font(8.5f, FontStyle.Bold),
            textRect,
            Color.White,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
}
