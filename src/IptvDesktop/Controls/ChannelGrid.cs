using System.Collections.Concurrent;
using System.Drawing.Drawing2D;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop.Controls;

public sealed class ChannelGrid : DataGridView
{
    /// <summary>台标 LRU 上限：64px PNG 单图约 10KB，2000 张约 20MB；须不小于列表上限，否则长列表来回滚动会反复淘汰重载。</summary>
    private const int MaxCachedLogos = 2000;

    /// <summary>延迟色阶（毫秒）：低于此值绿色，介于两者之间橙色，更高红色。</summary>
    private const int LatencyGoodMs = 250;
    private const int LatencyFairMs = 800;

    private readonly Dictionary<string, Image?> _logos = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _logoLru = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<Image?>>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer _logoInvalidateTimer = new() { Interval = 60 };
    // 淘汰的台标图延迟释放：绘制线程可能仍持有该图引用，立即 Dispose 会让 DrawImage 抛异常、中断整块重绘。
    private readonly object _evictedLock = new();
    private readonly List<Image> _evictedLogos = new();
    private readonly System.Windows.Forms.Timer _evictedDisposeTimer = new() { Interval = 2500 };
    private readonly List<Channel> _rows = new();
    private readonly ContextMenuStrip _menu = new();

    private readonly Panel _emptyState = new();
    private readonly Label _emptyTitle = new();
    private readonly Label _emptyHint = new();
    private readonly Button _emptyAction = new();

    public sealed record GridSortRequest(string Column, bool Ascending);

    public event EventHandler<Channel>? ChannelActivated;
    public event EventHandler<GridSortRequest>? SortRequested;
    public event EventHandler? ShowAllRequested;
    public event EventHandler? RetryRequested;
    public event EventHandler<Channel>? FavoriteToggleRequested;
    public event EventHandler<Channel>? ScheduledRecordRequested;
    public event EventHandler<Channel>? ChannelDetailsRequested;
    public event EventHandler<Channel>? EpgGuideRequested;

    protected override bool ShowFocusCues => true;

    public Func<Channel, CheckResult?>? ResultProvider { get; set; }
    public Func<Channel, bool>? FavoriteProvider { get; set; }

    private ToolStripMenuItem? _favoriteMenu;

    // 绘制期高频使用的字体与测量结果，统一缓存，避免每单元格查表/测量。
    private readonly Font _fontHeader = Theme.Font(8.5f, FontStyle.Bold);
    private readonly Font _fontCell = Theme.Font(9);
    private readonly Font _fontName = Theme.Font(9.5f, FontStyle.Bold);
    private readonly Font _fontStatus = Theme.Font(8, FontStyle.Bold);
    private readonly Font _fontLatencyOnline = Theme.Font(9, FontStyle.Bold);
    private static readonly ConcurrentDictionary<string, int> StatusPillWidths = new(StringComparer.OrdinalIgnoreCase);

    private string? _sortColumn;
    private bool _sortAscending = true;
    private int _hoveredRowIndex = -1;
    private bool _logoInvalidateDirty;
    private bool _emptyActionIsRetry;

