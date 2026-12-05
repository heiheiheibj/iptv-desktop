using IptvDesktop.Config;
using IptvDesktop.Controls;
using IptvDesktop.Services;
using IptvDesktop.Subtitle;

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

    private SubtitleOptions _options = SubtitleOptionsStore.Load();
    private SubtitleCoordinator? _coordinator;
    private bool _toggling;
    private bool _windowVisible = true;
    private bool _disposed;

    public SubtitleOptions Options => _options;
    public bool IsFeatureAvailable => SubtitleOptions.IsSubtitleFeatureAvailable(_options);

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
            if (_coordinator is { IsEnabled: true } coord)
                coord.UpdateVideoBounds(_playerPanel.GetVideoScreenBounds());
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

    public async Task ToggleAsync(PlayerService? player)
    {
        if (_toggling)
            return;

        if (_coordinator is { IsEnabled: true } active)
        {
            active.Disable();
            _anchorTimer.Stop();
            _playerPanel.SetCaptionActive(false);
            _setStatus("实时字幕已关闭", AppStatusSeverity.Normal, false);
            return;
        }

        if (player is null || !player.IsReady || player.AudioOutput is not { IsAttached: true } audioOutput)
        {
            _setStatus("实时字幕不可用：音频回调未就绪（可能已回退原生音频输出）", AppStatusSeverity.Warning, false);
            return;
        }

        _toggling = true;
        if (!SubtitleOptions.HasModelForLanguage(_options, _options.Speech.Language) &&
            SubtitleOptions.HasModelForLanguage(_options, "en"))
        {
            _options.Speech.Language = "en";
            SubtitleOptionsStore.Save(_options);
        }

        var langName = SubtitleOptions.GetLanguageDisplayName(_options.Speech.Language);
        _setStatus($"正在加载 Whisper {langName}识别模型…", AppStatusSeverity.Normal, false);
        try
        {
            if (_coordinator is null)
            {
                _coordinator = new SubtitleCoordinator(_options, audioOutput);
                _coordinator.StatusMessage += msg =>
                {
                    if (!_owner.IsDisposed)
                        _owner.BeginInvoke(() => _setStatus(msg, AppStatusSeverity.Warning, false));
                };
            }

            _coordinator.SubtitleWindow.SetUserVisible(_windowVisible);
            _coordinator.SubtitleWindow.UpdateAnchorBounds(_playerPanel.GetVideoScreenBounds());
            await _coordinator.EnableAsync();
            if (player.IsPaused)
                _coordinator.OnPaused(true);

            _anchorTimer.Start();
            _playerPanel.SetCaptionActive(true, _options.Speech.Language);
            _playerPanel.ShowOsd($"实时字幕已开启（{langName}），约 5 秒后开始显示中文字幕…", 4800);
            if (!string.IsNullOrWhiteSpace(_options.Translation.Endpoint) &&
                !string.IsNullOrWhiteSpace(_options.Translation.Model))
            {
                _setStatus($"实时中文字幕已开启（{langName} · 约 5 秒后开始显示）", AppStatusSeverity.Normal, false);
            }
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
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("字幕与翻译设置…", null, (_, _) => ShowSettingsDialog(player));

        _menu.Show(position);
    }

    public async Task SwitchLanguageAsync(string languageCode)
    {
        var normalized = SubtitleOptions.NormalizeLanguage(languageCode);
        var langName = SubtitleOptions.GetLanguageDisplayName(normalized);
        if (_toggling)
            return;

        if (!SubtitleOptions.HasModelForLanguage(_options, normalized))
        {
            var needed = normalized == "en" ? _options.Speech.ModelPath : _options.Speech.MultilingualModelPath;
            _setStatus($"缺少{langName}识别模型：{needed}", AppStatusSeverity.Warning, false);
            MessageBox.Show(
                _owner,
                $"当前未找到{langName}识别模型：{needed}\n\n请将日韩语字幕扩展包中的 Models 目录复制到程序根目录后重试。",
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
        using var dialog = new SubtitleSettingsDialog(_options, _windowVisible);
        if (dialog.ShowDialog(_owner) != DialogResult.OK)
            return;

        dialog.ApplyTo(_options);
        SubtitleOptionsStore.Save(_options);
        _windowVisible = dialog.ShowSubtitleWindow;

        player?.UpdateSubtitleOptions(_options);
        if (_coordinator is not null)
        {
            _coordinator.ApplyDisplayOptions();
            _coordinator.SubtitleWindow.SetUserVisible(_windowVisible);
            if (dialog.ResetPositionRequested)
                _coordinator.SubtitleWindow.ResetCustomPosition(_playerPanel.GetVideoScreenBounds());

            var newLang = SubtitleOptions.NormalizeLanguage(_options.Speech.Language);
            if (newLang != prevLang)
                _ = SwitchLanguageAsync(newLang);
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
