using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace IptvDesktop.LiveCaption.UI;

/// <summary>Transparent, click-through, top-most subtitle window attached to the video rectangle.</summary>
public sealed class SubtitleOverlay : Form
{
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private readonly Label _label;

    public SubtitleOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Lime;
        TransparencyKey = Color.Lime;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;

        _label = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(20, 20, 20),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 24f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(12, 4, 12, 4),
        };
        Controls.Add(_label);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public void SetFontSize(int size)
    {
        _label.Font = new Font("Microsoft YaHei UI", Math.Clamp(size, 14, 48), FontStyle.Bold);
    }

    public void SetCaption(string? chinese, string? original = null)
    {
        _label.Text = string.IsNullOrEmpty(original) ? chinese ?? "" : $"{original}\n{chinese}";
        // 空字幕时连黑色底板一起隐藏，否则视频上会一直挂一条无字的黑条。
        _label.Visible = _label.Text.Length > 0;
    }

    /// <summary>Places the overlay at the bottom of the given screen rectangle (physical pixels).</summary>
    public void UpdateBounds(Rectangle videoScreenBounds, int height = 96)
    {
        int h = Math.Min(height, Math.Max(48, videoScreenBounds.Height / 3));
        int y = videoScreenBounds.Bottom - h - Math.Max(8, videoScreenBounds.Height / 20);
        SetBounds(videoScreenBounds.X + 12, y, Math.Max(100, videoScreenBounds.Width - 24), h);
    }
}
