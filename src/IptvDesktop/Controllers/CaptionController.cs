using IptvDesktop.Audio;
using IptvDesktop.Config;
using IptvDesktop.Controls;
using IptvDesktop.Services;
using IptvDesktop.Subtitle;
using IptvDesktop.UI;

namespace IptvDesktop.Controllers;

/// <summary>
/// 托管实时字幕/翻译开关、语种切换（en/ja/ko）、设置弹窗与字幕浮窗边界同步。
/// </summary>
public sealed class CaptionController : IDisposable
{
    private readonly Control _owner;
    private readonly PlayerPanel _playerPanel;
    private readonly Action<string, AppStatusSeverity, bool> _setStatus;
    private readonly System.Windows.Forms.Timer _anchorTimer = new() { Interval = 150 };
    private readonly ContextMenuStrip _menu = new();
    private readonly List<SubtitleHistoryEntry> _history = new();
    private readonly object _historyGate = new();

    private SubtitleOptions _options = SubtitleOptionsStore.Load();
    private SubtitleCoordinator? _coordinator;
    private bool _toggling;
    private bool _perfChecking;
    private bool _windowVisible = true;
    private bool _videoRebuildPending;
    private bool _resumeCaptionAfterRebuild;
    private bool _disposed;

    public SubtitleOptions Options => _options;
    public bool HasSubtitleAssets => SubtitleOptions.HasSubtitleAssets(_options);
    public bool CanRunPerformanceCheck => !_perfChecking && HasSubtitleAssets;
    public bool IsFeatureAvailable => SubtitleOptions.IsSubtitleFeatureAvailable(_options);
    public event Action<string>? SubtitleCommitted;
    /// <summary>设置已保存，主界面据此同步录像 SRT 停留时长等跨模块设置。</summary>
    public event Action<SubtitleOptions>? OptionsSaved;

