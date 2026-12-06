using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>
/// 发现新版本时的更新提示与增量下载弹窗：
/// 支持展示更新说明、跳过此版本、打开发布页，以及仅下载约 50MB 增量 Patch 包并原位重启。
/// </summary>
public sealed class UpdateDialog : Form
{
    private readonly UpdateCheckResult _info;
    private readonly ProgressBar _progressBar;
    private readonly Label _progressLabel;
    private readonly Button _btnUpdate;
    private readonly Button _btnOpenPage;
    private readonly Button _btnSkip;
    private readonly Button _btnLater;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public bool SkippedVersionRequested { get; private set; }
    public bool UpdateReadyToRestart { get; private set; }
    public string? ExtractedPatchDir { get; private set; }

    public UpdateDialog(UpdateCheckResult info)
    {
        _info = info ?? throw new ArgumentNullException(nameof(info));

        Text = "软件更新";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Font;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Width = 560;
        Height = 440;
        Padding = new Padding(20, 18, 20, 16);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Theme.Surface
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headLabel = new Label
        {
            Text = $"发现新版本 v{_info.LatestVersionText}（当前版本 v{_info.CurrentVersionText}）",
            AutoSize = true,
            Font = Theme.Font(11.5f, FontStyle.Bold),
            ForeColor = Theme.Text,
            Margin = new Padding(0, 0, 0, 6)
        };

        bool canWrite = UpdateService.CanWriteInstallDirectory();
        string subText;
        if (_info.PreferredAsset is { } patch)
        {
            var sizeMb = patch.SizeBytes > 0 ? $"{patch.SizeBytes / (1024.0 * 1024.0):0.1} MB" : "未知大小";
            subText = canWrite
                ? $"增量小包：{patch.Name}（{sizeMb}）· 仅替换主程序，保留模型/台标/收藏与设置"
                : $"增量小包：{patch.Name}（{sizeMb}）· 当前程序目录无写入权限，请点击「打开发布页」手动更新";
        }
        else
        {
            subText = "该版本暂未附带增量 Patch 小包，可点击「打开发布页」下载完整压缩包。";
        }

        var subLabel = new Label
        {
            Text = subText,
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Font = Theme.Font(9f),
            ForeColor = Theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var notesBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            Font = Theme.Font(9f),
            Text = string.IsNullOrWhiteSpace(_info.ReleaseNotes)
                ? "暂无详细更新说明，可前往 GitHub 发布页查看提交记录。"
                : _info.ReleaseNotes.Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
            Margin = new Padding(0, 0, 0, 10)
        };

        var progressPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 0, 0, 10),
            Visible = false
        };
        progressPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        progressPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));

        _progressLabel = new Label
        {
            Text = "准备下载更新包…",
            AutoSize = true,
            Font = Theme.Font(8.5f),
            ForeColor = Theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4)
        };
        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Style = ProgressBarStyle.Continuous,
            Minimum = 0,
            Maximum = 100
        };
        progressPanel.Controls.Add(_progressLabel, 0, 0);
        progressPanel.Controls.Add(_progressBar, 0, 1);

        var buttonFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = true,
            AutoSize = true,
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Margin = new Padding(0)
        };

        _btnUpdate = CreateButton("立即更新并重启", isPrimary: true);
        _btnUpdate.Enabled = _info.PreferredAsset is not null && canWrite;
        _btnUpdate.Visible = _info.PreferredAsset is not null;
        _btnUpdate.Click += async (_, _) => await StartDownloadAndPrepareAsync(progressPanel);

        _btnOpenPage = CreateButton("打开发布页", isPrimary: _info.PreferredAsset is null || !canWrite);
        _btnOpenPage.Click += (_, _) =>
        {
            try { UpdateService.OpenReleasePage(_info.ReleaseUrl); }
            catch (Exception ex) { MessageBox.Show(this, $"无法打开浏览器：\n{ex.Message}", "软件更新", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };

        _btnSkip = CreateButton("跳过此版本", isPrimary: false);
        _btnSkip.Click += (_, _) =>
        {
            SkippedVersionRequested = true;
            DialogResult = DialogResult.Ignore;
            Close();
        };

        _btnLater = CreateButton("稍后提醒", isPrimary: false);
        _btnLater.Click += (_, _) =>
        {
            if (_isDownloading)
            {
                _downloadCts?.Cancel();
                return;
            }
            DialogResult = DialogResult.Cancel;
            Close();
        };

        buttonFlow.Controls.Add(_btnUpdate);
        buttonFlow.Controls.Add(_btnOpenPage);
        buttonFlow.Controls.Add(_btnSkip);
        buttonFlow.Controls.Add(_btnLater);

        root.Controls.Add(headLabel, 0, 0);
        root.Controls.Add(subLabel, 0, 1);
        root.Controls.Add(notesBox, 0, 2);
        root.Controls.Add(progressPanel, 0, 3);
        root.Controls.Add(buttonFlow, 0, 4);

        Controls.Add(root);
        AcceptButton = _btnUpdate.Visible && _btnUpdate.Enabled ? _btnUpdate : _btnOpenPage;
        CancelButton = _btnLater;
    }

    private async Task StartDownloadAndPrepareAsync(Control progressPanel)
    {
        if (_isDownloading || _info.PreferredAsset is null)
            return;

        _isDownloading = true;
        _btnUpdate.Enabled = false;
        _btnSkip.Enabled = false;
        _btnLater.Text = "取消下载";
        progressPanel.Visible = true;
        _progressBar.Style = ProgressBarStyle.Marquee;
        _progressLabel.Text = "正在连接 GitHub 下载增量包…";

        _downloadCts = new CancellationTokenSource();
        var progress = new Progress<(long BytesRead, long? TotalBytes)>(p =>
        {
            if (IsDisposed)
                return;
            var gotMb = p.BytesRead / (1024.0 * 1024.0);
            if (p.TotalBytes is { } total && total > 0)
            {
                var pct = (int)Math.Clamp(p.BytesRead * 100L / total, 0, 100);
                if (_progressBar.Style != ProgressBarStyle.Continuous)
                    _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = pct;
                _progressLabel.Text = $"正在下载：{gotMb:0.1} MB / {total / (1024.0 * 1024.0):0.1} MB ({pct}%)";
            }
            else
            {
                _progressLabel.Text = $"正在下载：{gotMb:0.1} MB…";
            }
        });

        try
        {
            var extractedDir = await UpdateService.DownloadAndPreparePatchAsync(
                _info.PreferredAsset,
                progress,
                cancellationToken: _downloadCts.Token).ConfigureAwait(true);

            if (IsDisposed)
                return;

            ExtractedPatchDir = extractedDir;
            UpdateReadyToRestart = true;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed)
            {
                progressPanel.Visible = false;
                ResetButtonsAfterAbort();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Update] 下载增量更新失败：{ex.Message}");
            if (!IsDisposed)
            {
                progressPanel.Visible = false;
                ResetButtonsAfterAbort();
                MessageBox.Show(
                    this,
                    $"下载更新失败：\n{ex.Message}\n\n也可点击「打开发布页」手动下载。",
                    "软件更新",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _isDownloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void ResetButtonsAfterAbort()
    {
        _btnUpdate.Enabled = true;
        _btnSkip.Enabled = true;
        _btnLater.Text = "稍后提醒";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_isDownloading)
            _downloadCts?.Cancel();
        base.OnFormClosing(e);
    }

    private static Button CreateButton(string text, bool isPrimary)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(100, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(8, 4, 0, 0),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            Font = Theme.Font(9f, isPrimary ? FontStyle.Bold : FontStyle.Regular),
            BackColor = isPrimary ? Theme.Primary : Theme.SurfaceMuted,
            ForeColor = isPrimary ? Theme.OnAccentText : Theme.Text
        };
        btn.FlatAppearance.BorderColor = isPrimary ? Theme.Primary : Theme.Border;
        btn.FlatAppearance.MouseOverBackColor = isPrimary ? Theme.PrimaryHover : Theme.SurfaceHover;
        return btn;
    }
}
