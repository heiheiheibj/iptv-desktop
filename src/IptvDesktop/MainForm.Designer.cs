using System.Drawing.Drawing2D;
using System.Reflection;
using IptvDesktop.Controls;
using IptvDesktop.UI;

namespace IptvDesktop;

public partial class MainForm
{
    private Panel _header = null!;
    private ActionButton _btnRefresh = null!;
    private ActionButton _btnCheck = null!;
    private ActionButton _btnStop = null!;
    private ActionButton _btnSummary = null!;
    private ActionButton _btnTheme = null!;
    private ActionButton _btnScheduledRecord = null!;
    private ActionButton _btnFavorites = null!;
    private ActionButton _btnRecent = null!;
    private ActionButton _btnImport = null!;
    private ActionButton _btnOther = null!;
    private ActionButton _btnTranslationSettings = null!;
    private Label _channelCountBadge = null!;
    private Label _statusLabel = null!;
    private PillProgressBar _progress = null!;
    private NumericUpDown _numericConcurrency = null!;
    private NumericUpDown _numericTimeout = null!;

    private SplitContainer _outer = null!;
    private SplitContainer _content = null!;
    private FilterPanel _filterPanel = null!;
    private ChannelGrid _grid = null!;
    private PlayerPanel _playerPanel = null!;

