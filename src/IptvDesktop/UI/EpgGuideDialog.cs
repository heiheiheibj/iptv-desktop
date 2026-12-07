using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>
/// 独立节目单窗口：节目数据只从 EPG API（服务端数据库）读取，不回退 XMLTV。
/// 频道键使用 channel.Key，与 API 的 m3u_key 一致。
/// </summary>
public sealed class EpgGuideDialog : Form
{
    private readonly Channel _channel;
    private readonly EpgService _epg;
    private readonly DataGridView _grid;
    private readonly Label _status;
    private readonly Button _refresh;
    private CancellationTokenSource? _loadCts;

    public EpgGuideDialog(Channel channel, EpgService epg)
    {
        _channel = channel;
        _epg = epg;

        Text = $"节目单 - {channel.Name}";
        Icon = AppAssets.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(820, 560);
        MinimumSize = new Size(560, 380);
        BackColor = Theme.Background;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 54,
            BackColor = Theme.Surface,
            Padding = new Padding(14, 10, 14, 8)
        };
        var title = new Label
        {
            Text = $"{channel.Name}  ·  {channel.Key}",
            Dock = DockStyle.Left,
            AutoSize = true,
            ForeColor = Theme.Text,
            Font = Theme.Font(11, FontStyle.Bold)
        };
        _status = new Label
        {
            Text = "正在从 EPG API 读取节目单…",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Theme.TextSecondary,
            Font = Theme.Font(9)
        };
        _refresh = new Button
        {
            Text = "刷新",
            Dock = DockStyle.Right,
            Width = 76,
            Height = 30,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Font = Theme.Font(9, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _refresh.Click += (_, _) => _ = LoadAsync();
        header.Controls.Add(_status);
        header.Controls.Add(_refresh);
        header.Controls.Add(title);

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
            BackgroundColor = Theme.Surface,
            ForeColor = Theme.Text,
            GridColor = Theme.Border,
            BorderStyle = BorderStyle.None,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            Font = Theme.Font(9.5f)
        };
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Time",
            HeaderText = "时间",
            Width = 130,
            ReadOnly = true
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Title",
            HeaderText = "节目名称",
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            ReadOnly = true
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Description",
            HeaderText = "简介",
            Width = 260,
            ReadOnly = true
        });

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 44,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 6, 12, 6),
            BackColor = Theme.Background
        };
        var close = new Button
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
        close.Click += (_, _) => Close();
        footer.Controls.Add(close);

        Controls.Add(_grid);
        Controls.Add(footer);
        Controls.Add(header);

        Shown += (_, _) => _ = LoadAsync();
        FormClosing += (_, _) => _loadCts?.Cancel();
        Disposed += (_, _) => _loadCts?.Dispose();
    }

    private async Task LoadAsync()
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        _refresh.Enabled = false;
        _status.Text = "正在从 EPG API 读取节目单…";
        _status.ForeColor = Theme.TextSecondary;

        try
        {
            var programs = await _epg.GetProgramsFromApiAsync(_channel.Key, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(6), cts.Token).ConfigureAwait(true);
            if (IsDisposed || cts.IsCancellationRequested)
                return;

            var rows = programs
                .Where(p => p.End > DateTimeOffset.UtcNow.AddHours(-3))
                .OrderBy(p => p.Start)
                .Take(200)
                .ToArray();

            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var p in rows)
            {
                _grid.Rows.Add(
                    $"{p.Start.LocalDateTime:HH:mm}-{p.End.LocalDateTime:HH:mm}",
                    p.Title,
                    p.Description ?? p.Category ?? string.Empty);
            }
            _grid.ResumeLayout();

            _status.Text = rows.Length == 0
                ? $"未获取到节目：{_epg.ApiLastError ?? "服务端当日无该频道数据"}"
                : $"共 {rows.Length} 条 · 来源：EPG API";
            _status.ForeColor = rows.Length == 0 ? Theme.WarningText : Theme.TextSecondary;
        }
        catch (OperationCanceledException)
        {
            // 用户刷新或关闭窗口：忽略。
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _status.Text = $"读取失败：{ex.Message}";
                _status.ForeColor = Theme.ErrorText;
            }
        }
        finally
        {
            if (!IsDisposed)
                _refresh.Enabled = true;
        }
    }
}
