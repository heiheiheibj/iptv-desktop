using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>
/// 频道详情弹窗：基础信息立即展示，EPG 当日节目单在弹窗打开期间异步拉取追加。
/// </summary>
public sealed class ChannelDetailsDialog : Form
{
    private readonly Channel _channel;
    private readonly EpgService _epg;
    private readonly string? _epgUrl;
    private readonly TextBox _textBox;

    public ChannelDetailsDialog(Channel channel, CheckResult? status, string? epgUrl, EpgService epg)
    {
        _channel = channel;
        _epg = epg;
        _epgUrl = epgUrl;

        Text = $"频道详情 - {channel.Name}";
        Icon = AppAssets.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 520);
        MinimumSize = new Size(520, 360);
        BackColor = Theme.Background;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        _textBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.Font(9.5f),
            Text = BuildBaseText(status),
            Margin = new Padding(12)
        };
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 48,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 8, 12, 8),
            BackColor = Theme.Background
        };
        var btnCopy = new Button
        {
            Text = "复制全部",
            Width = 100,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Font = Theme.Font(9, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnCopy.Click += (_, _) => Clipboard.SetText(_textBox.Text);
        var btnClose = new Button
        {
            Text = "关闭",
            Width = 80,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.Font(9),
            Cursor = Cursors.Hand
        };
        btnClose.Click += (_, _) => Close();
        footer.Controls.Add(btnCopy);
        footer.Controls.Add(btnClose);
        Controls.Add(_textBox);
        Controls.Add(footer);

        Shown += (_, _) => _ = AppendEpgAsync();
    }

    private string BuildBaseText(CheckResult? status)
    {
        var channel = _channel;
        var lines = new List<string>
        {
            $"频道名称：{channel.Name}",
            $"原始名称：{channel.RawName}",
            $"tvg-id：{channel.Id}",
            $"缓存键：{channel.Key}",
            $"国家 / 地区：{channel.CountryDisplay}",
            $"分类：{channel.CategoryText}",
            $"语言：{channel.Language}",
            $"播放地址：{channel.Url}",
            $"台标地址：{channel.Logo ?? "-"}",
            $"EPG 地址：{_epgUrl ?? "-"}",
            $"测活状态：{status?.StatusText ?? "未检测"}",
            $"延迟：{(status is { IsOnline: true } ? $"{status.LatencyMs} ms" : "-")}",
            $"最后检测：{(status is null ? "-" : status.CheckedAtUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"))}",
            $"时移状态：{(status is null ? "未确认时移" : status.TimeShiftText)}",
            $"时移证据：{(status is null || status.TimeShiftEvidence.Features.Count == 0 ? "-" : status.TimeShiftEvidence.Summary)}",
            $"时移检测：{(status?.TimeShiftCheckedAtUtc is { } checkedAt ? checkedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") : "-")}",
            string.Empty,
            "自定义请求头：",
            channel.Headers.Count == 0
                ? "（无）"
                : string.Join(Environment.NewLine, channel.Headers.Select(h => $"  {h.Key}: {h.Value}"))
        };
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>EPG 异步加载：不阻塞弹窗打开，失败/超时静默。</summary>
    private async Task AppendEpgAsync()
    {
        try
        {
            // 节目单只来自 EPG API（服务端数据库），用 channel.Key 匹配 API 的 m3u_key；
            // 未配置 Key / API 不可用时明确提示，不再回退读取 XMLTV gzip 文件。
            var programs = await _epg.GetProgramsFromApiAsync(_channel.Key)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            if (IsDisposed)
                return;
            if (programs.Count == 0)
            {
                _textBox.AppendText(Environment.NewLine + Environment.NewLine
                    + "【EPG 节目单（当日）】" + Environment.NewLine
                    + $"（未获取到节目：{_epg.ApiLastError ?? "服务端当日无该频道数据"}）");
                return;
            }
            var now = DateTimeOffset.UtcNow;
            var epgText =
                Environment.NewLine + Environment.NewLine + "【EPG 节目单（当日）· 来源：EPG API】" + Environment.NewLine +
                string.Join(Environment.NewLine, programs.Where(p => p.End > now.AddHours(-2)).Take(30)
                    .Select(p => $"{p.Start.LocalDateTime:HH:mm}-{p.End.LocalDateTime:HH:mm}  {p.Title}"));
            if (IsDisposed)
                return;
            _textBox.AppendText(epgText);
        }
        catch
        {
            // EPG 拉取失败/超时不影响详情弹窗。
        }
    }
}
