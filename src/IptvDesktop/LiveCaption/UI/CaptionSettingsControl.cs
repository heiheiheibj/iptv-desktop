using System.Windows.Forms;

namespace IptvDesktop.LiveCaption.UI;

/// <summary>Minimal caption settings: font size, display delay and optional original line.</summary>
public sealed class CaptionSettingsControl : UserControl
{
    private readonly NumericUpDown _fontSize = new() { Minimum = 14, Maximum = 48, Value = 24 };
    private readonly NumericUpDown _delayMs = new() { Minimum = -5000, Maximum = 10000, Increment = 100, Value = 0 };
    private readonly CheckBox _showOriginal = new() { Text = "同时显示原文" };

    public CaptionSettingsControl()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(16);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 3,
            AutoSize = true,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "字号", TextAlign = System.Drawing.ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(_fontSize, 1, 0);
        layout.Controls.Add(new Label { Text = "延迟(ms)", TextAlign = System.Drawing.ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 1);
        layout.Controls.Add(_delayMs, 1, 1);
        layout.Controls.Add(_showOriginal, 1, 2);
        Controls.Add(layout);
    }

    public int FontSizeValue => (int)_fontSize.Value;
    public int DelayMilliseconds => (int)_delayMs.Value;
    public bool ShowOriginal => _showOriginal.Checked;

    public void LoadSettings(int fontSize, int delayMilliseconds, bool showOriginal)
    {
        _fontSize.Value = Math.Clamp(fontSize, (int)_fontSize.Minimum, (int)_fontSize.Maximum);
        _delayMs.Value = Math.Clamp(delayMilliseconds, (int)_delayMs.Minimum, (int)_delayMs.Maximum);
        _showOriginal.Checked = showOriginal;
    }
}
