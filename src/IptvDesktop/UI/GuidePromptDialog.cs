namespace IptvDesktop.UI;

public sealed record GuidePromptAction(string Id, string Text, bool IsPrimary = false);

/// <summary>
/// 带明确操作按钮的轻量引导提示窗：替代纯文本 Yes/No MessageBox，支持「下载 Ollama / 一键拉取模型 / 打开设置 / 纯净观看」等直达操作。
/// </summary>
public sealed class GuidePromptDialog : Form
{
    public string SelectedActionId { get; private set; } = string.Empty;

    private GuidePromptDialog(
        string title,
        string headline,
        string detail,
        IReadOnlyList<GuidePromptAction> actions,
        string? cancelId)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Font;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        MinimumSize = new Size(500, 230);
        MaximumSize = new Size(620, 560);
        Width = 540;
        Padding = new Padding(20, 18, 20, 16);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            AutoSize = true,
            BackColor = Theme.Surface
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headLabel = new Label
        {
            Text = headline,
            AutoSize = true,
            MaximumSize = new Size(490, 0),
            Font = Theme.Font(11f, FontStyle.Bold),
            ForeColor = Theme.Text,
            Margin = new Padding(0, 0, 0, 10)
        };

        var detailLabel = new Label
        {
            Text = detail,
            AutoSize = true,
            MaximumSize = new Size(490, 0),
            Font = Theme.Font(9.5f),
            ForeColor = Theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 16)
        };

        var buttonFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = true,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 4, 0, 0),
            BackColor = Theme.Surface
        };

        for (int i = actions.Count - 1; i >= 0; i--)
        {
            var act = actions[i];
            var btn = new Button
            {
                Text = act.Text,
                AutoSize = true,
                MinimumSize = new Size(104, 34),
                Padding = new Padding(12, 4, 12, 4),
                Margin = new Padding(8, 4, 0, 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = Theme.Font(9f, act.IsPrimary ? FontStyle.Bold : FontStyle.Regular),
                BackColor = act.IsPrimary ? Theme.Primary : Theme.SurfaceMuted,
                ForeColor = act.IsPrimary ? Theme.OnAccentText : Theme.Text
            };
            btn.FlatAppearance.BorderColor = act.IsPrimary ? Theme.Primary : Theme.Border;
            btn.FlatAppearance.MouseOverBackColor = act.IsPrimary ? Theme.PrimaryHover : Theme.SurfaceHover;

            var id = act.Id;
            btn.Click += (_, _) =>
            {
                SelectedActionId = id;
                DialogResult = DialogResult.OK;
                Close();
            };

            if (act.IsPrimary && AcceptButton is null)
                AcceptButton = btn;
            if (!string.IsNullOrEmpty(cancelId) && string.Equals(id, cancelId, StringComparison.Ordinal))
                CancelButton = btn;

            buttonFlow.Controls.Add(btn);
        }

        root.Controls.Add(headLabel, 0, 0);
        root.Controls.Add(detailLabel, 0, 1);
        root.Controls.Add(buttonFlow, 0, 2);
        Controls.Add(root);

        var preferred = root.GetPreferredSize(new Size(500, 0));
        ClientSize = new Size(Math.Clamp(preferred.Width + 40, 500, 620), Math.Clamp(preferred.Height + 36, 190, 520));
    }

    public static string Show(
        IWin32Window owner,
        string title,
        string headline,
        string detail,
        IReadOnlyList<GuidePromptAction> actions,
        string? cancelId = null)
    {
        using var dialog = new GuidePromptDialog(title, headline, detail, actions, cancelId);
        dialog.ShowDialog(owner);
        return string.IsNullOrEmpty(dialog.SelectedActionId)
            ? (cancelId ?? string.Empty)
            : dialog.SelectedActionId;
    }
}
