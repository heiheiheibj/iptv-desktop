using IptvDesktop.Config;
using IptvDesktop.Services;

namespace IptvDesktop.Subtitle;

/// <summary>
/// Modal dialog for configuring HTTP translation API, acceleration backend, streaming mode, and subtitle appearance.
/// </summary>
public sealed class SubtitleSettingsDialog : Form
{
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _accelMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _streamingPreview = new() { Text = "流式边说边译（方案2，推荐独显开启）" };
    private readonly Label _perfSummary = new() { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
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
    private readonly ComboBox _hwDecode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _deinterlace = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _temperature = new()
    {
        Minimum = 0m, Maximum = 1m, DecimalPlaces = 2, Increment = 0.05m, Value = 0.2m
    };
    private readonly NumericUpDown _maxTokens = new() { Minimum = 32, Maximum = 1024, Increment = 16, Value = 160 };
    private readonly NumericUpDown _streamIntervalMs = new() { Minimum = 600, Maximum = 3000, Increment = 100, Value = 1000 };
    private readonly NumericUpDown _srtHoldMs = new() { Minimum = 1000, Maximum = 15000, Increment = 500, Value = 4000 };

    private SubtitleOptions _workingOptions;

    public bool ShowSubtitleWindow => _showSubtitle.Checked;
    public bool ResetPositionRequested { get; private set; }

    public SubtitleSettingsDialog(SubtitleOptions options, bool isWindowVisible = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();
        _workingOptions = CloneOptions(options);

        Text = "实时中文字幕与翻译设置";
        Width = 540;
        Height = 680;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 21,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _language.Dock = DockStyle.Fill;
        _language.Items.AddRange(new object[]
        {
            "英文 (en · base.en)",
            "日语 (ja · small)",
            "韩语 (ko · small)",
            "粤语 (yue · 社区微调)"
        });
        _language.SelectedIndex = SubtitleOptions.NormalizeLanguage(options.Speech.Language) switch
        {
            "ja" => 1,
            "ko" => 2,
            "yue" => 3,
            _ => 0
        };

        _accelMode.Dock = DockStyle.Fill;
        _accelMode.Items.AddRange(new object[]
        {
            "自动（优先 GPU / 无独显降级 CPU）",
            "GPU 加速 (Vulkan)",
            "仅 CPU 降级模式"
        });
        SetAccelModeSelection(options.Speech.AccelerationMode);

        _streamingPreview.Dock = DockStyle.Fill;
        _streamingPreview.Checked = options.Speech.StreamingPreview;

        var perfRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0)
        };
        perfRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        perfRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        _perfSummary.Text = string.IsNullOrWhiteSpace(options.Speech.LastBenchmarkSummary)
            ? "尚未运行性能检查"
            : options.Speech.LastBenchmarkSummary;
        var perfBtn = new Button { Text = "性能检查", Dock = DockStyle.Fill, Height = 26 };
        perfBtn.Click += async (_, _) => await RunInlineBenchmarkAsync(perfBtn);
        perfRow.Controls.Add(_perfSummary, 0, 0);
        perfRow.Controls.Add(perfBtn, 1, 0);

        _endpoint.Dock = DockStyle.Fill;
        _apiKey.Dock = DockStyle.Fill;
        _model.Dock = DockStyle.Fill;
        _textColor.Items.AddRange(new object[] { "白色 (White)", "浅黄色 (Yellow)" });
        _hwDecode.Dock = DockStyle.Fill;
        _hwDecode.Items.AddRange(new object[]
        {
            "自动（LibVLC 自选）",
            "D3D11 硬件解码",
            "DXVA2 硬件解码",
            "关闭硬解（强制软解）"
        });
        SetHwDecodeSelection(options.Video.HardwareDecoding);
        _deinterlace.Dock = DockStyle.Fill;
        _deinterlace.Items.AddRange(new object[] { "自动", "开启反交错", "关闭反交错" });
        SetDeinterlaceSelection(options.Video.Deinterlace);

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
        _temperature.Value = Math.Clamp((decimal)options.Translation.Temperature, 0m, 1m);
        _maxTokens.Value = Math.Clamp(options.Translation.MaxTokens, 32, 1024);
        _streamIntervalMs.Value = Math.Clamp(options.Speech.StreamingIntervalMs, 600, 3000);
        _srtHoldMs.Value = Math.Clamp(options.Subtitle.SrtHoldMs, 1000, 15000);

        AddRow(layout, 0, "识别语言", _language);
        AddRow(layout, 1, "识别加速模式", _accelMode);
        layout.Controls.Add(_streamingPreview, 1, 2);
        AddRow(layout, 3, "流式刷新间隔 (ms)", _streamIntervalMs);
        AddRow(layout, 4, "性能方案状态", perfRow);
        AddRow(layout, 5, "翻译 Endpoint", _endpoint);
        AddRow(layout, 6, "API Key", _apiKey);
        AddRow(layout, 7, "模型名称 (Model)", _model);
        AddRow(layout, 8, "超时时间 (秒)", _timeoutSec);
        AddRow(layout, 9, "翻译温度 (0~1)", _temperature);
        AddRow(layout, 10, "最大输出 Token", _maxTokens);
        AddRow(layout, 11, "Whisper 线程数", _threads);
        AddRow(layout, 12, "音画微调 (ms)", _audioOffsetMs);
        AddRow(layout, 13, "字幕字号 (px)", _fontSize);
        AddRow(layout, 14, "字幕颜色", _textColor);
        AddRow(layout, 15, "画面硬件解码", _hwDecode);
        AddRow(layout, 16, "画面反交错", _deinterlace);
        AddRow(layout, 17, "录像 SRT 停留 (ms)", _srtHoldMs);