    public ChannelGrid()
    {
        DoubleBuffered = true;
        Dock = DockStyle.Fill;
        VirtualMode = true;
        AllowUserToAddRows = false;
        AllowUserToDeleteRows = false;
        AllowUserToResizeRows = false;
        ReadOnly = true;
        RowHeadersVisible = false;
        SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        MultiSelect = false;
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        RowTemplate.Height = 46;
        BackgroundColor = Theme.Surface;
        GridColor = Theme.Border;
        BorderStyle = BorderStyle.None;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        Font = _fontCell;
        ForeColor = Theme.Text;
        EnableHeadersVisualStyles = false;
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        ColumnHeadersHeight = 36;
        ColumnHeadersDefaultCellStyle.BackColor = Theme.SurfaceMuted;
        ColumnHeadersDefaultCellStyle.ForeColor = Theme.Muted;
        ColumnHeadersDefaultCellStyle.Font = _fontHeader;
        ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 0, 8, 0);
        DefaultCellStyle.SelectionBackColor = Theme.SelectionBg;
        DefaultCellStyle.SelectionForeColor = Theme.Text;
        DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);

        Columns.Add(new DataGridViewImageColumn
        {
            Name = "Logo", HeaderText = string.Empty, Width = 54,
            ImageLayout = DataGridViewImageCellLayout.Zoom,
            Resizable = DataGridViewTriState.False,
            DefaultCellStyle = { NullValue = null }
        });
        Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "频道名称", Width = 250, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 34 });
        Columns.Add(new DataGridViewTextBoxColumn { Name = "Country", HeaderText = "国家 / 地区", Width = 140, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 20 });
        Columns.Add(new DataGridViewTextBoxColumn { Name = "Category", HeaderText = "分类", Width = 180, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 24 });
        Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "状态", Width = 110, MinimumWidth = 96 });
        Columns.Add(new DataGridViewTextBoxColumn { Name = "Latency", HeaderText = "延迟", Width = 92, MinimumWidth = 80 });

        _menu.Items.Add("立即播放", null, (_, _) =>
        {
            if (CurrentChannel() is { } ch)
                ChannelActivated?.Invoke(this, ch);
        });
        _favoriteMenu = new ToolStripMenuItem("加入收藏", null, (_, _) =>
        {
            if (CurrentChannel() is { } ch)
                FavoriteToggleRequested?.Invoke(this, ch);
        });
        _menu.Items.Add(_favoriteMenu);
        _menu.Items.Add("定时录制此频道…", null, (_, _) =>
        {
            if (CurrentChannel() is { } ch)
                ScheduledRecordRequested?.Invoke(this, ch);
        });
        _menu.Opening += (_, _) =>
        {
            var channel = CurrentChannel();
            if (_favoriteMenu is not null)
                _favoriteMenu.Text = channel is not null && FavoriteProvider?.Invoke(channel) is true
                    ? "取消收藏"
                    : "加入收藏";
        };
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("频道详情…", null, (_, _) =>
        {
            if (CurrentChannel() is { } ch)
                ChannelDetailsRequested?.Invoke(this, ch);
        });
        _menu.Items.Add("节目单…", null, (_, _) =>
        {
            if (CurrentChannel() is { } ch)
                EpgGuideRequested?.Invoke(this, ch);
        });
        _menu.Items.Add("复制播放地址", null, (_, _) => CopyCurrent("url"));
        _menu.Items.Add("复制频道名称", null, (_, _) => CopyCurrent("name"));
        _menu.Items.Add("用浏览器打开", null, (_, _) => OpenCurrentInBrowser());
        ContextMenuStrip = _menu;

        _logoInvalidateTimer.Tick += (_, _) =>
        {
            _logoInvalidateTimer.Stop();
            if (_logoInvalidateDirty && !IsDisposed && IsHandleCreated && Columns["Logo"] is { } col)
            {
                _logoInvalidateDirty = false;
                InvalidateColumn(col.Index);
            }
        };

        _evictedDisposeTimer.Tick += (_, _) => DisposeEvictedLogos();

        BuildEmptyState();
    }

    public void SetRows(
        IReadOnlyList<Channel> rows,
        string? emptyTitle = null,
        string? emptyHint = null,
        bool showResetAction = false,
        bool showRetryAction = false)
    {
        _rows.Clear();
        _rows.AddRange(rows);
        _hoveredRowIndex = -1;
        RowCount = _rows.Count;

        if (_rows.Count == 0)
        {
            _emptyTitle.Text = emptyTitle ?? "没有符合当前筛选条件的频道";
            _emptyHint.Text = emptyHint ?? "可尝试清空搜索词、调整国家/分类筛选，或切换为「全部」状态查看。";
            _emptyActionIsRetry = showRetryAction;
            _emptyAction.Text = showRetryAction ? "重新加载片源" : "显示全部频道";
            _emptyAction.Visible = showResetAction || showRetryAction;
            _emptyState.Visible = true;
            _emptyState.BringToFront();
        }
        else
        {
            _emptyState.Visible = false;
        }

        Invalidate();
    }

    /// <summary>只重绘状态/延迟两列（UI 线程调用），避免整网格重绘。</summary>
    public void InvalidateStatusColumns()
    {
        _paintRowIndex = -1;
        _paintRowChannel = null;
        if (IsDisposed || !IsHandleCreated)
            return;
        foreach (var name in new[] { "Status", "Latency" })
        {
            if (Columns[name] is { } column)
                InvalidateColumn(column.Index);
        }
    }

    public Channel? CurrentChannel()
    {
        var index = CurrentRow?.Index ?? -1;
        return index >= 0 && index < _rows.Count ? _rows[index] : null;
    }

    /// <summary>将列表选中行定位到指定频道并滚动到可见区域。</summary>
    public void SelectChannel(Channel channel)
    {
        var index = _rows.FindIndex(c => ReferenceEquals(c, channel) ||
            (c.LineKey.Equals(channel.LineKey, StringComparison.OrdinalIgnoreCase)));
        if (index < 0 || index >= RowCount)
            return;
        CurrentCell = Rows[index].Cells[0];
        Rows[index].Selected = true;
        try { FirstDisplayedScrollingRowIndex = index; } catch { /* 虚拟列表尚未布局时忽略 */ }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        CenterEmptyState();
    }

    protected override void OnCellMouseEnter(DataGridViewCellEventArgs e)
    {
        base.OnCellMouseEnter(e);
        if (e.RowIndex != _hoveredRowIndex)
            UpdateHoveredRow(e.RowIndex);
    }

    protected override void OnCellMouseLeave(DataGridViewCellEventArgs e)
    {
        base.OnCellMouseLeave(e);
        if (e.RowIndex == _hoveredRowIndex)
            UpdateHoveredRow(-1);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHoveredRow(-1);
    }

    private void UpdateHoveredRow(int newIndex)
    {
        var oldIndex = _hoveredRowIndex;
        _hoveredRowIndex = newIndex;
        if (oldIndex >= 0 && oldIndex < RowCount)
            InvalidateRow(oldIndex);
        if (newIndex >= 0 && newIndex < RowCount)
            InvalidateRow(newIndex);
    }

    protected override void OnCellValueNeeded(DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex >= 0 && e.RowIndex < _rows.Count)
        {
            var channel = _rows[e.RowIndex];
            var colName = Columns[e.ColumnIndex].Name;
            e.Value = colName switch
            {
                "Logo" => null,
                "Name" => channel.Name,
                "Country" => channel.CountryDisplay,
                "Category" => channel.CategoryText,
                "Status" => ResultProvider?.Invoke(channel)?.StatusText ?? "未检测",
                "Latency" => ResultProvider?.Invoke(channel) is { LatencyMs: > 0 } r ? $"{r.LatencyMs} ms" : "-",
                _ => null
            };
        }
        base.OnCellValueNeeded(e);
    }

    private int _paintErrorCount;
    private int _paintingDepth;
    private int _paintRowIndex = -1;
    private Channel? _paintRowChannel;
    private CheckResult? _paintRowResult;
    private bool _paintRowFavorite;

    protected override void OnCellPainting(DataGridViewCellPaintingEventArgs e)
    {
        _paintingDepth++;
        try
        {
            PaintCellCore(e);
        }
        catch (Exception ex)
        {
            // 绘制兜底：任何单元格绘制异常都不能中断整块重绘（否则会出现大块黑屏），
            // 退化为纯表面色，并把异常落日志便于定位。
            e.Handled = true;
            LogPaintError(e, ex);
            try
            {
                if (e.Graphics is not null)
                {
                    using var bg = new SolidBrush(Theme.Surface);
                    e.Graphics.FillRectangle(bg, e.CellBounds);
                }
            }
            catch
            {
                // 兜底本身失败时只能忽略，避免异常风暴。
            }
        }
        finally
        {
            _paintingDepth--;
        }
    }

    private void LogPaintError(DataGridViewCellPaintingEventArgs e, Exception ex)
    {
        _paintErrorCount++;
        if (_paintErrorCount > 200)
            return;
        try
        {
            var colName = e.ColumnIndex >= 0 && e.ColumnIndex < Columns.Count ? Columns[e.ColumnIndex].Name : e.ColumnIndex.ToString();
            var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] row={e.RowIndex} col={colName} count={_paintErrorCount} {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}";
            File.AppendAllText(CacheStore.PathFor("ui-paint-errors.log"), line);
        }
        catch
        {
            // 日志失败不影响界面。
        }
    }

    private void PaintCellCore(DataGridViewCellPaintingEventArgs e)
    {
        // Header painting: crisp flat surface + bottom border + sort chevron
        if (e.RowIndex == -1 && e.ColumnIndex >= 0 && e.Graphics is not null)
        {
            e.Handled = true;
            using (var bg = new SolidBrush(Theme.SurfaceMuted))
                e.Graphics.FillRectangle(bg, e.CellBounds);
            using (var border = new Pen(Theme.Border, 1f))
                e.Graphics.DrawLine(border, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);

            var headerText = Columns[e.ColumnIndex].HeaderText;
            var textRect = new Rectangle(e.CellBounds.X + 10, e.CellBounds.Y, Math.Max(0, e.CellBounds.Width - 26), e.CellBounds.Height);
            TextRenderer.DrawText(e.Graphics, headerText, _fontHeader, textRect, Theme.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            var colName = Columns[e.ColumnIndex].Name;
            if (_sortColumn == colName)
            {
                var cx = e.CellBounds.Right - 14f;
                var cy = e.CellBounds.Top + e.CellBounds.Height / 2f;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var pen = new Pen(Theme.Primary, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (_sortAscending)
                    e.Graphics.DrawLines(pen, new[] { new PointF(cx - 4, cy + 2), new PointF(cx, cy - 2), new PointF(cx + 4, cy + 2) });
                else
                    e.Graphics.DrawLines(pen, new[] { new PointF(cx - 4, cy - 2), new PointF(cx, cy + 2), new PointF(cx + 4, cy - 2) });
            }
            return;
        }

        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.ColumnIndex < 0 || e.Graphics is null)
        {
            base.OnCellPainting(e);
            return;
        }

        var channel = _rows[e.RowIndex];
        // 绘制是逐单元格调用：按行缓存，整行只查一次检测结果/收藏状态。
        if (_paintRowIndex != e.RowIndex || !ReferenceEquals(_paintRowChannel, channel))
        {
            _paintRowIndex = e.RowIndex;
            _paintRowChannel = channel;
            _paintRowResult = ResultProvider?.Invoke(channel);
            _paintRowFavorite = FavoriteProvider?.Invoke(channel) is true;
        }
        var rowResult = _paintRowResult;
        var favorite = _paintRowFavorite;
        var selected = (e.State & DataGridViewElementStates.Selected) != 0;
        var hovered = e.RowIndex == _hoveredRowIndex;
        var rowBg = selected ? Theme.SelectionBg : hovered ? Theme.SurfaceHover : Theme.Surface;

        using (var bgBrush = new SolidBrush(rowBg))
            e.Graphics.FillRectangle(bgBrush, e.CellBounds);

        // Bottom 1px row divider
        using (var divider = new Pen(Theme.Border, 1f))
            e.Graphics.DrawLine(divider, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);

        // Left selection accent bar on first column
        if (selected && e.ColumnIndex == 0)
        {
            using var accent = new SolidBrush(Theme.Primary);
            e.Graphics.FillRectangle(accent, e.CellBounds.Left, e.CellBounds.Top + 6, 3, e.CellBounds.Height - 12);
        }

        var name = Columns[e.ColumnIndex].Name;
        if (name == "Logo")
        {
            e.Handled = true;
            var box = new Rectangle(
                e.CellBounds.X + (e.CellBounds.Width - 32) / 2,
                e.CellBounds.Y + (e.CellBounds.Height - 32) / 2,
                32, 32);
            var img = GetLogo(channel);
            if (img is null || !TryDrawLogoBitmap(e.Graphics, box, img, channel.Logo))
            {
                AppAssets.DrawChannelMonogram(e.Graphics, box, channel.Name);
            }
            return;
        }

        if (name == "Status")
        {
            e.Handled = true;
            DrawStatusPill(e.Graphics, e.CellBounds, rowResult);
            return;
        }

        if (name == "Latency")
        {
            e.Handled = true;
            var (text, color) = rowResult is { IsOnline: true, LatencyMs: > 0 }
                ? ($"{rowResult.LatencyMs} ms",
                    rowResult.LatencyMs < LatencyGoodMs ? Theme.OnlineText
                    : rowResult.LatencyMs <= LatencyFairMs ? Theme.WarningText
                    : Theme.ErrorText)
                : ("-", Theme.SubtleText);
            var rect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y, Math.Max(0, e.CellBounds.Width - 16), e.CellBounds.Height);
            TextRenderer.DrawText(e.Graphics, text, rowResult is { IsOnline: true } ? _fontLatencyOnline : _fontCell,
                rect, color, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            return;
        }

        if (name == "Name")
        {
            e.Handled = true;
            var rect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y, Math.Max(0, e.CellBounds.Width - 14), e.CellBounds.Height);
            if (favorite)
            {
                AppAssets.DrawStar(e.Graphics,
                    new RectangleF(rect.X, rect.Y + (rect.Height - 14) / 2f, 14, 14), Theme.Warning);
                rect.X += 17;
                rect.Width = Math.Max(0, rect.Width - 17);
            }
            TextRenderer.DrawText(e.Graphics, channel.Name, _fontName, rect, Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            return;
        }

        // Country & Category
        e.Handled = true;
        var textValue = name == "Country" ? channel.CountryDisplay : channel.CategoryText;
        var cellRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y, Math.Max(0, e.CellBounds.Width - 14), e.CellBounds.Height);
        TextRenderer.DrawText(e.Graphics, textValue, _fontCell, cellRect, Theme.TextSecondary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    private void DrawStatusPill(Graphics g, Rectangle cellBounds, CheckResult? result)
    {
        var (text, bgColor, fgColor) = result?.Status switch
        {
            CheckStatus.Online => ("在线", Theme.OnlineBg, Theme.OnlineText),
            CheckStatus.Timeout => ("超时", Theme.WarningBg, Theme.WarningText),
            CheckStatus.HttpError => ($"HTTP {result.HttpCode}", Theme.ErrorBg, Theme.ErrorText),
            CheckStatus.InvalidContent => ("内容无效", Theme.ErrorBg, Theme.ErrorText),
            CheckStatus.NetworkError => ("网络错误", Theme.ErrorBg, Theme.ErrorText),
            CheckStatus.InvalidUrl => ("地址无效", Theme.ErrorBg, Theme.ErrorText),
            _ => ("未检测", Theme.NeutralBg, Theme.NeutralText)
        };

        var measuredWidth = StatusPillWidths.GetOrAdd(text, t => TextRenderer.MeasureText(t, _fontStatus).Width);
        var pillW = Math.Min(cellBounds.Width - 12, Math.Max(56, measuredWidth + 22));
        var pillH = 22;
        var pillRect = new Rectangle(
            cellBounds.X + 8,
            cellBounds.Y + (cellBounds.Height - pillH) / 2,
            pillW,
            pillH);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.RoundedRect(pillRect, 11);
        using var bg = new SolidBrush(bgColor);
        using var fg = new SolidBrush(fgColor);
        g.FillPath(bg, path);

        // Status dot
        g.FillEllipse(fg, pillRect.X + 8, pillRect.Y + (pillH - 6) / 2f, 6, 6);

        var textRect = new Rectangle(pillRect.X + 16, pillRect.Y, Math.Max(0, pillRect.Width - 20), pillH);
        TextRenderer.DrawText(g, text, _fontStatus, textRect, fgColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    protected override void OnCellDoubleClick(DataGridViewCellEventArgs e)
    {
        base.OnCellDoubleClick(e);
        if (e.RowIndex >= 0 && e.RowIndex < _rows.Count)
            ChannelActivated?.Invoke(this, _rows[e.RowIndex]);
    }

    /// <summary>Enter 播放当前选中频道（DataGridView 默认 Enter 是移到下一行，这里改为与双击一致）。</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Enter
            && CurrentCell is { RowIndex: >= 0 }
            && CurrentCell.RowIndex < _rows.Count)
        {
            ChannelActivated?.Invoke(this, _rows[CurrentCell.RowIndex]);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnColumnHeaderMouseClick(DataGridViewCellMouseEventArgs e)
    {
        base.OnColumnHeaderMouseClick(e);
        if (e.ColumnIndex < 0 || e.ColumnIndex >= Columns.Count)
            return;
        var name = Columns[e.ColumnIndex].Name;
        if (name == "Logo")
            return;
        if (_sortColumn == name)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = name;
            _sortAscending = true;
        }
        InvalidateColumn(e.ColumnIndex);
        SortRequested?.Invoke(this, new GridSortRequest(_sortColumn, _sortAscending));
    }

    private Image? GetLogo(Channel channel)
    {
        var url = channel.Logo;
        if (string.IsNullOrWhiteSpace(url))
            return null;

        lock (_logos)
        {
            if (_logos.TryGetValue(url, out var image))
                return image;
        }

        var lazy = _pending.GetOrAdd(url, key => new Lazy<Task<Image?>>(
            () => LoadLogoAsync(key),
            LazyThreadSafetyMode.ExecutionAndPublication));

        _ = lazy.Value.ContinueWith(task =>
        {
            var loaded = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            _pending.TryRemove(url, out _);
            if (IsDisposed || !IsHandleCreated)
            {
                loaded?.Dispose();
                return;
            }
            BeginInvoke(() =>
            {
                CacheLogoOnUiThread(url, loaded);
                ScheduleLogoInvalidate();
            });
        }, TaskScheduler.Default);

        return null;
    }

    private void CacheLogoOnUiThread(string url, Image? image)
    {
        lock (_logos)
        {
            if (_logos.ContainsKey(url))
            {
                DeferDisposeLogo(image);
                return;
            }
            if (_logoLru.Count >= MaxCachedLogos && _logoLru.First is { } oldest)
            {
                _logoLru.RemoveFirst();
                if (_logos.Remove(oldest.Value, out var evicted))
                    DeferDisposeLogo(evicted);
            }
            _logos[url] = image;
            _logoLru.AddLast(url);
        }
    }

    /// <summary>延迟释放被淘汰/重复的台标图，避免与进行中的绘制产生 use-after-dispose。</summary>
    private void DeferDisposeLogo(Image? image)
    {
        if (image is null)
            return;
        lock (_evictedLogos)
            _evictedLogos.Add(image);
        // 重置计时：连续换图时只在最后一张之后统一释放。
        _evictedDisposeTimer.Stop();
        _evictedDisposeTimer.Start();
    }

    private bool TryDrawLogoBitmap(Graphics g, Rectangle box, Image img, string? logoUrl)
    {
        try
        {
            int width = img.Width;
            int height = img.Height;
            if (width <= 0 || height <= 0)
                return false;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.RoundedRect(box, 7);
            using var frameBg = new SolidBrush(Theme.SurfaceMuted);
            using var frameBorder = new Pen(Theme.Border, 1f);
            g.FillPath(frameBg, path);
            g.DrawPath(frameBorder, path);

            var scale = Math.Min(26f / width, 26f / height);
            var dw = Math.Max(1, (int)Math.Round(width * scale));
            var dh = Math.Max(1, (int)Math.Round(height * scale));
            var dest = new Rectangle(box.X + (box.Width - dw) / 2, box.Y + (box.Height - dh) / 2, dw, dh);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(img, dest);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException or InvalidOperationException)
        {
            if (!string.IsNullOrWhiteSpace(logoUrl))
            {
                lock (_logos)
                    _logos.Remove(logoUrl);
            }
            return false;
        }
    }

    private void DisposeEvictedLogos()
    {
        _evictedDisposeTimer.Stop();
        if (_paintingDepth > 0)
        {
            _evictedDisposeTimer.Start();
            return;
        }
        List<Image> toDispose;
        lock (_evictedLogos)
        {
            if (_evictedLogos.Count == 0)
                return;
            toDispose = new List<Image>(_evictedLogos);
            _evictedLogos.Clear();
        }
        foreach (var img in toDispose)
        {
            try { img.Dispose(); } catch { }
        }
    }

    private void ScheduleLogoInvalidate()
    {
        _logoInvalidateDirty = true;
        if (!_logoInvalidateTimer.Enabled)
            _logoInvalidateTimer.Start();
    }

    private static async Task<Image?> LoadLogoAsync(string url)
    {
        var cached = await Task.Run(() => LogoStore.LoadThumbnail(url, 48)).ConfigureAwait(false);
        return cached ?? await LogoStore.DownloadThumbnailAsync(url, 48).ConfigureAwait(false);
    }

    private void BuildEmptyState()
    {
        _emptyState.Size = new Size(380, 210);
        _emptyState.BackColor = Theme.Surface;
        _emptyState.Visible = false;
        Theme.EnableDoubleBuffering(_emptyState);

        var iconPanel = new Panel
        {
            Size = new Size(56, 56),
            Location = new Point(162, 12),
            BackColor = Theme.Surface
        };
        iconPanel.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.RoundedRect(new Rectangle(0, 0, 55, 55), 14);
            using var bg = new SolidBrush(Theme.PrimarySoft);
            e.Graphics.FillPath(bg, path);
            AppAssets.DrawIcon(e.Graphics, VectorIconKind.Tv, new RectangleF(13, 13, 30, 30), Theme.Primary, 1.8f);
        };

        _emptyTitle.Location = new Point(16, 78);
        _emptyTitle.Size = new Size(348, 26);
        _emptyTitle.TextAlign = ContentAlignment.MiddleCenter;
        _emptyTitle.Font = Theme.Font(10.5f, FontStyle.Bold);
        _emptyTitle.ForeColor = Theme.Text;

        _emptyHint.Location = new Point(16, 106);
        _emptyHint.Size = new Size(348, 42);
        _emptyHint.TextAlign = ContentAlignment.TopCenter;
        _emptyHint.Font = Theme.Font(9);
        _emptyHint.ForeColor = Theme.Muted;

        _emptyAction.Text = "显示全部频道";
        _emptyAction.Size = new Size(136, 34);
        _emptyAction.Location = new Point(122, 156);
        _emptyAction.FlatStyle = FlatStyle.Flat;
        _emptyAction.BackColor = Theme.Primary;
        _emptyAction.ForeColor = Theme.OnAccentText;
        _emptyAction.Font = Theme.Font(9, FontStyle.Bold);
        _emptyAction.Cursor = Cursors.Hand;
        _emptyAction.FlatAppearance.BorderSize = 0;
        _emptyAction.FlatAppearance.MouseOverBackColor = Theme.PrimaryHover;
        _emptyAction.Click += (_, _) =>
        {
            if (_emptyActionIsRetry)
                RetryRequested?.Invoke(this, EventArgs.Empty);
            else
                ShowAllRequested?.Invoke(this, EventArgs.Empty);
        };

        _emptyState.Controls.Add(iconPanel);
        _emptyState.Controls.Add(_emptyTitle);
        _emptyState.Controls.Add(_emptyHint);
        _emptyState.Controls.Add(_emptyAction);
        Controls.Add(_emptyState);
    }

    private void CenterEmptyState()
    {
        if (_emptyState.IsDisposed)
            return;
        _emptyState.Location = new Point(
            Math.Max(0, (Width - _emptyState.Width) / 2),
            Math.Max(ColumnHeadersHeight + 8, (Height - _emptyState.Height) / 2));
    }

    private void CopyCurrent(string kind)
    {
        var channel = CurrentChannel();
        if (channel is null)
            return;
        var text = kind == "url" ? channel.Url : channel.Name;
        Clipboard.SetText(text);
    }

    private void OpenCurrentInBrowser()
    {
        var channel = CurrentChannel();
        if (channel is null || string.IsNullOrWhiteSpace(channel.Url))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(channel.Url)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 浏览器不可用时忽略。
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _logoInvalidateTimer.Dispose();
            _evictedDisposeTimer.Dispose();
            lock (_evictedLogos)
            {
                foreach (var img in _evictedLogos)
                    img?.Dispose();
                _evictedLogos.Clear();
            }
            lock (_logos)
            {
                foreach (var img in _logos.Values)
                    img?.Dispose();
                _logos.Clear();
                _logoLru.Clear();
            }
        }
        base.Dispose(disposing);
    }
}
