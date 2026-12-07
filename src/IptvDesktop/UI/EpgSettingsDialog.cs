using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>
/// EPG API Key 与时移初筛配置。Key 以 DPAPI（CurrentUser）加密写入 settings.json；
/// 历史明文配置在首次保存时自动迁移。
/// </summary>
public sealed class EpgSettingsDialog : Form
{
    private readonly TextBox _baseUrl;
    private readonly TextBox _key;
    private readonly CheckBox _epgEnabled;
    private readonly CheckBox _probeEnabled;
    private readonly CheckBox _allowPrivate;
    private readonly TextBox _historyTemplate;

    public EpgSettingsDialog()
    {
        var settings = AppSettingsStore.Load();
        Text = "EPG 与时移设置";
        Icon = AppAssets.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 360);
        BackColor = Theme.Background;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        _baseUrl = new TextBox { Text = settings.EpgApiBaseUrl, Dock = DockStyle.Top, Margin = new Padding(12) };
        _key = new TextBox
        {
            Text = SecretProtector.UnprotectEpg(settings.EpgApiKey),
            UseSystemPasswordChar = true,
            Dock = DockStyle.Top
        };
        _epgEnabled = new CheckBox { Text = "启用 EPG API（Key 为空时不发送任何请求）", Checked = settings.EpgApiEnabled, Dock = DockStyle.Top };
        _probeEnabled = new CheckBox { Text = "在线测活后做时移初筛", Checked = settings.TimeShiftProbeEnabled, Dock = DockStyle.Top };
        _allowPrivate = new CheckBox
        {
            Text = "允许时移探测访问局域网私有地址（默认关闭）",
            Checked = settings.TimeShiftAllowPrivateNetworks,
            Dock = DockStyle.Top
        };
        _historyTemplate = new TextBox
        {
            Text = settings.TimeShiftHistoryUrlTemplate,
            Dock = DockStyle.Top,
            PlaceholderText = "留空则不发起历史请求；支持 {start}/{end}/{startUnix}/{endUnix}"
        };

        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 7,
            Padding = new Padding(14),
            BackColor = Theme.Background
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(panel, 0, "EPG 服务地址：", _baseUrl);
        AddRow(panel, 1, "API Key（read）：", _key);
        AddRow(panel, 2, string.Empty, _epgEnabled);
        AddRow(panel, 3, string.Empty, _probeEnabled);
        AddRow(panel, 4, string.Empty, _allowPrivate);
        AddRow(panel, 5, "历史播放列表 URL 模板：", _historyTemplate);
        AddRow(panel, 6, string.Empty, BuildButtons());
        Controls.Add(panel);
    }

    private static void AddRow(TableLayoutPanel panel, int row, string label, Control control)
    {
        panel.Controls.Add(new Label
        {
            Text = label,
            Dock = DockStyle.Fill,
            ForeColor = Theme.TextSecondary,
            Font = Theme.Font(9f)
        }, 0, row);
        panel.Controls.Add(control, 1, row);
    }

    private FlowLayoutPanel BuildButtons()
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button
        {
            Text = "保存",
            Width = 90,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Cursor = Cursors.Hand
        };
        save.Click += (_, _) => { if (Save()) DialogResult = DialogResult.OK; else DialogResult = DialogResult.None; };
        var cancel = new Button
        {
            Text = "取消",
            Width = 80,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Cursor = Cursors.Hand
        };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        flow.Controls.Add(save);
        flow.Controls.Add(cancel);
        return flow;
    }

    private bool Save()
    {
        var baseUrl = _baseUrl.Text.Trim();
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                MessageBox.Show(this, "EPG 服务地址必须是 http/https 绝对地址。", "配置无效",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        var protectedKey = SecretProtector.ProtectEpg(_key.Text.Trim());
        if (!string.IsNullOrWhiteSpace(_key.Text.Trim()) && string.IsNullOrEmpty(protectedKey))
        {
            MessageBox.Show(this, "API Key 加密失败，未保存。请检查系统 DPAPI 是否可用。", "保存失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        AppSettingsStore.Update(s =>
        {
            s.EpgApiBaseUrl = baseUrl;
            s.EpgApiKey = protectedKey;
            s.EpgApiEnabled = _epgEnabled.Checked;
            s.TimeShiftProbeEnabled = _probeEnabled.Checked;
            s.TimeShiftAllowPrivateNetworks = _allowPrivate.Checked;
            s.TimeShiftHistoryUrlTemplate = _historyTemplate.Text.Trim();
        });
        return true;
    }
}