        _clickThrough.Dock = DockStyle.Fill;
        _showSubtitle.Dock = DockStyle.Fill;
        layout.Controls.Add(_clickThrough, 1, 18);
        layout.Controls.Add(_showSubtitle, 1, 19);

        var resetPosBtn = new Button { Text = "重置位置到底部居中", AutoSize = true };
        resetPosBtn.Click += (_, _) => ResetPositionRequested = true;
        layout.Controls.Add(resetPosBtn, 1, 20);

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
            3 => "yue",
            _ => "en"
        };
        options.Speech.AccelerationMode = _accelMode.SelectedIndex switch
        {
            1 => "vulkan",
            2 => "cpu",
            _ => "auto"
        };
        options.Speech.StreamingPreview = _streamingPreview.Checked;
        options.Speech.MinSpeechMs = _workingOptions.Speech.MinSpeechMs;
        options.Speech.SilenceSplitMs = _workingOptions.Speech.SilenceSplitMs;
        options.Speech.MaxChunkMs = _workingOptions.Speech.MaxChunkMs;
        options.Speech.OverlapMs = _workingOptions.Speech.OverlapMs;
        options.Speech.StreamingIntervalMs = (int)_streamIntervalMs.Value;
        options.Speech.PerformanceProfile = _workingOptions.Speech.PerformanceProfile;
        options.Speech.LastBenchmarkSummary = _workingOptions.Speech.LastBenchmarkSummary;
        options.Translation.StreamOutput = _workingOptions.Translation.StreamOutput;

        options.Video.HardwareDecoding = _hwDecode.SelectedIndex switch
        {
            1 => "d3d11va",
            2 => "dxva2",
            3 => "none",
            _ => "auto"
        };
        options.Video.Deinterlace = _deinterlace.SelectedIndex switch
        {
            1 => "on",
            2 => "off",
            _ => "auto"
        };

        options.Translation.Endpoint = _endpoint.Text.Trim();
        options.Translation.ApiKey = _apiKey.Text.Trim();
        options.Translation.Model = _model.Text.Trim();
        options.Translation.TimeoutSeconds = (int)_timeoutSec.Value;
        options.Translation.Temperature = (double)_temperature.Value;
        options.Translation.MaxTokens = (int)_maxTokens.Value;
        options.Speech.WhisperThreads = (int)_threads.Value;
        options.Audio.AudioSyncOffsetMs = (int)_audioOffsetMs.Value;
        options.Subtitle.FontSize = (int)_fontSize.Value;
        options.Subtitle.TextColor = _textColor.SelectedIndex == 1 ? "Yellow" : "White";
        options.Subtitle.ClickThrough = _clickThrough.Checked;
        options.Subtitle.SrtHoldMs = (int)_srtHoldMs.Value;
        options.Normalize();
    }

    private void SetAccelModeSelection(string? mode)
    {
        _accelMode.SelectedIndex = SubtitleOptions.NormalizeAccelerationMode(mode) switch
        {
            "vulkan" => 1,
            "cpu" => 2,
            _ => 0
        };
    }

    private void SetHwDecodeSelection(string? mode)
    {
        _hwDecode.SelectedIndex = SubtitleOptions.NormalizeHardwareDecoding(mode) switch
        {
            "d3d11va" => 1,
            "dxva2" => 2,
            "none" => 3,
            _ => 0
        };
    }

    private void SetDeinterlaceSelection(string? mode)
    {
        _deinterlace.SelectedIndex = SubtitleOptions.NormalizeDeinterlace(mode) switch
        {
            "on" => 1,
            "off" => 2,
            _ => 0
        };
    }

    private async Task RunInlineBenchmarkAsync(Button trigger)
    {
        trigger.Enabled = false;
        _perfSummary.Text = "正在探测 GPU / CPU…";
        ApplyTo(_workingOptions);
        try
        {
            var progress = new Progress<string>(msg =>
            {
                if (!IsDisposed)
                    _perfSummary.Text = msg;
            });
            var report = await PerformanceCheckService.RunAsync(_workingOptions, progress);
            if (IsDisposed)
                return;

            var detail = PerformanceCheckService.BuildReadableReport(report)
                + Environment.NewLine + "是否采纳该推荐方案？（点击确定保存弹窗时生效）";
            if (MessageBox.Show(this, detail, "字幕性能检查结果", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                PerformanceCheckService.ApplyRecommendation(_workingOptions, report);
                SetAccelModeSelection(_workingOptions.Speech.AccelerationMode);
                _streamingPreview.Checked = _workingOptions.Speech.StreamingPreview;
                _perfSummary.Text = _workingOptions.Speech.LastBenchmarkSummary;
            }
            else
            {
                _perfSummary.Text = PerformanceCheckService.BuildCompactSummary(report);
            }
        }
        catch (Exception ex)
        {
            _perfSummary.Text = $"检查失败：{ex.Message}";
            MessageBox.Show(this, $"性能检查失败：\n{ex.Message}", "性能检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!IsDisposed)
                trigger.Enabled = true;
        }
    }

    private static SubtitleOptions CloneOptions(SubtitleOptions src)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(src);
        return System.Text.Json.JsonSerializer.Deserialize<SubtitleOptions>(json) ?? new SubtitleOptions();
    }

    private static void AddRow(TableLayoutPanel panel, int row, string label, Control control)
    {
        panel.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
        panel.Controls.Add(control, 1, row);
    }
}
