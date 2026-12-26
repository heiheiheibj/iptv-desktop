using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop.Controllers;

/// <summary>协调片源导入、当前列表导出和统计导航。只有对话框入口需要窗体。</summary>
internal sealed class PlaylistCoordinator(
    CatalogController catalog, Action<Catalog> onMerged, Action<string, AppStatusSeverity> report)
{
    private void SetStatus(string text, AppStatusSeverity severity = AppStatusSeverity.Normal) => report(text, severity);

    public async Task<int> ImportAsync(string source)
    {
        SetStatus("正在读取片源…");
        var added = await catalog.ImportCustomM3uAsync(source.Trim(), onMerged);
        SetStatus(added > 0
            ? $"已合入 {added:N0} 个新频道并保存到本地目录"
            : "未发现可新增的有效频道，请检查片源格式或地址是否重复。");
        return added;
    }

    public void Export(string path, IReadOnlyList<Channel> rows)
    {
        PlaylistExportService.WriteM3u(path, rows);
        SetStatus($"已导出 {rows.Count:N0} 个频道：{path}");
    }

    public void ExportCurrentPlaylist(Form owner, IReadOnlyList<Channel> rows)
    {
        if (rows.Count == 0)
        {
            SetStatus("当前列表为空，没有可导出的频道");
            return;
        }
        var snapshot = rows.ToArray();
        using var dialog = new SaveFileDialog
        {
            Title = "导出当前频道列表",
            Filter = "M3U 播放列表 (*.m3u)|*.m3u|文本文件 (*.txt)|*.txt",
            FileName = $"iptv-{DateTime.Now:yyyyMMdd-HHmm}.m3u"
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;

        try
        {
            Export(dialog.FileName, snapshot);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"导出失败：{ex.Message}", "IPTV 播放器",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public string BuildSummary(IReadOnlyList<CatalogService.CatalogChange>? history = null)
    {
        var current = catalog.CurrentCatalog;
        var text = current is null ? catalog.ReadCachedSummary() ?? "暂无分类统计" : CatalogService.BuildReadableSummary(current);
        return PlaylistExportService.BuildSummaryWithHistory(text, history ?? catalog.ReadHistory());
    }

    public void ShowSummary(Form owner, Action<string, string> navigate)
    {
        using var dialog = new SummaryDialog(catalog.CurrentCatalog, BuildSummary(), navigate);
        dialog.ShowDialog(owner);
        SetStatus($"分类统计文件：{CacheStore.PathFor("catalog-summary.txt")}");
    }

    public async Task ImportLocalM3uAsync(Form owner)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入本地 M3U 播放列表",
            Filter = "M3U 播放列表 (*.m3u;*.m3u8)|*.m3u;*.m3u8|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;
        await MergeM3uSourceAsync(owner, dialog.FileName);
    }

    public async Task ImportUrlM3uAsync(Form owner)
    {
        var url = PromptForInputText(owner, "导入 M3U 订阅链接", "请输入 http:// 或 https:// 开头的 M3U 播放列表地址：");
        if (string.IsNullOrWhiteSpace(url))
            return;
        await MergeM3uSourceAsync(owner, url.Trim());
    }

    private async Task MergeM3uSourceAsync(Form owner, string source)
    {
        try
        {
            await ImportAsync(source);
        }
        catch (OperationCanceledException) when (owner.IsDisposed || owner.Disposing)
        {
        }
        catch (Exception ex)
        {
            SetStatus($"导入片源失败：{ex.Message}", AppStatusSeverity.Warning);
            MessageBox.Show(owner, $"导入片源失败：\n{ex.Message}", "导入片源", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? PromptForInputText(Form owner, string title, string prompt)
    {
        using var dlg = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(460, 148),
            BackColor = Theme.Surface,
            ForeColor = Theme.Text
        };
        var lbl = new Label
        {
            Text = prompt,
            Location = new Point(16, 16),
            AutoSize = true,
            ForeColor = Theme.Text
        };
        var box = new TextBox
        {
            Location = new Point(16, 44),
            Width = 428,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };
        var ok = new Button
        {
            Text = "确定导入",
            DialogResult = DialogResult.OK,
            Location = new Point(256, 94),
            Size = new Size(92, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText
        };
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(356, 94),
            Size = new Size(88, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text
        };
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        dlg.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        return dlg.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}
