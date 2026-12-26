using IptvDesktop.Config;
using IptvDesktop.Services;
using IptvDesktop.Translation;
using IptvDesktop.UI;

namespace IptvDesktop.Subtitle;

/// <summary>
/// Modal dialog for configuring HTTP translation API, acceleration backend, streaming mode, and subtitle appearance.
/// </summary>
public sealed class SubtitleSettingsDialog : Form
{
    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _accelMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _streamingPreview = new() { Text = "边说边译（推荐独立显卡开启）" };
    private readonly Label _perfSummary = new() { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TextBox _endpoint = new();
    private readonly TextBox _apiKey = new() { UseSystemPasswordChar = true };
    private readonly ComboBox _protocol = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _model = new() { DropDownStyle = ComboBoxStyle.DropDown, MaxDropDownItems = 12 };
    private readonly Button _refresh = new() { Text = "刷新模型", AutoSize = true };
    private readonly Button _test = new() { Text = "测试翻译", AutoSize = true };
    private readonly Label _feedback = new() { AutoSize = true, UseMnemonic = false };
    private readonly CheckBox _streamOutput = new() { Text = "流式显示译文", AutoSize = true };
    private readonly HttpMessageHandler? _handler;
    private CancellationTokenSource? _request;
    private readonly CancellationTokenSource _lifetime = new();
    private static readonly (string Id, string Label)[] Protocols =
    [
        (TranslationProtocol.Chat, "OpenAI · Chat Completions（兼容接口）"),
        (TranslationProtocol.Responses, "OpenAI · Responses"),
        (TranslationProtocol.Claude, "Claude · Anthropic Messages"),
        (TranslationProtocol.Gemini, "Gemini · Google GenerateContent"),
        (TranslationProtocol.Ollama, "Ollama · 本地或远程服务")
    ];
    private string SelectedProtocol => Protocols[_protocol.SelectedIndex].Id;
    private readonly NumericUpDown _timeoutSec = new() { Minimum = 2, Maximum = 60, Value = 10 };
    private readonly NumericUpDown _threads = new() { Minimum = 1, Maximum = Math.Max(1, Environment.ProcessorCount), Value = 1 };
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

    private readonly SubtitleOptions _workingOptions;

    public bool ShowSubtitleWindow => _showSubtitle.Checked;
    public bool ResetPositionRequested { get; private set; }

    public SubtitleSettingsDialog(SubtitleOptions options, bool isWindowVisible = true)
        : this(options, isWindowVisible, null) { }

    internal SubtitleSettingsDialog(SubtitleOptions options, bool isWindowVisible, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        _handler = handler;
        _workingOptions = CloneOptions(options);
        _workingOptions.Normalize();
        options = _workingOptions;
        SuspendLayout();

        Text = "实时中文字幕与翻译设置";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(634, 486);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Padding = new Padding(14, 14, 14, 0);
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(16, 6) };
        var service = AddPage(tabs, "翻译服务");
        var speech = AddPage(tabs, "语音识别");
        var display = AddPage(tabs, "字幕与画面");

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

        _accelMode.Items.AddRange(new object[]
        {
            "自动（优先 GPU / 无独显降级 CPU）",
            "GPU 加速 (Vulkan)",
            "仅 CPU 降级模式"
        });
        SetAccelModeSelection(options.Speech.AccelerationMode);

        _streamingPreview.Checked = options.Speech.StreamingPreview;

        _perfSummary.Text = string.IsNullOrWhiteSpace(options.Speech.LastBenchmarkSummary)
            ? "尚未运行性能检查"
            : options.Speech.LastBenchmarkSummary;
        var perfBtn = new Button { Text = "性能检查", AutoSize = true };
        perfBtn.Click += async (_, _) => await RunInlineBenchmarkAsync(perfBtn);

        _textColor.Items.AddRange(new object[] { "白色 (White)", "浅黄色 (Yellow)" });
        _hwDecode.Items.AddRange(new object[]
        {
            "自动（LibVLC 自选）",
            "D3D11 硬件解码",
            "DXVA2 硬件解码",
            "关闭硬解（强制软解）"
        });
        SetHwDecodeSelection(options.Video.HardwareDecoding);
        _deinterlace.Items.AddRange(new object[] { "自动", "开启反交错", "关闭反交错" });
        SetDeinterlaceSelection(options.Video.Deinterlace);

        _protocol.Items.AddRange(Protocols.Select(p => (object)p.Label).ToArray());
        _protocol.SelectedIndex = Array.FindIndex(Protocols, p => p.Id == options.Translation.Protocol);
        _endpoint.PlaceholderText = TranslationProtocol.DefaultEndpoint(SelectedProtocol);
        _apiKey.PlaceholderText = "无需密钥时可留空";
        _endpoint.Text = options.Translation.Endpoint;
        _apiKey.Text = options.Translation.ApiKey;
        _model.Text = options.Translation.Model;
        ApplyOllamaDefaultsIfNeeded();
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

        _streamOutput.Checked = options.Translation.StreamOutput;
        _protocol.SelectedIndexChanged += (_, _) => ChangeProtocol();
        _endpoint.TextChanged += (_, _) => ResetModels();
        _apiKey.TextChanged += (_, _) => ResetModels();
        _refresh.Click += async (_, _) => await RunServiceActionAsync(listModels: true);
        _test.Click += async (_, _) => await RunServiceActionAsync(listModels: false);
        _model.DropDown += (_, _) => _model.DropDownWidth = Math.Max(_model.Width, _model.Items.Cast<string>()
            .Select(m => TextRenderer.MeasureText(m, _model.Font).Width + SystemInformation.VerticalScrollBarWidth + 12)
            .DefaultIfEmpty(0).Max());
        SetFeedback("填写服务地址和密钥后，点击「刷新模型」选择模型，也可手动输入。");
        AddRow(service, "翻译协议", _protocol);
        AddRow(service, "服务地址 (URL)", _endpoint);
        AddRow(service, "API Key", _apiKey);
        _model.AccessibleName = "翻译模型";
        AddRow(service, "翻译模型", WithButton(_model, _refresh));
        AddRow(service, "", WithButton(_feedback, _test));
        AddRow(service, "请求超时（秒）", _timeoutSec);
        AddRow(service, "翻译温度（0–1）", _temperature);
        AddRow(service, "最大输出 Token", _maxTokens);
        AddRow(service, "", _streamOutput);

        AddRow(speech, "识别语言", _language);
        AddRow(speech, "识别加速模式", _accelMode);
        AddRow(speech, "Whisper 线程数", _threads);
        AddRow(speech, "", _streamingPreview);
        AddRow(speech, "刷新间隔（毫秒）", _streamIntervalMs);
        AddRow(speech, "性能方案", WithButton(_perfSummary, perfBtn));

        AddRow(display, "字幕字号 (px)", _fontSize);
        AddRow(display, "字幕颜色", _textColor);
        AddRow(display, "录像 SRT 停留 (ms)", _srtHoldMs);
        AddRow(display, "音画微调（毫秒）", _audioOffsetMs);
        AddRow(display, "画面硬件解码", _hwDecode);
        AddRow(display, "画面反交错", _deinterlace);
        AddRow(display, "", _clickThrough);
        AddRow(display, "", _showSubtitle);
        var reset = new Button { Text = "重置位置到底部居中", AutoSize = true };
        reset.Click += (_, _) =>
        {
            ResetPositionRequested = true;
            reset.Text = "保存后将重置到底部居中";
        };
        AddRow(display, "", reset);

        var buttonBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true, WrapContents = false, Padding = new Padding(0, 9, 0, 9)
        };
        var ok = new Button { Text = "保存", AutoSize = true, MinimumSize = new Size(88, 32) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(88, 32) };
        ok.Click += async (_, _) =>
        {
            if (!ok.Enabled)
                return;
            if (!string.IsNullOrWhiteSpace(_endpoint.Text) && !ValidateAddress())
            {
                tabs.SelectedIndex = 0;
                _endpoint.Focus();
                return;
            }

            ok.Enabled = cancel.Enabled = false;
            try
            {
                if (!await EnsureOllamaReadyForSaveAsync().ConfigureAwait(true))
                    return;
                DialogResult = DialogResult.OK;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                // 对话框关闭时取消后台探测或下载，避免 async Click 将取消异常抛到 WinForms 全局异常处理器。
            }
            finally
            {
                if (!IsDisposed && DialogResult != DialogResult.OK)
                    ok.Enabled = cancel.Enabled = true;
            }
        };
        buttonBar.Controls.Add(ok);
        buttonBar.Controls.Add(cancel);
        Controls.Add(tabs);
        Controls.Add(buttonBar);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(true);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(Owner ?? this).WorkingArea;
        var available = new Size(Math.Max(1, area.Width - 16), Math.Max(1, area.Height - 16));
        MinimumSize = new Size(Math.Min(available.Width, LogicalToDeviceUnits(480)),
            Math.Min(available.Height, LogicalToDeviceUnits(310)));
        Size = new Size(Math.Min(Width, available.Width), Math.Min(Height, available.Height));
        Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width),
            Math.Clamp(Top, area.Top, area.Bottom - Height));
    }

    private static TableLayoutPanel AddPage(TabControl tabs, string title)
    {
        var page = new TabPage(title) { AutoScroll = true, UseVisualStyleBackColor = true };
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Padding = new Padding(14, 12, 14, 12), BackColor = Color.Transparent
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.Controls.Add(table);
        tabs.TabPages.Add(page);
        return table;
    }

    private static TableLayoutPanel WithButton(Control field, Button button)
    {
        var row = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        field.Margin = Padding.Empty;
        button.Margin = new Padding(8, 0, 0, 0);
        row.Controls.Add(field, 0, 0);
        row.Controls.Add(button, 1, 0);
        return row;
    }

    private static void AddRow(TableLayoutPanel panel, string label, Control field)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var caption = new Label
        {
            Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 5, 14, 5)
        };
        if (field is CheckBox) field.AutoSize = true;
        field.Dock = DockStyle.None;
        field.Anchor = field is Button ? AnchorStyles.Left : AnchorStyles.Left | AnchorStyles.Right;
        field.Margin = new Padding(0, 6, 0, 6);
        if (label.Length > 0) field.AccessibleName = label;
        panel.Controls.Add(caption, 0, row);
        panel.Controls.Add(field, 1, row);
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
        options.Translation = ReadTranslation();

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
            var report = await PerformanceCheckService.RunAsync(_workingOptions, progress, _lifetime.Token);
            if (IsDisposed)
                return;

            var detail = PerformanceCheckService.BuildReadableReport(report)
                + Environment.NewLine + "是否采纳该推荐方案？（点击确定保存弹窗时生效）";
            if (MessageBox.Show(this, detail, "字幕性能检查结果", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                PerformanceCheckService.ApplyRecommendation(_workingOptions, report);
                SetAccelModeSelection(_workingOptions.Speech.AccelerationMode);
                _streamingPreview.Checked = _workingOptions.Speech.StreamingPreview;
                _streamOutput.Checked = _workingOptions.Translation.StreamOutput;
                _perfSummary.Text = _workingOptions.Speech.LastBenchmarkSummary;
            }
            else
            {
                _perfSummary.Text = PerformanceCheckService.BuildCompactSummary(report);
            }
        }
        catch (Exception ex)
        {
            if (IsDisposed || _lifetime.IsCancellationRequested) return;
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

    private SubtitleOptions.TranslationOptions ReadTranslation() => new()
    {
        Protocol = SelectedProtocol,
        Endpoint = _endpoint.Text.Trim(),
        ApiKey = _apiKey.Text.Trim(),
        Model = _model.Text.Trim(),
        TargetLanguage = _workingOptions.Translation.TargetLanguage,
        TimeoutSeconds = (int)_timeoutSec.Value,
        Temperature = (double)_temperature.Value,
        MaxTokens = (int)_maxTokens.Value,
        StreamOutput = _streamOutput.Checked
    };

    private void ChangeProtocol()
    {
        var previous = _endpoint.PlaceholderText;
        var next = TranslationProtocol.DefaultEndpoint(SelectedProtocol);
        _endpoint.PlaceholderText = next;
        var address = _endpoint.Text.Trim().TrimEnd('/');
        if (address.Length == 0 || address.Equals(previous, StringComparison.OrdinalIgnoreCase) ||
            (Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
             uri.Authority == new Uri(previous).Authority && uri.AbsolutePath.TrimEnd('/') is
                 "" or "/v1" or "/v1beta" or "/v1/chat/completions" or "/v1/responses" or "/v1/messages" or "/api/tags"))
        {
            if (new Uri(previous).Authority != new Uri(next).Authority)
            {
                _apiKey.Clear();
                _model.Text = "";
            }
            _endpoint.Text = next;
        }
        ApplyOllamaDefaultsIfNeeded();
        ResetModels();
    }

    private void ApplyOllamaDefaultsIfNeeded()
    {
        if (SelectedProtocol != TranslationProtocol.Ollama)
            return;

        var defaultEndpoint = TranslationProtocol.DefaultEndpoint(TranslationProtocol.Ollama);
        var endpoint = _endpoint.Text.Trim().TrimEnd('/');
        if (endpoint.Length == 0 || endpoint.Equals(defaultEndpoint, StringComparison.OrdinalIgnoreCase))
            _endpoint.Text = defaultEndpoint;
        if (string.IsNullOrWhiteSpace(_model.Text))
            _model.Text = TranslationProtocol.DefaultOllamaModel;
    }

    private void SetFeedback(string text, bool error = false)
    {
        _feedback.ForeColor = error ? Color.Firebrick : SystemColors.GrayText;
        _feedback.Text = text;
    }

    private void ResetModels()
    {
        _request?.Cancel();
        _request = null;
        _refresh.Enabled = _test.Enabled = true;
        var current = _model.Text;
        _model.Items.Clear();
        _model.Text = current;
        SetFeedback("点击「刷新模型」获取列表，也可手动输入模型名。");
    }

    private bool ValidateAddress()
    {
        try { _ = new TranslationApi(ReadTranslation()); return true; }
        catch (ArgumentException ex) { SetFeedback(ex.Message, true); return false; }
    }

    private async Task<bool> EnsureOllamaReadyForSaveAsync()
    {
        var options = ReadTranslation();
        if (!TranslationProtocol.IsLocalOllama(options))
            return true;

        SetFeedback("正在检查本地 Ollama…");
        var status = await OllamaLauncher.GetTagsStatusAsync(options.Endpoint, _handler, _lifetime.Token)
            .ConfigureAwait(true);
        if (!status.IsRunning)
        {
            var runChoice = GuidePromptDialog.Show(
                this,
                "Ollama 尚未运行",
                "保存前发现本地 Ollama 没有运行",
                "点「运行 Ollama」后，程序会先检查是否已安装。若没有安装，会下载官方安装程序，安装完成后继续启动服务。",
                new[]
                {
                    new GuidePromptAction("run", "运行 Ollama", IsPrimary: true),
                    new GuidePromptAction("save", "先保存设置"),
                    new GuidePromptAction("cancel", "取消")
                },
                cancelId: "cancel");

            if (runChoice != "run")
                return runChoice == "save";

            if (!OllamaLauncher.IsInstalled)
            {
                var installChoice = GuidePromptDialog.Show(
                    this,
                    "需要安装 Ollama",
                    "本机还没有安装 Ollama",
                    "实时中文字幕需要本地 Ollama 运行翻译模型。程序将从 Ollama 官方地址下载并启动安装程序，安装过程中请按提示操作。",
                    new[]
                    {
                        new GuidePromptAction("install", "下载并安装 Ollama", IsPrimary: true),
                        new GuidePromptAction("open", "只打开下载页面"),
                        new GuidePromptAction("save", "先保存设置")
                    },
                    cancelId: "save");

                if (installChoice == "open")
                {
                    OllamaLauncher.OpenDownloadPage();
                    SetFeedback("已打开 Ollama 下载页面，安装完成后再点保存或运行字幕。", true);
                    return true;
                }
                if (installChoice != "install")
                    return true;

                var progress = new Progress<string>(message => SetFeedback(message));
                if (!await OllamaLauncher.DownloadAndInstallAsync(progress, _lifetime.Token).ConfigureAwait(true))
                {
                    MessageBox.Show(this,
                        "Ollama 安装没有完成。请确认安装程序已退出且没有被安全软件拦截，然后再试一次。",
                        "Ollama 安装失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    SetFeedback("Ollama 尚未安装完成，已保留当前设置。", true);
                    return true;
                }
            }

            var startProgress = new Progress<string>(message => SetFeedback(message));
            if (!await OllamaLauncher.TryStartAndWaitAsync(options.Endpoint, startProgress, _lifetime.Token)
                .ConfigureAwait(true))
            {
                MessageBox.Show(this,
                    "Ollama 已安装，但服务还没有启动成功。请从开始菜单启动 Ollama 后再试。",
                    "Ollama 未就绪", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetFeedback("Ollama 未启动，已保留当前设置。", true);
                return true;
            }

            status = await OllamaLauncher.GetTagsStatusAsync(options.Endpoint, _handler, _lifetime.Token)
                .ConfigureAwait(true);
        }

        if (!status.IsRunning || OllamaLauncher.HasConfiguredModel(status.Models, options.Model))
        {
            if (status.IsRunning)
                SetFeedback("Ollama 已运行，模型检查通过。", false);
            return true;
        }

        var modelChoice = GuidePromptDialog.Show(
            this,
            "需要下载翻译模型",
            $"Ollama 已运行，但没有找到模型 {options.Model}",
            $"程序可以直接执行 `ollama pull {options.Model}` 下载模型。首次下载可能需要几分钟，完成后就能开始实时中文字幕。",
            new[]
            {
                new GuidePromptAction("pull", $"下载 {options.Model}", IsPrimary: true),
                new GuidePromptAction("save", "先保存设置")
            },
            cancelId: "save");
        if (modelChoice != "pull")
            return true;

        var pullProgress = new Progress<string>(message => SetFeedback(message));
        if (!await OllamaLauncher.PullModelAsync(options.Model, pullProgress, _lifetime.Token).ConfigureAwait(true))
        {
            MessageBox.Show(this,
                $"模型 {options.Model} 下载没有完成。请检查网络或磁盘空间，然后重新点击保存。",
                "模型下载失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetFeedback("模型尚未下载完成，已保留当前设置。", true);
            return true;
        }

        SetFeedback($"模型 {options.Model} 已下载完成。", false);
        return true;
    }

    private async Task RunServiceActionAsync(bool listModels)
    {
        if (_request != null || !ValidateAddress()) return;
        var options = ReadTranslation();
        if (!listModels && options.Model.Length == 0)
        {
            SetFeedback("请先选择或输入翻译模型。", true);
            _model.Focus();
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _request = cts;
        _refresh.Enabled = _test.Enabled = false;
        SetFeedback(listModels ? "正在获取模型列表…" : "正在测试翻译…");
        try
        {
            if (listModels)
            {
                var names = await TranslationModelCatalog.FetchAsync(options, cts.Token, _handler);
                if (cts.IsCancellationRequested || IsDisposed) return;
                var current = _model.Text;
                _model.BeginUpdate();
                try
                {
                    _model.Items.Clear();
                    _model.Items.AddRange(names);
                    _model.Text = current;
                }
                finally { _model.EndUpdate(); }

                if (names.Length == 0)
                    SetFeedback("没有可用模型，请检查权限或手动输入模型名。", true);
                else
                {
                    SetFeedback($"已获取 {names.Length} 个模型，可下拉选择或手动输入。");
                    if (Visible && _model.Visible && ContainsFocus)
                    {
                        _model.Focus();
                        _model.DroppedDown = true;
                    }
                }
            }
            else
            {
                using var translator = new HttpTranslator(options, _handler);
                var result = await translator.TranslateAsync("Good evening.", cts.Token);
                if (cts.IsCancellationRequested || IsDisposed) return;
                SetFeedback(result.Length > 0 ? $"测试成功 · {result[..Math.Min(result.Length, 48)]}"
                    : translator.LastErrorMessage ?? "模型未返回译文。", result.Length == 0);
            }
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || IsDisposed) return;
            SetFeedback(ex switch
            {
                InvalidDataException => ex.Message,
                OperationCanceledException => "请求超时，请检查网络或调高请求超时。",
                HttpRequestException => "无法连接服务，请检查网络和服务地址。",
                _ => "无法读取响应，请检查协议、服务地址和 API Key。"
            }, true);
        }
        finally
        {
            if (_request == cts && !IsDisposed && !cts.IsCancellationRequested)
            {
                _request = null;
                _refresh.Enabled = _test.Enabled = true;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
