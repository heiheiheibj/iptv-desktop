using System.Diagnostics;
using System.Drawing.Drawing2D;
using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.UI;

public sealed class SummaryDialog : Form
{
    /// <summary>统计卡片点击回调：维度（country/category/language）+ 值；为 null 表示不启用导航。</summary>
    private readonly Action<string, string>? _onNavigate;

    public SummaryDialog(Catalog? catalog, string fullText, Action<string, string>? onNavigate = null)
    {
        _onNavigate = onNavigate;
        Text = "频道分类统计";
        Icon = AppAssets.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 560);
        MinimumSize = new Size(560, 420);
        BackColor = Theme.Background;
        Font = Theme.Font(9);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(16),
            BackColor = Theme.Background
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));

        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Theme.Background,
            Margin = new Padding(0, 0, 0, 10)
        };
        for (var i = 0; i < 4; i++)
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));

        var summary = catalog?.Summary;
        cards.Controls.Add(StatCard("频道总数", (catalog?.Channels.Count ?? summary?.Total ?? 0).ToString("N0"), Theme.Primary), 0, 0);
        cards.Controls.Add(StatCard("国家 / 地区", (summary?.ByCountry.Count ?? 0).ToString("N0"), Theme.Accent,
            onNavigate is null ? null : () => NavigateTop(summary?.ByCountry, "country")), 1, 0);
        cards.Controls.Add(StatCard("频道分类", (summary?.ByCategory.Count ?? 0).ToString("N0"), Theme.Online,
            onNavigate is null ? null : () => NavigateTop(summary?.ByCategory, "category")), 2, 0);
        cards.Controls.Add(StatCard("语言种类", (summary?.ByLanguage.Count ?? 0).ToString("N0"), Theme.Warning,
            onNavigate is null ? null : () => NavigateTop(summary?.ByLanguage, "language")), 3, 0);

        var boxHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Padding = new Padding(12),
            Margin = new Padding(0, 0, 0, 10)
        };
        boxHost.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.RoundedRect(new Rectangle(0, 0, boxHost.Width - 1, boxHost.Height - 1), 10);
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawPath(pen, path);
        };

        var textBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = new Font("Consolas", 9.5F),
            Text = fullText
        };
        boxHost.Controls.Add(textBox);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Theme.Background,
            Padding = new Padding(0, 6, 0, 0)
        };

        var btnClose = ActionBtn("关闭", Theme.Primary, Theme.OnAccentText, (_, _) => Close());
        var btnCopy = ActionBtn("复制全文", Theme.Surface, Theme.Text, (_, _) =>
        {
            Clipboard.SetText(fullText);
        });
        var btnOpenFolder = ActionBtn("打开缓存位置", Theme.Surface, Theme.TextSecondary, (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(CacheStore.CacheDirectory) { UseShellExecute = true });
            }
            catch
            {
            }
        });

        footer.Controls.Add(btnClose);
        footer.Controls.Add(btnCopy);
        footer.Controls.Add(btnOpenFolder);

        root.Controls.Add(cards, 0, 0);
        root.Controls.Add(boxHost, 0, 1);
        root.Controls.Add(footer, 0, 2);
        Controls.Add(root);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyWindowChrome(this);
    }

    private void NavigateTop(Dictionary<string, int>? values, string dimension)
    {
        if (values is null || values.Count == 0 || _onNavigate is null)
            return;
        var top = values.OrderByDescending(p => p.Value).First().Key;
        _onNavigate(dimension, top);
        Close();
    }

    private static Panel StatCard(string label, string value, Color accent, Action? onClick = null)
    {
        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Margin = new Padding(4, 0, 4, 0),
            Padding = new Padding(14, 10, 14, 10)
        };
        card.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.RoundedRect(new Rectangle(0, 0, card.Width - 1, card.Height - 1), 10);
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawPath(pen, path);
            using var bar = new SolidBrush(accent);
            e.Graphics.FillRectangle(bar, 12, 12, 4, card.Height - 24);
        };

        var lblValue = new Label
        {
            Text = value,
            Dock = DockStyle.Top,
            Height = 30,
            Font = Theme.Font(14, FontStyle.Bold),
            ForeColor = Theme.Text,
            Padding = new Padding(10, 0, 0, 0),
            TextAlign = ContentAlignment.BottomLeft
        };
        var lblTitle = new Label
        {
            Text = label,
            Dock = DockStyle.Fill,
            Font = Theme.Font(8.5f, FontStyle.Bold),
            ForeColor = Theme.Muted,
            Padding = new Padding(10, 2, 0, 0),
            TextAlign = ContentAlignment.TopLeft
        };
        card.Controls.Add(lblTitle);
        card.Controls.Add(lblValue);
        if (onClick is not null)
        {
            card.Cursor = Cursors.Hand;
            card.Click += (_, _) => onClick();
            foreach (Control child in card.Controls)
                child.Click += (_, _) => onClick();
        }
        return card;
    }

    private static Button ActionBtn(string text, Color bg, Color fg, EventHandler onClick)
    {
        var btn = new Button
        {
            Text = text,
            Width = 112,
            Height = 34,
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = fg,
            Font = Theme.Font(9, FontStyle.Bold),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        btn.FlatAppearance.BorderColor = bg == Theme.Primary ? Theme.Primary : Theme.Border;
        btn.Click += onClick;
        return btn;
    }
}
