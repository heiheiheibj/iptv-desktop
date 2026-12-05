using IptvDesktop.Config;

namespace IptvDesktop.Subtitle;

/// <summary>
/// Lightweight modal dialog for configuring HTTP translation API and Simplified Chinese subtitle display options.
/// </summary>
public sealed class SubtitleSettingsDialog : Form
{
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _endpoint = new();
    private readonly TextBox _apiKey = new() { UseSystemPasswordChar = true };
    private readonly TextBox _model = new();
    private readonly NumericUpDown _timeoutSec = new() { Minimum = 2, Maximum = 60, Value = 10 };
    private readonly NumericUpDown _threads = new() { Minimum = 1, Maximum = Math.Max(1, Environment.ProcessorCount), Value = 4 };
    private readonly NumericUpDown _fontSize = new() { Minimum = 14, Maximum = 48, Value = 24 };
    private readonly ComboBox _textColor = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _clickThrough = new() { Text = "鼠标点击穿透（取消勾选后可拖动字幕位置）" };
    private readonly CheckBox _showSubtitle = new() { Text = "显示字幕窗口" };
    private readonly NumericUpDown _audioOffsetMs = new() { Minimum = -5000, Maximum = 5000, Increment = 50, Value = 0 };

    public bool ShowSubtitleWindow => _showSubtitle.Checked;
    public bool ResetPositionRequested { get; private set; }

    public SubtitleSettingsDialog(SubtitleOptions options, bool isWindowVisible = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();

        Text = "实时中文字幕与翻译设置";
        Width = 510;
        Height = 465;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 12,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _language.Dock = DockStyle.Fill;
        _language.Items.AddRange(new object[]
        {
            "英文 (en · base.en)",
            "日语 (ja · small)",
            "韩语 (ko · small)"
        });
        _language.SelectedIndex = SubtitleOptions.NormalizeLanguage(options.Speech.Language) switch
        {
            "ja" => 1,
            "ko" => 2,
            _ => 0
        };

        _endpoint.Dock = DockStyle.Fill;
        _apiKey.Dock = DockStyle.Fill;
        _model.Dock = DockStyle.Fill;
        _textColor.Items.AddRange(new object[] { "白色 (White)", "浅黄色 (Yellow)" });

        _endpoint.Text = options.Translation.Endpoint;
        _apiKey.Text = options.Translation.ApiKey;
        _model.Text = options.Translation.Model;
        _timeoutSec.Value = Math.Clamp(options.Translation.TimeoutSeconds, 2, 60);
        _threads.Value = Math.Clamp(options.Speech.WhisperThreads, 1, Math.Max(1, Environment.ProcessorCount));
        _fontSize.Value = Math.Clamp(options.Subtitle.FontSize, 14, 48);
        _textColor.SelectedIndex = string.Equals(options.Subtitle.TextColor, "Yellow", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _clickThrough.Checked = options.Subtitle.ClickThrough;
        _showSubtitle.Checked = isWindowVisible;
        _audioOffsetMs.Value = Math.Clamp(options.Audio.AudioSyncOffsetMs, -5000, 5000);

        AddRow(layout, 0, "识别语言", _language);
        AddRow(layout, 1, "翻译 Endpoint", _endpoint);
        AddRow(layout, 2, "API Key", _apiKey);
        AddRow(layout, 3, "模型名称 (Model)", _model);
        AddRow(layout, 4, "超时时间 (秒)", _timeoutSec);
        AddRow(layout, 5, "Whisper 线程数", _threads);
        AddRow(layout, 6, "音画微调 (ms)", _audioOffsetMs);
        AddRow(layout, 7, "字幕字号 (px)", _fontSize);
        AddRow(layout, 8, "字幕颜色", _textColor);

        _clickThrough.Dock = DockStyle.Fill;
        _showSubtitle.Dock = DockStyle.Fill;
        layout.Controls.Add(_clickThrough, 1, 9);
        layout.Controls.Add(_showSubtitle, 1, 10);

        var resetPosBtn = new Button { Text = "重置位置到底部居中", AutoSize = true };
        resetPosBtn.Click += (_, _) => ResetPositionRequested = true;
        layout.Controls.Add(resetPosBtn, 1, 11);

        var buttonBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 44,
            Padding = new Padding(12, 6, 12, 6)
        };
        var ok = new Button { Text = "保存", DialogResult = DialogResult.OK, Width = 86, Height = 30 };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Width = 86, Height = 30 };
        buttonBar.Controls.Add(ok);
        buttonBar.Controls.Add(cancel);

        Controls.Add(layout);
        Controls.Add(buttonBar);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public void ApplyTo(SubtitleOptions options)
    {
        options.Speech.Language = _language.SelectedIndex switch
        {
            1 => "ja",
            2 => "ko",
            _ => "en"
        };
        options.Translation.Endpoint = _endpoint.Text.Trim();
        options.Translation.ApiKey = _apiKey.Text.Trim();
        options.Translation.Model = _model.Text.Trim();
        options.Translation.TimeoutSeconds = (int)_timeoutSec.Value;
        options.Speech.WhisperThreads = (int)_threads.Value;
        options.Audio.AudioSyncOffsetMs = (int)_audioOffsetMs.Value;
        options.Subtitle.FontSize = (int)_fontSize.Value;
        options.Subtitle.TextColor = _textColor.SelectedIndex == 1 ? "Yellow" : "White";
        options.Subtitle.ClickThrough = _clickThrough.Checked;
        options.Normalize();
    }

    private static void AddRow(TableLayoutPanel panel, int row, string label, Control control)
    {
        panel.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
        panel.Controls.Add(control, 1, row);
    }
}