    public CaptionController(
        Control owner,
        PlayerPanel playerPanel,
        Action<string, AppStatusSeverity, bool> setStatus)
    {
        _owner = owner;
        _playerPanel = playerPanel;
        _setStatus = setStatus;

        _anchorTimer.Tick += (_, _) =>
        {
            if (_coordinator is not { IsEnabled: true } coord)
                return;
            try
            {
                coord.UpdateVideoBounds(_playerPanel.GetVideoScreenBounds());
            }
            catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException)
            {
                // 定位异常不能每 150 ms 重入一次全局错误对话框。保留当前字幕位置，视频继续播放。
                _anchorTimer.Stop();
                AppLog.Error("[Caption] 字幕窗口自动定位已暂停", ex);
                _setStatus("字幕位置更新失败，已暂停自动定位。重新开启字幕可重试。", AppStatusSeverity.Warning, false);
            }
        };
    }

    public void OnPaused(bool paused) => _coordinator?.OnPaused(paused);
    public void OnStopped() => _coordinator?.OnStopped();
    public void OnChannelSwitching() => _coordinator?.OnChannelSwitching();

    public void OnAudioFallback()
    {
        if (_coordinator is not { IsEnabled: true })
            return;
        _coordinator.Disable();
        _anchorTimer.Stop();
        _playerPanel.SetCaptionActive(false);
    }

    /// <summary>硬解切换重建 LibVLC 后，重新绑定新的音频回调以恢复正在运行的字幕。</summary>
    public void OnPlayerPipelineRebuilt(PlayerService? player)
    {
        if (_toggling)
            return;

        bool pending = _videoRebuildPending;
        bool resume = pending ? _resumeCaptionAfterRebuild : _coordinator is { IsEnabled: true };
        _videoRebuildPending = false;
        _resumeCaptionAfterRebuild = false;

        if (!resume)
        {
            // 字幕当前关闭：丢弃仍绑定旧音频回调的协调器，下次开启时才会用新回调重建。
            var stale = _coordinator;
            _coordinator = null;
            stale?.Disable();
            stale?.Dispose();
            return;
        }

        if (_disposed || player is not { IsReady: true } ||
            player.AudioOutput is not { IsAttached: true } audioOutput)
            return;

        try
        {
            var old = _coordinator;
            _coordinator = null;
            old?.Disable();
            old?.Dispose();
            _coordinator = CreateCoordinator(audioOutput);
            _ = _coordinator.EnableAsync();
            _anchorTimer.Start();
            _playerPanel.SetCaptionActive(true, _options.Speech.Language);
            _setStatus("视频解码设置已切换，实时字幕已重新绑定", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Caption] 重建字幕管线失败：{ex.Message}");
            _setStatus($"视频解码已切换，但字幕重新绑定失败：{ex.Message}", AppStatusSeverity.Warning, false);
        }
    }

    /// <summary>新视频管线构建失败：旧实例仍在，恢复设置页提前停掉的字幕并清除待处理标志。</summary>
    private void RestoreCaptionAfterFailedVideoRebuild()
    {
        bool resume = _videoRebuildPending && _resumeCaptionAfterRebuild;
        _videoRebuildPending = false;
        _resumeCaptionAfterRebuild = false;
        if (resume && _coordinator is not null && !_coordinator.IsEnabled)
        {
            _ = _coordinator.EnableAsync();
            _anchorTimer.Start();
            _playerPanel.SetCaptionActive(true, _options.Speech.Language);
        }
        _setStatus("画面解码切换失败，已保留原播放器设置" + (resume ? "并恢复字幕" : ""),
            AppStatusSeverity.Warning, false);
    }

    private SubtitleCoordinator CreateCoordinator(VlcAudioOutput audioOutput)
    {
        var coordinator = new SubtitleCoordinator(_options, audioOutput);
        coordinator.SubtitleCommitted += text => SubtitleCommitted?.Invoke(text);
        coordinator.SubtitleFinalizedPair += (source, chinese) => RecordHistory(source, chinese);
        coordinator.StatusMessage += msg =>
        {
            if (!_owner.IsDisposed)
                _owner.BeginInvoke(() => _setStatus(msg, AppStatusSeverity.Warning, false));
        };
        return coordinator;
    }

    public async Task ToggleAsync(PlayerService? player)
    {
        if (_toggling)
            return;

        if (_coordinator is { IsEnabled: true } active)
        {
            active.Disable();
            _anchorTimer.Stop();
            _playerPanel.SetCaptionActive(false);
            if (player is { IsReady: true })
                _ = player.SetAudioCaptureRequiredAsync(false);
            _setStatus("实时字幕已关闭（已恢复原生低抖动音频输出）", AppStatusSeverity.Normal, false);
            return;
        }

        if (player is null || !player.IsReady || !HasSubtitleAssets)
        {
            _setStatus("实时字幕不可用：音频回调未就绪（可能已回退原生音频输出）", AppStatusSeverity.Warning, false);
            return;
        }

        _toggling = true;
        try
        {
            if (!await EnsureTranslationServiceReadyAsync().ConfigureAwait(true))
                return;

            if (player.AudioOutput is not { IsAttached: true })
            {
                _setStatus("正在启用实时字幕音频采样通路…", AppStatusSeverity.Normal, false);
                var attached = await player.SetAudioCaptureRequiredAsync(true).ConfigureAwait(true);
                if (!attached || player.AudioOutput is not { IsAttached: true })
                {
                    _setStatus("实时字幕不可用：音频回调未就绪（可能已回退原生音频输出）", AppStatusSeverity.Warning, false);
                    return;
                }
            }
            var audioOutput = player.AudioOutput!;

            if (!SubtitleOptions.HasModelForLanguage(_options, _options.Speech.Language) &&
                SubtitleOptions.HasModelForLanguage(_options, "en"))
            {
                _options.Speech.Language = "en";
                SubtitleOptionsStore.Save(_options);
            }

            var langName = SubtitleOptions.GetLanguageDisplayName(_options.Speech.Language);
            _setStatus($"正在加载 Whisper {langName}识别模型…", AppStatusSeverity.Normal, false);

            _coordinator ??= CreateCoordinator(audioOutput);

            _coordinator.SubtitleWindow.SetUserVisible(_windowVisible);
            _coordinator.SubtitleWindow.UpdateAnchorBounds(_playerPanel.GetVideoScreenBounds());
            await _coordinator.EnableAsync();
            if (player.IsPaused)
                _coordinator.OnPaused(true);

            _anchorTimer.Start();
            _playerPanel.SetCaptionActive(true, _options.Speech.Language);
            var eta = _options.Speech.StreamingPreview &&
                      SubtitleOptions.NormalizeAccelerationMode(_options.Speech.AccelerationMode) != "cpu"
                ? "约 2 秒"
                : "约 5 秒";
            _playerPanel.ShowOsd($"实时字幕已开启（{langName}），{eta}后开始显示中文字幕…", 4800);
            _setStatus($"实时中文字幕已开启（{langName} · {eta}后开始显示 · 右键「字幕」可选日语/韩语/粤语）", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Error("开启实时字幕失败", ex);
            _coordinator?.Disable();
            _anchorTimer.Stop();
            _playerPanel.SetCaptionActive(false);
            _setStatus($"实时字幕启动失败：{ex.Message}", AppStatusSeverity.Warning, false);
            MessageBox.Show(_owner, $"实时字幕启动失败：\n{ex.Message}", "实时字幕", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _toggling = false;
        }
    }

    private async Task<bool> EnsureTranslationServiceReadyAsync()
    {
        var endpoint = _options.Translation.Endpoint;
        var model = _options.Translation.Model;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
        {
            MessageBox.Show(
                _owner,
                "尚未配置翻译服务 Endpoint 或模型名称，无法输出中文字幕。\n请点击顶部「翻译设置」完成配置。",
                "未配置翻译服务",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _setStatus("未配置翻译服务，已取消开启实时字幕", AppStatusSeverity.Warning, false);
            return false;
        }

        if (!TranslationProtocol.IsLocalOllama(_options.Translation))
            return true;

        _setStatus("正在检测本地 Ollama 翻译服务…", AppStatusSeverity.Normal, false);
        var tags = await OllamaLauncher.GetTagsStatusAsync(endpoint).ConfigureAwait(true);

        if (!tags.IsRunning)
        {
            if (!OllamaLauncher.IsInstalled)
            {
                var action = GuidePromptDialog.Show(
                    _owner,
                    "未安装 Ollama 翻译服务",
                    "本机尚未安装 Ollama，无法翻译输出中文字幕",
                    "实时字幕需要 Ollama 进行本地中文翻译（不会影响无字幕纯净看电视）。\n\n" +
                    "• 点击「下载并安装 Ollama」后，程序会继续启动服务并检查翻译模型\n" +
                    "• 对底部「字幕」按钮点右键，可选择翻译日语、韩语、英文或粤语",
                    new[]
                    {
                        new GuidePromptAction("install", "下载并安装 Ollama", IsPrimary: true),
                        new GuidePromptAction("download", "只打开下载页面"),
                        new GuidePromptAction("settings", "打开字幕与翻译设置"),
                        new GuidePromptAction("cancel", "暂不开字幕")
                    },
                    cancelId: "cancel");

                if (action == "install")
                {
                    var progress = new Progress<string>(msg =>
                    {
                        if (!_owner.IsDisposed)
                            _setStatus(msg, AppStatusSeverity.Normal, false);
                    });
                    if (!await OllamaLauncher.DownloadAndInstallAsync(progress).ConfigureAwait(true))
                    {
                        MessageBox.Show(_owner,
                            "Ollama 安装没有完成。请确认安装程序已退出且没有被安全软件拦截，然后再试。",
                            "Ollama 安装失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _setStatus("Ollama 尚未安装完成，已取消开启实时字幕", AppStatusSeverity.Warning, false);
                        return false;
                    }
                    if (!await OllamaLauncher.TryStartAndWaitAsync(endpoint, progress).ConfigureAwait(true))
                    {
                        MessageBox.Show(_owner,
                            "Ollama 已安装，但服务还没有启动成功。请从开始菜单启动 Ollama 后再试。",
                            "Ollama 未就绪", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _setStatus("Ollama 未启动，已取消开启实时字幕", AppStatusSeverity.Warning, false);
                        return false;
                    }
                    tags = await OllamaLauncher.GetTagsStatusAsync(endpoint).ConfigureAwait(true);
                }
                else if (action == "download")
                {
                    OllamaLauncher.OpenDownloadPage();
                    _setStatus("已打开 Ollama 下载页面（装好后即可开启字幕，右键「字幕」可选日语/韩语）", AppStatusSeverity.Warning, false);
                    return false;
                }
                else if (action == "settings")
                {
                    ShowSettingsDialog(null);
                    return false;
                }
                else
                {
                    _setStatus("未安装 Ollama，已取消开启实时字幕", AppStatusSeverity.Warning, false);
                    return false;
                }
            }

            if (!tags.IsRunning)
            {
                var startChoice = GuidePromptDialog.Show(
                    _owner,
                    "Ollama 未启动",
                    $"检测到本地翻译服务 Ollama（{endpoint}）当前未运行",
                    "点击「自动启动 Ollama」即可继续开启实时字幕；开启后对底部「字幕」按钮点右键可选择翻译日语、韩语、英文或粤语。",
                    new[]
                    {
                        new GuidePromptAction("start", "自动启动 Ollama", IsPrimary: true),
                        new GuidePromptAction("settings", "打开字幕设置"),
                        new GuidePromptAction("cancel", "取消")
                    },
                    cancelId: "cancel");

                if (startChoice == "settings")
                {
                    ShowSettingsDialog(null);
                    return false;
                }
                if (startChoice != "start")
                {
                    _setStatus("已取消开启字幕：Ollama 翻译服务未启动", AppStatusSeverity.Warning, false);
                    return false;
                }

                var progress = new Progress<string>(msg =>
                {
                    if (!_owner.IsDisposed)
                        _setStatus(msg, AppStatusSeverity.Normal, false);
                });
                _setStatus("正在启动本地 Ollama 服务，请稍候…", AppStatusSeverity.Normal, false);
                if (!await OllamaLauncher.TryStartAndWaitAsync(endpoint, progress).ConfigureAwait(true))
                {
                    MessageBox.Show(
                        _owner,
                        "未能检测到 Ollama 服务启动就绪，已取消开启实时字幕。\n请确认已安装 Ollama 或手动启动后再试。",
                        "Ollama 未就绪",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    _setStatus("Ollama 未启动，已取消开启实时字幕", AppStatusSeverity.Warning, false);
                    return false;
                }

                tags = await OllamaLauncher.GetTagsStatusAsync(endpoint).ConfigureAwait(true);
            }
        }

        if (tags.IsRunning && !OllamaLauncher.HasConfiguredModel(tags.Models, model))
        {
            var actions = new List<GuidePromptAction>
            {
                new("pull", $"一键下载模型 ({model})", IsPrimary: true)
            };
            if (tags.Models.Count > 0)
                actions.Add(new("use-existing", $"改用已装模型 ({tags.Models[0]})"));
            actions.Add(new("settings", "打开翻译设置"));
            actions.Add(new("cancel", "取消"));

            var existingDesc = tags.Models.Count > 0
                ? $"当前 Ollama 已安装模型：{string.Join("、", tags.Models.Take(4))}"
                : "当前 Ollama 尚未下载任何本地模型。";

            var modelChoice = GuidePromptDialog.Show(
                _owner,
                "缺少翻译模型",
                $"Ollama 已运行，但未找到配置的翻译模型「{model}」",
                $"{existingDesc}\n\n你可以点击下方按钮由程序直接执行 `ollama pull {model}` 下载默认翻译模型，或直接选用已安装模型。",
                actions,
                cancelId: "cancel");

            if (modelChoice == "pull")
            {
                var progress = new Progress<string>(msg =>
                {
                    if (!_owner.IsDisposed)
                        _setStatus(msg, AppStatusSeverity.Normal, false);
                });
                if (await OllamaLauncher.PullModelAsync(model, progress).ConfigureAwait(true))
                {
                    tags = await OllamaLauncher.GetTagsStatusAsync(endpoint).ConfigureAwait(true);
                    if (tags.IsRunning && OllamaLauncher.HasConfiguredModel(tags.Models, model))
                    {
                        _setStatus($"模型 {model} 已下载完成，正在开启实时字幕…", AppStatusSeverity.Normal, false);
                        return true;
                    }
                }

                // 找不到命令行或下载被中断时仍保留原来的终端兜底方式。
                if (OllamaLauncher.LaunchModelPullInTerminal(model))
                    _setStatus($"已启动终端拉取模型：ollama pull {model}（下载完成后再点字幕）", AppStatusSeverity.Warning, false);
                else
                    _setStatus($"模型 {model} 下载失败，请检查 Ollama 和网络后再试", AppStatusSeverity.Warning, false);
                return false;
            }
            if (modelChoice == "use-existing" && tags.Models.Count > 0)
            {
                _options.Translation.Model = tags.Models[0];
                SubtitleOptionsStore.Save(_options);
                _setStatus($"已切换翻译模型为：{tags.Models[0]}", AppStatusSeverity.Normal, false);
                return true;
            }
            if (modelChoice == "settings")
            {
                ShowSettingsDialog(null);
            }
            else
            {
                _setStatus($"缺少 Ollama 模型 {model}，已取消开启字幕", AppStatusSeverity.Warning, false);
            }
            return false;
        }

        return true;
    }

    public void ShowContextMenu(PlayerService? player, Point position)
    {
        _menu.Items.Clear();
        var current = SubtitleOptions.NormalizeLanguage(_options.Speech.Language);

        void AddLangItem(string code, string label)
        {
            var hasModel = SubtitleOptions.HasModelForLanguage(_options, code);
            var text = hasModel ? label : $"{label}（未放置模型）";
            var item = new ToolStripMenuItem(text) { Checked = current == code };
            item.Click += (_, _) => _ = SwitchLanguageAsync(code);
            _menu.Items.Add(item);
        }

        AddLangItem("en", "识别语言：英文 (en · base.en)");
        AddLangItem("ja", "识别语言：日语 (ja · small)");
        AddLangItem("ko", "识别语言：韩语 (ko · small)");
        AddLangItem("yue", "识别语言：粤语 (yue · 社区微调)");
        _menu.Items.Add(new ToolStripSeparator());

        var streamingItem = new ToolStripMenuItem("流式预览字幕（草稿先出 · 句末精校）")
        {
            Checked = _options.Speech.StreamingPreview
        };
        streamingItem.Click += (_, _) => ToggleStreamingPreview(player);
        _menu.Items.Add(streamingItem);

        var bilingualItem = new ToolStripMenuItem("显示双语对照（原文 + 中文）")
        {
            Checked = _options.Subtitle.ShowBilingual
        };
        bilingualItem.Click += (_, _) =>
        {
            _options.Subtitle.ShowBilingual = !_options.Subtitle.ShowBilingual;
            SubtitleOptionsStore.Save(_options);
            _coordinator?.ApplyDisplayOptions();
            var enabled = _options.Subtitle.ShowBilingual;
            _playerPanel.ShowOsd(enabled ? "已开启双语对照字幕" : "已切换为纯中文字幕", 2200);
            _setStatus(enabled ? "字幕显示模式：原文 + 中文双语对照" : "字幕显示模式：仅简体中文", AppStatusSeverity.Normal, false);
        };
        _menu.Items.Add(bilingualItem);

        _menu.Items.Add($"字幕字号放大（当前 {_options.Subtitle.FontSize}px）", null, (_, _) => AdjustSubtitleFontSize(player, +2));
        _menu.Items.Add("字幕字号缩小 (-2px)", null, (_, _) => AdjustSubtitleFontSize(player, -2));
        _menu.Items.Add("查看最近字幕记录…", null, (_, _) => ShowHistoryDialog());
        _menu.Items.Add(new ToolStripSeparator());

        AddVideoMenuItems(player);

        _menu.Items.Add("性能检查（探测独显并推荐方案）…", null, (_, _) => _ = RunPerformanceCheckAsync(player));
        _menu.Items.Add("字幕与翻译设置…", null, (_, _) => ShowSettingsDialog(player));

        _menu.Show(position);
    }

    /// <summary>控制栏「画面」按钮入口：纯净版/无字幕模型也能切换硬解与反交错。</summary>
    public void ShowVideoContextMenu(PlayerService? player, Point position)
    {
        if (_disposed)
            return;
        _menu.Items.Clear();
        AddVideoMenuItems(player);
        _menu.Show(position);
    }

    private void AddVideoMenuItems(PlayerService? player)
    {
        var hwMenu = new ToolStripMenuItem("画面硬件解码");
        var currentHw = SubtitleOptions.NormalizeHardwareDecoding(_options.Video.HardwareDecoding);
        void AddHwItem(string code, string label)
        {
            var item = new ToolStripMenuItem(label) { Checked = currentHw == code };
            item.Click += (_, _) => _ = SetVideoOptionsAsync(player, hw: code);
            hwMenu.DropDownItems.Add(item);
        }
        AddHwItem("auto", "自动（LibVLC 自选）");
        AddHwItem("d3d11va", "D3D11 硬件解码");
        AddHwItem("dxva2", "DXVA2 硬件解码");
        AddHwItem("none", "关闭硬解（强制软解）");
        _menu.Items.Add(hwMenu);

        var deintMenu = new ToolStripMenuItem("画面反交错");
        var currentDeint = SubtitleOptions.NormalizeDeinterlace(_options.Video.Deinterlace);
        void AddDeintItem(string code, string label)
        {
            var item = new ToolStripMenuItem(label) { Checked = currentDeint == code };
            item.Click += (_, _) => _ = SetVideoOptionsAsync(player, deint: code);
            deintMenu.DropDownItems.Add(item);
        }
        AddDeintItem("auto", "自动");
        AddDeintItem("on", "开启反交错");
        AddDeintItem("off", "关闭反交错");
        _menu.Items.Add(deintMenu);

        var resMenu = new ToolStripMenuItem("多码率画质上限");
        var currentRes = SubtitleOptions.NormalizeMaxAdaptiveResolution(_options.Video.MaxAdaptiveResolution);
        void AddResItem(string code, string label)
        {
            var item = new ToolStripMenuItem(label) { Checked = currentRes == code };
            item.Click += (_, _) => _ = SetVideoOptionsAsync(player, maxRes: code);
            resMenu.DropDownItems.Add(item);
        }
        AddResItem("auto", "自动（不限分辨率）");
        AddResItem("1080", "最高 1080p");
        AddResItem("720", "最高 720p（省流防卡推荐）");
        AddResItem("480", "最高 480p（弱网流畅优先）");
        _menu.Items.Add(resMenu);
    }

    private void ToggleStreamingPreview(PlayerService? player)
    {
        if (_disposed)
            return;

        _options.Speech.StreamingPreview = !_options.Speech.StreamingPreview;
        SubtitleOptionsStore.Save(_options);
        player?.UpdateSubtitleOptions(_options);
        if (_coordinator is { IsEnabled: true })
        {
            _coordinator.Disable();
            _ = _coordinator.EnableAsync();
        }

        bool on = _options.Speech.StreamingPreview;
        _playerPanel.ShowOsd(on ? "已开启流式预览字幕" : "已关闭流式预览字幕", 2200);
        _setStatus(on
            ? "流式预览已开启：说话中显示草稿，句末自动精校覆盖"
            : "流式预览已关闭：按完整句显示字幕",
            AppStatusSeverity.Normal, false);
    }

    private async Task SetVideoOptionsAsync(PlayerService? player, string? hw = null, string? deint = null, string? maxRes = null)
    {
        if (_disposed)
            return;

        var oldHw = _options.Video.HardwareDecoding;
        var oldDeint = _options.Video.Deinterlace;
        var oldMaxRes = _options.Video.MaxAdaptiveResolution;
        if (hw is not null)
            _options.Video.HardwareDecoding = SubtitleOptions.NormalizeHardwareDecoding(hw);
        if (deint is not null)
            _options.Video.Deinterlace = SubtitleOptions.NormalizeDeinterlace(deint);
        if (maxRes is not null)
            _options.Video.MaxAdaptiveResolution = SubtitleOptions.NormalizeMaxAdaptiveResolution(maxRes);
        SubtitleOptionsStore.Save(_options);
        OptionsSaved?.Invoke(_options);

        if (player is not null && !await player.ApplyVideoOptionsAsync(_options).ConfigureAwait(true))
        {
            // 新管线构建失败时播放器保持原设置；配置也要回滚，避免显示与实况不符。
            _options.Video.HardwareDecoding = oldHw;
            _options.Video.Deinterlace = oldDeint;
            _options.Video.MaxAdaptiveResolution = oldMaxRes;
            SubtitleOptionsStore.Save(_options);
            OptionsSaved?.Invoke(_options);
            const string fail = "画面解码切换失败，已还原原设置（播放不受影响）";
            _playerPanel.ShowOsd(fail, 3600);
            _setStatus(fail, AppStatusSeverity.Warning, false);
            return;
        }

        var msg = hw is not null
            ? $"画面硬件解码：{_options.Video.HardwareDecoding}（已保存）"
            : deint is not null
                ? $"画面反交错：{_options.Video.Deinterlace}（已保存）"
                : $"多码率画质上限：{(string.Equals(_options.Video.MaxAdaptiveResolution, "auto", StringComparison.OrdinalIgnoreCase) ? "不限" : _options.Video.MaxAdaptiveResolution + "p")}（已保存）";
        _playerPanel.ShowOsd(msg, 2600);
        _setStatus(msg, AppStatusSeverity.Normal, false);
    }

    private void RecordHistory(string sourceText, string chineseText)
    {
        if (string.IsNullOrWhiteSpace(chineseText))
            return;

        lock (_historyGate)
        {
            _history.Add(new SubtitleHistoryEntry(DateTimeOffset.UtcNow, sourceText.Trim(), chineseText.Trim()));
            if (_history.Count > 200)
                _history.RemoveAt(0);
        }
    }

    public void ShowHistoryDialog()
    {
        List<SubtitleHistoryEntry> snapshot;
        lock (_historyGate)
            snapshot = new List<SubtitleHistoryEntry>(_history);

        using var dlg = new SubtitleHistoryDialog(snapshot, () =>
        {
            lock (_historyGate)
                _history.Clear();
        });
        dlg.ShowDialog(_owner);
    }

    private void AdjustSubtitleFontSize(PlayerService? player, int delta)
    {
        _options.Subtitle.FontSize = Math.Clamp(_options.Subtitle.FontSize + delta, 14, 48);
        SubtitleOptionsStore.Save(_options);
        player?.UpdateSubtitleOptions(_options);
        _coordinator?.ApplyDisplayOptions();
        _playerPanel.ShowOsd($"字幕字号：{_options.Subtitle.FontSize}px", 1800);
    }

    /// <summary>
    /// 首次启动时若曾因未装 Ollama 而禁用字幕，后续启动静默重检：一旦发现本机已安装 Ollama，自动恢复底部「字幕」按钮，无需用户额外配置。
    /// </summary>
    public async Task RefreshNewlyReadyOllamaOnStartupAsync(
        PlayerService? player,
        Action<bool> onCaptionVisibilityChanged)
    {
        if (_disposed || _perfChecking || IsFeatureAvailable || !HasSubtitleAssets)
            return;

        var endpoint = _options.Translation.Endpoint;
        if (!TranslationProtocol.IsLocalOllama(_options.Translation) || !OllamaLauncher.IsInstalled)
            return;

        _options.Speech.Enabled = true;
        SubtitleOptionsStore.Save(_options);
        player?.UpdateSubtitleOptions(_options);
        onCaptionVisibilityChanged(true);

        var tags = await OllamaLauncher.GetTagsStatusAsync(endpoint).ConfigureAwait(true);
        if (_disposed)
            return;

        if (tags.IsRunning && OllamaLauncher.HasConfiguredModel(tags.Models, _options.Translation.Model))
        {
            _setStatus("检测到本机 Ollama 与翻译模型已就绪，已自动开启底部「字幕」功能（右键可选日语/韩语）", AppStatusSeverity.Playing, false);
        }
        else
        {
            _setStatus("检测到本机已安装 Ollama，点击底部「字幕」按钮即可继续启用（右键可选日语/韩语）", AppStatusSeverity.Normal, false);
        }
    }

    public async Task RunFirstLaunchSetupAsync(
        PlayerService? player,
        Control? triggerControl,
        Action<bool> onCaptionVisibilityChanged)
    {
        if (_perfChecking || _disposed || !HasSubtitleAssets)
            return;

        _perfChecking = true;
        if (triggerControl is not null && !triggerControl.IsDisposed)
            triggerControl.Enabled = false;
        _setStatus("首次启动：正在检测本机显卡 (GPU/CPU) 与翻译环境…", AppStatusSeverity.Normal, false);

        try
        {
            var progress = new Progress<string>(msg =>
            {
                if (!_owner.IsDisposed)
                    _setStatus($"首次环境检测：{msg}", AppStatusSeverity.Normal, false);
            });

            var report = await PerformanceCheckService.RunAsync(_options, progress);
            if (_owner.IsDisposed)
                return;

            // 若本机既不支持 GPU 且 CPU 推理也失败，自动禁用字幕功能，确保纯净观看绝不崩溃。
            if (!report.GpuSupported && report.CpuMs is null)
            {
                _options.Speech.Enabled = false;
                SubtitleOptionsStore.Save(_options);
                onCaptionVisibilityChanged(false);
                _setStatus("本机暂不支持语音识别，已自动进入无字幕稳定播放模式", AppStatusSeverity.Warning, false);
                MessageBox.Show(
                    _owner,
                    "首次启动检测完成：\n当前系统暂不支持 Whisper 语音识别（可能缺少运行库或指令集），" +
                    "已自动关闭实时字幕功能。\n\n纯直播观看不受任何影响，请放心使用。",
                    "首次启动 · 无字幕稳定模式",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            PerformanceCheckService.ApplyRecommendation(_options, report);

            bool isLocalOllama = TranslationProtocol.IsLocalOllama(_options.Translation);
            bool translationReady = report.TranslationMs is not null ||
                                    (!string.IsNullOrWhiteSpace(_options.Translation.Endpoint) &&
                                     !string.IsNullOrWhiteSpace(_options.Translation.Model) &&
                                     !isLocalOllama);

            if (translationReady)
            {
                _options.Speech.Enabled = true;
                SubtitleOptionsStore.Save(_options);
                player?.UpdateSubtitleOptions(_options);
                onCaptionVisibilityChanged(true);
                _setStatus($"首次自检完成：{report.RecommendedTitle}（已自动保存）", AppStatusSeverity.Playing, false);
                MessageBox.Show(
                    _owner,
                    "首次启动字幕环境检测已完成并自动保存：\n\n" +
                    PerformanceCheckService.BuildReadableReport(report) +
                    "\n播放视频时点击底部「字幕」即可开启（对「字幕」按钮点右键可选择翻译日语、韩语、英文或粤语）；不点则完全按纯直播运行。",
                    "首次启动 · 字幕方案已就绪",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            if (isLocalOllama && !OllamaLauncher.IsInstalled)
            {
                var action = GuidePromptDialog.Show(
                    _owner,
                    "首次启动 · 需安装 Ollama 才能启用字幕",
                    $"硬件方案已选定：{report.RecommendedTitle}",
                    $"• 识别耗时：GPU={(report.GpuSupported ? $"{report.GpuSteadyMs}ms" : "不可用")} · CPU={report.CpuMs}ms\n" +
                    $"• 翻译服务：未检测到本机安装 Ollama（{_options.Translation.Endpoint}）\n\n" +
                    "想开启实时翻译字幕，请先安装 Ollama；装好后重新打开软件即会自动显示「字幕」按钮，无需再手工配置。\n" +
                    "（开启字幕后，对底部「字幕」按钮点右键可选择翻译日语、韩语、英文或粤语。）",
                    new[]
                    {
                        new GuidePromptAction("download", "打开 Ollama 下载页面", IsPrimary: true),
                        new GuidePromptAction("lite", "暂用无字幕纯净播放")
                    },
                    cancelId: "lite");

                if (action == "download")
                {
                    OllamaLauncher.OpenDownloadPage();
                    _setStatus("已打开 Ollama 下载页面，当前以无字幕纯净模式播放（装好后重开软件或点「性能检查」即可）", AppStatusSeverity.Normal, false);
                }
                else
                {
                    _setStatus("已启用无字幕纯净播放模式（装好 Ollama 后可自动恢复字幕按钮）", AppStatusSeverity.Normal, false);
                }

                _options.Speech.Enabled = false;
                SubtitleOptionsStore.Save(_options);
                player?.UpdateSubtitleOptions(_options);
                onCaptionVisibilityChanged(false);
                return;
            }

            // 识别硬件可用，但翻译服务未配置或本地 Ollama 未启动：询问走字幕还是纯无字幕模式。
            var ask = MessageBox.Show(
                _owner,
                $"首次启动环境检测完成：\n" +
                $"• 硬件识别方案已选定：{report.RecommendedTitle}\n" +
                $"  （GPU={(report.GpuSupported ? $"{report.GpuSteadyMs}ms" : "不可用")} · CPU={report.CpuMs}ms）\n" +
                $"• 翻译服务：{report.TranslationNote ?? "本地 Ollama 未启动"}\n\n" +
                (isLocalOllama
                    ? "是否现在尝试启动本地 Ollama 以启用实时中文字幕？\n（开启后对底部「字幕」按钮点右键可选择翻译日语、韩语或粤语；选「否」将进入无字幕纯净看电视模式）"
                    : "当前未配置远程翻译接口，是否暂时关闭字幕以纯直播模式运行？"),
                "首次启动 · 选择是否启用字幕",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);

            if (isLocalOllama && ask == DialogResult.Yes)
            {
                _setStatus("正在尝试启动本地 Ollama 服务…", AppStatusSeverity.Normal, false);
                var started = await OllamaLauncher.TryStartAndWaitAsync(_options.Translation.Endpoint);
                if (started)
                {
                    _options.Speech.Enabled = true;
                    SubtitleOptionsStore.Save(_options);
                    player?.UpdateSubtitleOptions(_options);
                    onCaptionVisibilityChanged(true);
                    _setStatus($"Ollama 已启动，字幕方案就绪：{report.RecommendedTitle}", AppStatusSeverity.Playing, false);
                    return;
                }

                MessageBox.Show(
                    _owner,
                    "未能启动 Ollama（可能尚未安装或模型未就绪）。\n已自动为您切换为无字幕纯净播放模式，保证流畅看直播不崩溃。\n\n后续装好并启动 Ollama 后，点顶部「其它」中的「性能检查」即可恢复字幕功能。",
                    "已降级为无字幕模式",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            _options.Speech.Enabled = false;
            SubtitleOptionsStore.Save(_options);
            player?.UpdateSubtitleOptions(_options);
            onCaptionVisibilityChanged(false);
            _setStatus("已启用无字幕纯净播放模式（随时可点「性能检查」开启字幕）", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Startup] 首次字幕环境检测异常，已安全降级无字幕模式：{ex.Message}");
            try
            {
                _options.Speech.Enabled = false;
                SubtitleOptionsStore.Save(_options);
                onCaptionVisibilityChanged(false);
            }
            catch
            {
            }
            _setStatus("字幕环境检测异常，已安全降级为无字幕播放模式", AppStatusSeverity.Warning, false);
        }
        finally
        {
            _perfChecking = false;
            if (triggerControl is not null && !triggerControl.IsDisposed)
                triggerControl.Enabled = true;
        }
    }

    public async Task RunPerformanceCheckAsync(
        PlayerService? player,
        Control? triggerControl = null,
        Action<bool>? onCaptionVisibilityChanged = null)
    {
        if (_perfChecking || _disposed)
            return;

        if (!HasSubtitleAssets)
        {
            MessageBox.Show(_owner, "当前版本未放置 Whisper 语音模型，无需执行字幕性能检查。", "性能检查",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _perfChecking = true;
        if (triggerControl is not null && !triggerControl.IsDisposed)
            triggerControl.Enabled = false;
        _setStatus("正在运行性能检查（检测独显 GPU / CPU 与翻译速度）…", AppStatusSeverity.Normal, false);

        try
        {
            var progress = new Progress<string>(msg =>
            {
                if (!_owner.IsDisposed)
                    _setStatus(msg, AppStatusSeverity.Normal, false);
            });

            var report = await PerformanceCheckService.RunAsync(_options, progress);
            if (_owner.IsDisposed)
                return;

            var detail = PerformanceCheckService.BuildReadableReport(report)
                + Environment.NewLine
                + "是否立即应用并保存此推荐方案？";
            var answer = MessageBox.Show(
                _owner,
                detail,
                "性能检查结果与方案推荐",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1);

            if (answer != DialogResult.Yes)
            {
                _setStatus($"性能检查完成（未修改设置）：推荐 {report.RecommendedTitle}", AppStatusSeverity.Normal, false);
                return;
            }

            PerformanceCheckService.ApplyRecommendation(_options, report);
            _options.Speech.Enabled = true;
            SubtitleOptionsStore.Save(_options);
            player?.UpdateSubtitleOptions(_options);
            _playerPanel.SetCaptionButtonVisible(true);
            onCaptionVisibilityChanged?.Invoke(true);

            if (_coordinator is { IsEnabled: true } active)
            {
                active.Disable();
                await active.EnableAsync();
                if (player is { IsPaused: true })
                    active.OnPaused(true);
            }

            _setStatus($"已应用并保存：{report.RecommendedTitle}（右键「字幕」可选日语/韩语/粤语）", AppStatusSeverity.Playing, false);
            _playerPanel.ShowOsd($"已切换：{report.RecommendedTitle}", 3200);

            if (report.TranslationMs is null && TranslationProtocol.IsLocalOllama(_options.Translation))
            {
                if (!OllamaLauncher.IsInstalled)
                {
                    var act = GuidePromptDialog.Show(
                        _owner,
                        "未检测到 Ollama 翻译服务",
                        $"已保存推荐识别方案：{report.RecommendedTitle}",
                        "本机尚未安装 Ollama，暂时无法翻译输出中文字幕。\n" +
                        "装好并运行 Ollama 后即可直接点击底部「字幕」使用；对「字幕」按钮点右键可选择翻译日语、韩语、英文或粤语。",
                        new[]
                        {
                            new GuidePromptAction("download", "打开 Ollama 下载页面", IsPrimary: true),
                            new GuidePromptAction("close", "稍后再说")
                        },
                        cancelId: "close");
                    if (act == "download")
                        OllamaLauncher.OpenDownloadPage();
                }
                else
                {
                    var tags = await OllamaLauncher.GetTagsStatusAsync(_options.Translation.Endpoint).ConfigureAwait(true);
                    if (tags.IsRunning && !OllamaLauncher.HasConfiguredModel(tags.Models, _options.Translation.Model))
                    {
                        var model = _options.Translation.Model;
                        var act = GuidePromptDialog.Show(
                            _owner,
                            "缺少翻译模型",
                            $"Ollama 已启动，但尚未下载默认模型「{model}」",
                            $"是否现在在终端中执行 `ollama pull {model}` 下载模型？\n下载完成后点底部「字幕」即可开始翻译（右键可切日语/韩语）。",
                            new[]
                            {
                                new GuidePromptAction("pull", $"一键下载模型 ({model})", IsPrimary: true),
                                new GuidePromptAction("close", "稍后处理")
                            },
                            cancelId: "close");
                        if (act == "pull")
                            OllamaLauncher.LaunchModelPullInTerminal(model);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("字幕性能检查失败", ex);
            _setStatus($"性能检查失败：{ex.Message}", AppStatusSeverity.Warning, false);
            MessageBox.Show(_owner, $"性能检查失败：\n{ex.Message}", "性能检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _perfChecking = false;
            if (triggerControl is not null && !triggerControl.IsDisposed)
                triggerControl.Enabled = true;
        }
    }

    public async Task SwitchLanguageAsync(string languageCode)
    {
        var normalized = SubtitleOptions.NormalizeLanguage(languageCode);
        var langName = SubtitleOptions.GetLanguageDisplayName(normalized);
        if (_toggling)
            return;

        if (!SubtitleOptions.HasModelForLanguage(_options, normalized))
        {
            var needed = normalized switch
            {
                "en" => _options.Speech.ModelPath,
                "yue" => _options.Speech.CantoneseModelPath,
                _ => _options.Speech.MultilingualModelPath
            };
            _setStatus($"缺少{langName}识别模型：{needed}", AppStatusSeverity.Warning, false);
            MessageBox.Show(
                _owner,
                $"当前未找到{langName}识别模型：{needed}\n\n请将日韩粤语字幕扩展包中的 Models 目录复制到程序根目录后重试。",
                "缺少语音模型",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        _options.Speech.Language = normalized;
        SubtitleOptionsStore.Save(_options);

        if (_coordinator is null || !_coordinator.IsEnabled)
        {
            _setStatus($"字幕识别语言已切换为：{langName}（开启字幕时生效）", AppStatusSeverity.Normal, false);
            _playerPanel.ShowOsd($"已选择{langName}字幕识别", 2400);
            return;
        }

        _toggling = true;
        _setStatus($"正在切换字幕语言至 {langName}…", AppStatusSeverity.Normal, false);
        try
        {
            await _coordinator.SwitchLanguageAsync(normalized);
            _playerPanel.SetCaptionActive(true, normalized);
            _playerPanel.ShowOsd($"已切换为{langName}识别，约 5 秒后更新字幕…", 4200);
            _setStatus($"实时中文字幕已切换为：{langName}", AppStatusSeverity.Normal, false);
        }
        catch (Exception ex)
        {
            AppLog.Error($"切换字幕语言失败 ({normalized})", ex);
            _setStatus($"切换字幕语言失败：{ex.Message}", AppStatusSeverity.Warning, false);
            MessageBox.Show(_owner, $"切换字幕语言失败：\n{ex.Message}", "实时字幕", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _toggling = false;
        }
    }

    public void ShowSettingsDialog(PlayerService? player)
    {
        var prevLang = SubtitleOptions.NormalizeLanguage(_options.Speech.Language);
        var prevAccel = SubtitleOptions.NormalizeAccelerationMode(_options.Speech.AccelerationMode);
        var prevStreaming = _options.Speech.StreamingPreview;
        var prevHw = SubtitleOptions.NormalizeHardwareDecoding(_options.Video.HardwareDecoding);
        var prevDeint = SubtitleOptions.NormalizeDeinterlace(_options.Video.Deinterlace);
        using var dialog = new SubtitleSettingsDialog(_options, _windowVisible);
        if (dialog.ShowDialog(_owner) != DialogResult.OK)
            return;

        var previous = _options.Translation;
        dialog.ApplyTo(_options);
        var current = _options.Translation;
        if (current.Protocol != previous.Protocol || current.Endpoint != previous.Endpoint ||
            current.ApiKey != previous.ApiKey || current.Model != previous.Model)
        {
            _coordinator?.OnChannelSwitching();
            if (HasSubtitleAssets && !string.IsNullOrWhiteSpace(current.Model) &&
                !string.IsNullOrWhiteSpace(current.Endpoint))
                _options.Speech.Enabled = true;
        }
        SubtitleOptionsStore.Save(_options);
        _playerPanel.SetCaptionButtonVisible(IsFeatureAvailable);
        OptionsSaved?.Invoke(_options);
        _windowVisible = dialog.ShowSubtitleWindow;

        player?.UpdateSubtitleOptions(_options);
        var newLang = SubtitleOptions.NormalizeLanguage(_options.Speech.Language);
        var newAccel = SubtitleOptions.NormalizeAccelerationMode(_options.Speech.AccelerationMode);
        bool needVideoRebuild = player is not null &&
            (prevHw != SubtitleOptions.NormalizeHardwareDecoding(_options.Video.HardwareDecoding) ||
             prevDeint != SubtitleOptions.NormalizeDeinterlace(_options.Video.Deinterlace));
        bool captionWasEnabled = _coordinator is { IsEnabled: true };
        bool needStreamingRebind = captionWasEnabled &&
            (newAccel != prevAccel || _options.Speech.StreamingPreview != prevStreaming);

        if (needVideoRebuild)
        {
            // 视频重建会换掉 VlcAudioOutput：先停字幕，待重建完成由 OnPlayerPipelineRebuilt
            // 用新音频回调一次性恢复，避免与下面的 EnableAsync 并发造成字幕断链。
            _videoRebuildPending = true;
            _resumeCaptionAfterRebuild = captionWasEnabled;
            if (captionWasEnabled)
            {
                _coordinator!.Disable();
                _anchorTimer.Stop();
                _playerPanel.SetCaptionActive(false);
            }
            _ = player!.ApplyVideoOptionsAsync(_options).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result)
                    return;
                RestoreCaptionAfterFailedVideoRebuild();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        if (_coordinator is not null)
        {
            _coordinator.ApplyDisplayOptions();
            _coordinator.SubtitleWindow.SetUserVisible(_windowVisible);
            if (dialog.ResetPositionRequested)
                _coordinator.SubtitleWindow.ResetCustomPosition(_playerPanel.GetVideoScreenBounds());

            if (!needVideoRebuild)
            {
                if (needStreamingRebind)
                {
                    _coordinator.Disable();
                    _ = _coordinator.EnableAsync();
                }
                else if (newLang != prevLang)
                {
                    _ = SwitchLanguageAsync(newLang);
                }
            }
        }

        _setStatus("实时字幕与翻译设置已保存", AppStatusSeverity.Normal, false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _anchorTimer.Stop();
        _anchorTimer.Dispose();
        _menu.Dispose();
        _coordinator?.Disable();
        _coordinator?.Dispose();
    }
}