    private void InitializeComponent()
    {
        SuspendLayout();

        Icon = AppAssets.AppIcon;

        _header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 58,
            BackColor = Theme.Surface,
            Padding = new Padding(14, 10, 14, 10)
        };
        Theme.EnableDoubleBuffering(_header);
        _header.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        };

        var headerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Theme.Surface
        };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // 0: Brand
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // 1: Actions & settings
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); // 2: Status & progress

        // Brand area
        var brandFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 1, 16, 0)
        };

        var logoBox = new PictureBox
        {
            Image = AppAssets.AppBadge32,
            Size = new Size(32, 32),
            SizeMode = PictureBoxSizeMode.Zoom,
            Margin = new Padding(0, 2, 10, 0)
        };
        var titleStack = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Theme.Surface,
            Margin = new Padding(0)
        };
        var appTitle = new Label
        {
            Text = "IPTV 直播选台",
            AutoSize = true,
            Font = Theme.Font(10.5f, FontStyle.Bold),
            ForeColor = Theme.Text,
            Margin = new Padding(0)
        };
        _channelCountBadge = new Label
        {
            Text = "初始化中…",
            AutoSize = true,
            Font = Theme.Font(8),
            ForeColor = Theme.Muted,
            Margin = new Padding(0)
        };
        titleStack.Controls.Add(appTitle);
        titleStack.Controls.Add(_channelCountBadge);
        brandFlow.Controls.Add(logoBox);
        brandFlow.Controls.Add(titleStack);

        // Actions & settings area
        var actionsFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 2, 12, 0)
        };

        _btnRefresh = new ActionButton("更新片源", VectorIconKind.Refresh, Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft) { Visible = false };
        _btnCheck = new ActionButton("测活", VectorIconKind.Check, Theme.Online, Theme.OnAccentText, Theme.OnlineHover, Theme.Online);
        _btnStop = new ActionButton("停止", VectorIconKind.Stop, Theme.ErrorBg, Theme.ErrorText, Theme.ErrorHover, Theme.ErrorBg) { Enabled = false };
        _btnSummary = new ActionButton("分类统计", VectorIconKind.Summary, Theme.SurfaceMuted, Theme.TextSecondary, Theme.SurfaceHover, Theme.Border) { Visible = false };
        _btnTheme = new ActionButton("皮肤", VectorIconKind.Palette, Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft) { Visible = false };
        _btnScheduledRecord = new ActionButton("定时录制", VectorIconKind.Gauge, Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft);
        _btnFavorites = new ActionButton("收藏", VectorIconKind.Star, Theme.SurfaceMuted, Theme.WarningText, Theme.SurfaceHover, Theme.Border);
        _btnRecent = new ActionButton("最近", VectorIconKind.Tv, Theme.SurfaceMuted, Theme.TextSecondary, Theme.SurfaceHover, Theme.Border);
        _btnImport = new ActionButton("片源管理", VectorIconKind.Refresh, Theme.SurfaceMuted, Theme.TextSecondary, Theme.SurfaceHover, Theme.Border);
        _btnOther = new ActionButton("其它", VectorIconKind.Gauge, Theme.SurfaceMuted, Theme.TextSecondary, Theme.SurfaceHover, Theme.Border);
        _btnTranslationSettings = new ActionButton("翻译设置", VectorIconKind.Subtitles, Theme.PrimarySoft, Theme.Primary, Theme.SelectionBg, Theme.PrimarySoft);

        _numericConcurrency = new NumericUpDown
        {
            Minimum = 4, Maximum = 64, Value = 16, Width = 46,
            Font = Theme.Font(9, FontStyle.Bold),
            BorderStyle = BorderStyle.None,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            TextAlign = HorizontalAlignment.Center
        };
        _numericTimeout = new NumericUpDown
        {
            Minimum = 1, Maximum = 60, Value = 6, Width = 42,
            Font = Theme.Font(9, FontStyle.Bold),
            BorderStyle = BorderStyle.None,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            TextAlign = HorizontalAlignment.Center
        };

        actionsFlow.Controls.Add(_btnRefresh);
        actionsFlow.Controls.Add(_btnCheck);
        actionsFlow.Controls.Add(_btnStop);
        actionsFlow.Controls.Add(_btnSummary);
        actionsFlow.Controls.Add(_btnTheme);
        actionsFlow.Controls.Add(_btnScheduledRecord);
        actionsFlow.Controls.Add(_btnFavorites);
        actionsFlow.Controls.Add(_btnRecent);
        actionsFlow.Controls.Add(_btnImport);
        actionsFlow.Controls.Add(_btnTranslationSettings);
        actionsFlow.Controls.Add(_btnOther);
        // 并发/超时对普通用户过于技术化，固定用默认值（16 路 / 6 秒），控件保留供代码读取默认值。

        // Status & progress area (right-aligned)
        var statusArea = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Surface,
            Margin = new Padding(8, 0, 0, 0)
        };
        statusArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        statusArea.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        statusArea.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));

        _statusLabel = new Label
        {
            Text = "准备中…",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomRight,
            Font = Theme.Font(8.5f),
            ForeColor = Theme.TextSecondary,
            AutoEllipsis = true
        };
        _progress = new PillProgressBar
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(60, 3, 0, 2)
        };
        statusArea.Controls.Add(_statusLabel, 0, 0);
        statusArea.Controls.Add(_progress, 0, 1);

        headerLayout.Controls.Add(brandFlow, 0, 0);
        headerLayout.Controls.Add(actionsFlow, 1, 0);
        headerLayout.Controls.Add(statusArea, 2, 0);
        _header.Controls.Add(headerLayout);

        // 窗口较窄时将操作按钮移至第二行，保留状态和进度的显示空间。
        headerLayout.RowCount = 2;
        headerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bool reflowing = false;
        void ReflowHeader(object sender, EventArgs args)
        {
            if (reflowing || !headerLayout.Visible || headerLayout.ClientSize.Width <= 0) return;
            reflowing = true;
            headerLayout.SuspendLayout();
            try
            {
                var width = headerLayout.ClientSize.Width;
                var buttons = actionsFlow.Controls.Cast<Control>().Where(c => c.Visible).ToArray();
                var desired = buttons.Sum(c => c.Width + c.Margin.Horizontal);
                var compact = brandFlow.PreferredSize.Width + brandFlow.Margin.Horizontal +
                    desired + actionsFlow.Margin.Horizontal + LogicalToDeviceUnits(168) > width;
                if (compact != (headerLayout.GetRow(actionsFlow) == 1))
                {
                    headerLayout.SetCellPosition(actionsFlow, compact ? new(0, 1) : new(1, 0));
                    headerLayout.SetColumnSpan(actionsFlow, compact ? 3 : 1);
                    headerLayout.SetCellPosition(statusArea, compact ? new(1, 0) : new(2, 0));
                    headerLayout.SetColumnSpan(statusArea, compact ? 2 : 1);
                }
                actionsFlow.WrapContents = compact;
                actionsFlow.MaximumSize = compact ? new Size(Math.Max(1, width - actionsFlow.Margin.Horizontal), 0) : Size.Empty;
                var rowHeight = Math.Max(brandFlow.PreferredSize.Height + brandFlow.Margin.Vertical, LogicalToDeviceUnits(38));
                var actionsHeight = actionsFlow.PreferredSize.Height + actionsFlow.Margin.Vertical;
                var topHeight = compact ? rowHeight : Math.Max(rowHeight, actionsHeight);
                headerLayout.RowStyles[0].Height = topHeight;
                _header.Height = _header.Padding.Vertical + topHeight + (compact ? actionsHeight : 0);
            }
            finally
            {
                headerLayout.ResumeLayout(true);
                reflowing = false;
            }
        }
        headerLayout.SizeChanged += ReflowHeader;
        headerLayout.VisibleChanged += ReflowHeader;
        brandFlow.SizeChanged += ReflowHeader;
        _btnOther.SizeChanged += ReflowHeader;

        // Split layout
        _outer = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            BackColor = Theme.Border,
            SplitterWidth = 4
        };
        _outer.Panel1.BackColor = Theme.Surface;
        _outer.Panel2.BackColor = Theme.Background;

        _filterPanel = new FilterPanel();
        _outer.Panel1.Controls.Add(_filterPanel);

        _content = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            BackColor = Theme.Border,
            SplitterWidth = 5
        };
        _content.Panel1.BackColor = Theme.Surface;
        _content.Panel2.BackColor = Theme.Background;
        _content.Panel2.Padding = new Padding(10);

        _grid = new ChannelGrid();
        _content.Panel1.Controls.Add(_grid);

        var playerFrame = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Player,
            Padding = new Padding(1)
        };
        _playerPanel = new PlayerPanel();
        playerFrame.Controls.Add(_playerPanel);
        _content.Panel2.Controls.Add(playerFrame);

        _outer.Panel2.Controls.Add(_content);

        Controls.Add(_outer);
        Controls.Add(_header);

        MinimumSize = new Size(1200, 720);
        ClientSize = new Size(1460, 880);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Background;
        Text = $"IPTV 直播选台 v{Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0"} · 片源分类 / 测活 / 播放 · lllwwwycyc@gmail.com";
        ResumeLayout(false);
    }

    private static Control MakeDivider()
    {
        var sep = new Panel
        {
            Width = 1,
            Height = 22,
            BackColor = Theme.Border,
            Margin = new Padding(6, 6, 10, 0)
        };
        return sep;
    }

    private static Control MakeNumericPill(string labelText, NumericUpDown numeric, int width)
    {
        var pill = new Panel
        {
            AutoSize = false,
            Width = width,
            Height = 34,
            BackColor = Theme.SurfaceMuted,
            Padding = new Padding(10, 6, 6, 4),
            Margin = new Padding(0, 0, 8, 0)
        };
        pill.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.RoundedRect(new Rectangle(0, 0, pill.Width - 1, pill.Height - 1), 8);
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawPath(pen, path);
        };

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.SurfaceMuted,
            Margin = new Padding(0)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, numeric.Width + 2));

        var label = new Label
        {
            Text = labelText,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.Font(8.5f, FontStyle.Bold),
            ForeColor = Theme.Muted,
            Margin = new Padding(0)
        };
        numeric.Dock = DockStyle.Fill;
        numeric.Margin = new Padding(0, 2, 0, 0);
        row.Controls.Add(label, 0, 0);
        row.Controls.Add(numeric, 1, 0);
        pill.Controls.Add(row);
        return pill;
    }

    private sealed class ActionButton : Control, Theme.IThemeAware
    {
        private readonly VectorIconKind _icon;
        private Color _bg;
        private Color _fg;
        private Color _hoverBg;
        private Color _borderColor;
        private bool _hovered;
        private bool _pressed;

        public ActionButton(string text, VectorIconKind icon, Color bg, Color fg, Color hoverBg, Color borderColor)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Text = text;
            _icon = icon;
            _bg = bg;
            _fg = fg;
            _hoverBg = hoverBg;
            _borderColor = borderColor;
            Font = Theme.Font(9, FontStyle.Bold);
            Cursor = Cursors.Hand;
            Height = 34;
            Width = TextRenderer.MeasureText(text, Font).Width + 40;
            Margin = new Padding(0, 0, 8, 0);
            TabStop = true;
            AccessibleName = text;
            AccessibleRole = AccessibleRole.PushButton;
        }

        public void ApplyTheme(ThemePalette previous, ThemePalette current)
        {
            _bg = Theme.MapColor(_bg, previous, current);
            _fg = Theme.MapColor(_fg, previous, current);
            _hoverBg = Theme.MapColor(_hoverBg, previous, current);
            _borderColor = Theme.MapColor(_borderColor, previous, current);
            Invalidate();
        }

        public void SetDisplay(string text, Color bg, Color fg, Color hoverBg, Color borderColor)
        {
            Text = text;
            AccessibleName = text;
            _bg = bg;
            _fg = fg;
            _hoverBg = hoverBg;
            _borderColor = borderColor;
            Width = TextRenderer.MeasureText(text, Font).Width + 40;
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Enabled && e.KeyCode is Keys.Enter or Keys.Space)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                OnClick(EventArgs.Empty);
            }
        }

        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; _pressed = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? Theme.Surface);

            var bg = !Enabled ? Theme.NeutralBg : _pressed ? _hoverBg : _hovered ? _hoverBg : _bg;
            var fg = !Enabled ? Theme.SubtleText : _fg;
            var border = !Enabled ? Theme.Border : _borderColor;

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = Theme.RoundedRect(rect, 8);
            using var bgBrush = new SolidBrush(bg);
            using var pen = new Pen(border, 1f);
            g.FillPath(bgBrush, path);
            if (_bg != Theme.Online || !Enabled)
                g.DrawPath(pen, path);
            if (Focused && Enabled)
            {
                using var focusPen = new Pen(Theme.Primary, 2f);
                g.DrawPath(focusPen, path);
            }

            AppAssets.DrawIcon(g, _icon, new RectangleF(11, (Height - 14) / 2f, 14, 14), fg, 1.7f);
            var textRect = new Rectangle(29, 0, Math.Max(0, Width - 35), Height);
            TextRenderer.DrawText(g, Text, Font, textRect, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }
    }

    private sealed class PillProgressBar : Control
    {
        private int _value;
        public int Value
        {
            get => _value;
            set
            {
                var clamped = Math.Clamp(value, 0, 100);
                if (clamped == _value) return;
                _value = clamped;
                Invalidate();
            }
        }

        public PillProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            var h = 7;
            var y = (Height - h) / 2;
            var track = new Rectangle(0, y, Math.Max(10, Width - 1), h);
            using (var trackPath = Theme.RoundedRect(track, 3))
            using (var trackBrush = new SolidBrush(Theme.Border))
                g.FillPath(trackBrush, trackPath);

            if (_value > 0)
            {
                var fillW = Math.Max(h, (int)Math.Round(track.Width * (_value / 100f)));
                var fillRect = new Rectangle(0, y, Math.Min(track.Width, fillW), h);
                using var fillPath = Theme.RoundedRect(fillRect, 3);
                using var fillBrush = new LinearGradientBrush(
                    new Point(0, y), new Point(track.Right, y),
                    Theme.Primary, Theme.Accent);
                g.FillPath(fillBrush, fillPath);
            }
        }
    }
}
