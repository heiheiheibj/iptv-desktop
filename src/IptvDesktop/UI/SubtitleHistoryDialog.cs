using System.Text;

namespace IptvDesktop.UI;

public sealed record SubtitleHistoryEntry(DateTimeOffset Timestamp, string SourceText, string ChineseText);

/// <summary>
/// 轻量字幕历史记录查看窗：回看近期已识别与翻译的原文 + 中文字幕，支持复制与导出 TXT。
/// </summary>
public sealed class SubtitleHistoryDialog : Form
{
    private readonly TextBox _box;
    private readonly Action _onClear;

    public SubtitleHistoryDialog(IReadOnlyList<SubtitleHistoryEntry> entries, Action onClear)
    {
        _onClear = onClear;

        Text = "最近实时字幕记录";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(560, 380);
        Size = new Size(720, 480);
        ShowInTaskbar = false;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;

        _box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            Font = Theme.Font(10f),
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Text = FormatEntries(entries)
        };

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 8, 12, 6),
            BackColor = Theme.Surface
        };

        var btnClose = MakeButton("关闭", Theme.SurfaceMuted, Theme.Text);
        btnClose.Click += (_, _) => Close();

        var btnClear = MakeButton("清空记录", Theme.SurfaceMuted, Theme.Text);
        btnClear.Click += (_, _) =>
        {
            _onClear();
            _box.Text = "暂无字幕记录。";
        };

        var btnExport = MakeButton("保存为 TXT…", Theme.SurfaceMuted, Theme.Text);
        btnExport.Click += (_, _) => ExportText();

        var btnCopy = MakeButton("复制全部", Theme.Primary, Theme.OnAccentText);
        btnCopy.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_box.Text))
                Clipboard.SetText(_box.Text);
        };

        bottomBar.Controls.Add(btnClose);
        bottomBar.Controls.Add(btnClear);
        bottomBar.Controls.Add(btnExport);
        bottomBar.Controls.Add(btnCopy);

        var host = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12, 12, 12, 4),
            BackColor = Theme.Surface
        };
        host.Controls.Add(_box);

        Controls.Add(host);
        Controls.Add(bottomBar);
    }

    private void ExportText()
    {
        if (string.IsNullOrWhiteSpace(_box.Text))
            return;

        using var dlg = new SaveFileDialog
        {
            Title = "导出字幕记录",
            Filter = "文本文件 (*.txt)|*.txt",
            FileName = $"subtitles-{DateTime.Now:yyyyMMdd-HHmm}.txt"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;
        File.WriteAllText(dlg.FileName, _box.Text, new UTF8Encoding(false));
    }

    private static string FormatEntries(IReadOnlyList<SubtitleHistoryEntry> entries)
    {
        if (entries.Count == 0)
            return "暂无字幕记录。播放外语/粤语频道并开启底部「字幕」后，历史译文会保留在这里。";

        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            var local = e.Timestamp.ToLocalTime().ToString("HH:mm:ss");
            sb.Append('[').Append(local).Append("] ").AppendLine(e.ChineseText);
            if (!string.IsNullOrWhiteSpace(e.SourceText))
                sb.Append("    原文: ").AppendLine(e.SourceText);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static Button MakeButton(string text, Color back, Color fore)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(88, 30),
            Padding = new Padding(10, 2, 10, 2),
            Margin = new Padding(8, 0, 0, 0),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            BackColor = back,
            ForeColor = fore,
            Font = Theme.Font(9f)
        };
        btn.FlatAppearance.BorderColor = Theme.Border;
        return btn;
    }
}
