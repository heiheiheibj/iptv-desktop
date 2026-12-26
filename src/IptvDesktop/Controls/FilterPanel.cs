using System.Drawing.Drawing2D;
using System.Globalization;
using IptvDesktop.UI;

namespace IptvDesktop.Controls;

public sealed class FilterCriteria
{
    public string Query { get; set; } = string.Empty;
    public bool IgnoreCountries { get; set; }
    /// <summary>收藏夹模式：列出收藏夹全部内容，跳过所有筛选条件（仅保留排序与行数上限）。</summary>
    public bool IgnoreAllFilters { get; set; }
    public HashSet<string> Countries { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Categories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Languages { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>检测状态过滤：全部 / 未检测 / 在线 / 离线（含超时、404 等）。</summary>
    public string StatusFilter { get; set; } = "全部";
    /// <summary>延迟下限（毫秒，含）；null 表示不限。</summary>
    public long? LatencyMin { get; set; }
    /// <summary>延迟上限（毫秒，含）；null 表示不限。</summary>
    public long? LatencyMax { get; set; }
    public bool OnlyOnline { get; set; }
    public bool OnlyCustomImported { get; set; }
    public bool SortByLatency { get; set; }
    /// <summary>默认列表排序时，将已检测在线且低延迟/低卡顿惩罚的频道排在同区域前列。</summary>
    public bool PrioritizeOnline { get; set; } = true;
}

public sealed class FilterPanel : UserControl
{
    private const string DefaultCountry = "中国大陆地区";
    private static readonly StringComparer Pinyin = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), true);

    private static int CountryPriority(string country) => country switch
    {
        DefaultCountry or "中国大陆" or "中国" => 0,
        "中国香港" or "香港" => 1,
        "中国澳门" or "澳门" => 2,
        "中国台湾" or "台湾" => 3,
        "美国" => 4,
        "日本" => 5,
        "韩国" => 6,
        "英国" => 7,
        "法国" => 8,
        "俄罗斯" => 9,
        _ => 10
    };

    private readonly TextBox _search = new();
    private readonly Button _clearSearch = new();
    private readonly CheckedListBox _countries = new();
    private readonly CheckedListBox _categories = new();
    private readonly CheckedListBox _languages = new();
    private readonly Label _countryHeader = new();
    private readonly Label _categoryHeader = new();
    private readonly Label _languageHeader = new();
    private readonly Button[] _statusPills;
    private readonly ComboBox _latency = new();
    private readonly CheckBox _onlyOnline = new();
    private readonly CheckBox _sortByLatency = new();
    private readonly System.Windows.Forms.Timer _debounce = new();

    private string _selectedStatus = "全部";
    private bool _defaultCountryApplied;
    private bool _suppressEvents;
    private bool _searchFocused;

    public event EventHandler? Changed;

    public FilterPanel()
    {
        Theme.EnableDoubleBuffering(this);
        BackColor = Theme.Surface;
        Padding = new Padding(14, 12, 14, 12);
        Dock = DockStyle.Fill;

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 12,
            BackColor = Theme.Surface,
            Padding = new Padding(0)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));  // 0: Search label
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));  // 1: Search box
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));  // 2: Country label
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 36));   // 3: Country list
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));  // 4: Category label
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 34));   // 5: Category list
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));  // 6: Language label
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 30));   // 7: Language list
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));  // 8: Status pills
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));  // 9: Latency combo
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));  // 10: Checkboxes
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));  // 11: Reset button

        table.Controls.Add(SectionLabel("搜索频道 / 国家 / 分类"), 0, 0);
        table.Controls.Add(BuildSearchBox(), 0, 1);

        _countryHeader = SectionLabel("国家 / 地区");
        table.Controls.Add(_countryHeader, 0, 2);
        table.Controls.Add(WrapListCard(_countries), 0, 3);

        _categoryHeader = SectionLabel("频道分类");
        table.Controls.Add(_categoryHeader, 0, 4);
        table.Controls.Add(WrapListCard(_categories), 0, 5);

        _languageHeader = SectionLabel("语言");
        table.Controls.Add(_languageHeader, 0, 6);
        table.Controls.Add(WrapListCard(_languages), 0, 7);

        var statusOptions = new[] { "全部", "在线", "未检测", "离线" };
        _statusPills = new Button[statusOptions.Length];
        table.Controls.Add(BuildStatusPillRow(statusOptions), 0, 8);

        ConfigureCombo(_latency, new object[]
        {
            "全部",
            "100ms以内",
            "300ms以内",
            "500ms以内",
            "1000ms以内",
            "2000ms以内",
            "2000ms以上"
        });
        table.Controls.Add(BuildLatencyRow(), 0, 9);

        var options = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Surface,
            Padding = new Padding(0, 4, 0, 0)
        };
        _onlyOnline.Text = "只看在线";
        _onlyOnline.Checked = false;
        _onlyOnline.AutoSize = true;
        _onlyOnline.Font = Theme.Font(9);
        _onlyOnline.ForeColor = Theme.TextSecondary;
        _onlyOnline.Cursor = Cursors.Hand;
        _onlyOnline.Margin = new Padding(0, 2, 14, 0);
        _onlyOnline.CheckedChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            if (_onlyOnline.Checked && _selectedStatus != "在线")
                SelectStatusPill("在线", raiseChange: false);
            else if (!_onlyOnline.Checked && _selectedStatus == "在线")
                SelectStatusPill("全部", raiseChange: false);
            ScheduleChange();
        };

        _sortByLatency.Text = "按延迟排序";
        _sortByLatency.AutoSize = true;
        _sortByLatency.Font = Theme.Font(9);
        _sortByLatency.ForeColor = Theme.TextSecondary;
        _sortByLatency.Cursor = Cursors.Hand;
        _sortByLatency.Margin = new Padding(0, 2, 0, 0);
        _sortByLatency.CheckedChanged += (_, _) =>
        {
            if (!_suppressEvents)
                ScheduleChange();
        };
        options.Controls.Add(_onlyOnline);
        options.Controls.Add(_sortByLatency);
        table.Controls.Add(options, 0, 10);

        table.Controls.Add(BuildResetButton(), 0, 11);

        _debounce.Interval = 220;
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Changed?.Invoke(this, EventArgs.Empty);
        };

        _latency.SelectedIndexChanged += (_, _) =>
        {
            if (!_suppressEvents)
                ScheduleChange();
        };

        UpdateStatusPillStyles();
        Controls.Add(table);
    }

    public FilterCriteria GetCriteria()
    {
        var criteria = new FilterCriteria
        {
            Query = _search.Text.Trim(),
            StatusFilter = _selectedStatus,
            OnlyOnline = _onlyOnline.Checked,
            SortByLatency = _sortByLatency.Checked
        };
        switch (_latency.SelectedIndex)
        {
            case 1: criteria.LatencyMin = 0; criteria.LatencyMax = 100; break;
            case 2: criteria.LatencyMin = 0; criteria.LatencyMax = 300; break;
            case 3: criteria.LatencyMin = 0; criteria.LatencyMax = 500; break;
            case 4: criteria.LatencyMin = 0; criteria.LatencyMax = 1000; break;
            case 5: criteria.LatencyMin = 0; criteria.LatencyMax = 2000; break;
            case 6: criteria.LatencyMin = 2001; criteria.LatencyMax = null; break;
        }
        AddChecked(_countries, criteria.Countries);
        AddChecked(_categories, criteria.Categories);
        AddChecked(_languages, criteria.Languages);
        return criteria;
    }

    public void SetOptions(IEnumerable<string> countries, IEnumerable<string> categories, IEnumerable<string> languages)
    {
        _suppressEvents = true;
        try
        {
            Fill(_countries, countries, CountryPriority);
            if (!_defaultCountryApplied)
            {
                var index = FindItemIndex(_countries, DefaultCountry);
                if (index >= 0)
                {
                    _countries.SetItemChecked(index, true);
                    _defaultCountryApplied = true;
                }
            }
            Fill(_categories, categories.Select(Models.CategoryTranslator.Translate));
            Fill(_languages, languages);
            UpdateSectionHeaders();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    /// <summary>统计卡片点击后回填筛选：清空其它项，仅选中指定维度值。</summary>
    public void ApplyStatisticsFilter(string dimension, string value)
    {
        var list = dimension switch
        {
            "country" => _countries,
            "category" => _categories,
            "language" => _languages,
            _ => null
        };
        if (list is null)
            return;
        _suppressEvents = true;
        try
        {
            foreach (var target in new[] { _countries, _categories, _languages })
            {
                for (var i = 0; i < target.Items.Count; i++)
                    target.SetItemChecked(i, false);
            }
            var index = FindItemIndex(list, value);
            if (index >= 0)
                list.SetItemChecked(index, true);
            _search.Clear();
            _latency.SelectedIndex = 0;
            SetStatusFilter("全部", notify: false);
        }
        finally
        {
            _suppressEvents = false;
        }
        ScheduleChange();
    }

    /// <summary>聚焦搜索框（Ctrl+F）。</summary>
    public void FocusSearch()
    {
        _search.Focus();
        _search.SelectAll();
    }

    public void SetStatusFilter(string status, bool notify = true)
    {
        _suppressEvents = true;
        try
        {
            SelectStatusPill(status, raiseChange: false);
            _onlyOnline.Checked = string.Equals(status, "在线", StringComparison.Ordinal);
        }
        finally
        {
            _suppressEvents = false;
        }
        if (notify)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _debounce.Stop();
        _suppressEvents = true;
        try
        {
            _search.Clear();
            _clearSearch.Visible = false;
            foreach (var list in new[] { _countries, _categories, _languages })
            {
                list.BeginUpdate();
                foreach (var index in list.CheckedIndices.Cast<int>().ToArray())
                    list.SetItemChecked(index, false);
                list.EndUpdate();
            }
            _onlyOnline.Checked = false;
            _sortByLatency.Checked = false;
            SelectStatusPill("全部", raiseChange: false);
            _latency.SelectedIndex = 0;
            UpdateSectionHeaders();
        }
        finally
        {
            _suppressEvents = false;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private Control BuildSearchBox()
    {
        var host = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.SurfaceMuted,
            Margin = new Padding(0, 2, 0, 2),
            Padding = new Padding(30, 7, 28, 6)
        };
        Theme.EnableDoubleBuffering(host);

        host.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, host.Width - 1, host.Height - 1);
            using var path = Theme.RoundedRect(rect, 8);
            using var bg = new SolidBrush(_searchFocused ? Theme.Surface : Theme.SurfaceMuted);
            using var border = new Pen(_searchFocused ? Theme.Primary : Theme.Border, _searchFocused ? 1.5f : 1f);
            e.Graphics.FillPath(bg, path);
            e.Graphics.DrawPath(border, path);
            AppAssets.DrawIcon(e.Graphics, VectorIconKind.Search, new RectangleF(9, (host.Height - 14) / 2f, 14, 14),
                _searchFocused ? Theme.Primary : Theme.Muted, 1.6f);
        };

        _search.Dock = DockStyle.Fill;
        _search.BorderStyle = BorderStyle.None;
        _search.BackColor = Theme.SurfaceMuted;
        _search.ForeColor = Theme.Text;
        _search.Font = Theme.Font(9.5f);
        // 内置 PlaceholderText 用系统灰，切到暗色皮肤后几乎不可见：改为自绘占位提示，实时取 Theme.Muted。
        const string placeholder = "搜索 CCTV、News、日语…";
        _search.Paint += (_, e) =>
        {
            if (_search.TextLength > 0)
                return;
            TextRenderer.DrawText(e.Graphics, placeholder, _search.Font, _search.ClientRectangle,
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        _search.GotFocus += (_, _) =>
        {
            _searchFocused = true;
            _search.BackColor = Theme.Surface;
            _clearSearch.BackColor = Theme.Surface;
            host.Invalidate();
        };
        _search.LostFocus += (_, _) =>
        {
            _searchFocused = false;
            _search.BackColor = Theme.SurfaceMuted;
            _clearSearch.BackColor = Theme.SurfaceMuted;
            host.Invalidate();
        };
        _search.TextChanged += (_, _) =>
        {
            _clearSearch.Visible = _search.TextLength > 0;
            if (!_suppressEvents)
                ScheduleChange();
        };

        _clearSearch.Text = "×";
        _clearSearch.Dock = DockStyle.Right;
        _clearSearch.Width = 24;
        _clearSearch.FlatStyle = FlatStyle.Flat;
        _clearSearch.FlatAppearance.BorderSize = 0;
        _clearSearch.FlatAppearance.MouseOverBackColor = Theme.SurfaceHover;
        _clearSearch.BackColor = Theme.SurfaceMuted;
        _clearSearch.ForeColor = Theme.Muted;
        _clearSearch.Font = Theme.Font(10, FontStyle.Bold);
        _clearSearch.Cursor = Cursors.Hand;
        _clearSearch.Visible = false;
        _clearSearch.Click += (_, _) =>
        {
            _search.Clear();
            _search.Focus();
        };

        host.Controls.Add(_search);
        host.Controls.Add(_clearSearch);
        return host;
    }

    private Control WrapListCard(CheckedListBox list)
    {
        list.Dock = DockStyle.Fill;
        list.BorderStyle = BorderStyle.None;
        list.Font = Theme.Font(9);
        list.CheckOnClick = true;
        list.IntegralHeight = false;
        list.BackColor = Theme.SurfaceMuted;
        list.ForeColor = Theme.Text;
        list.ItemCheck += (_, e) =>
        {
            if (_suppressEvents) return;
            BeginInvoke(UpdateSectionHeaders);
            ScheduleChange();
        };

        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.SurfaceMuted,
            Padding = new Padding(6, 5, 4, 5),
            Margin = new Padding(0, 0, 0, 2)
        };
        Theme.EnableDoubleBuffering(card);
        card.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
            using var path = Theme.RoundedRect(rect, 8);
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawPath(pen, path);
        };
        card.Controls.Add(list);
        return card;
    }

    private Control BuildStatusPillRow(string[] options)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = options.Length,
            RowCount = 1,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 4, 0, 2)
        };
        for (var i = 0; i < options.Length; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / options.Length));
            var status = options[i];
            var pill = new Button
            {
                Text = status,
                Tag = status,
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                Font = Theme.Font(8.5f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Margin = new Padding(i == 0 ? 0 : 3, 0, i == options.Length - 1 ? 0 : 3, 0)
            };
            pill.FlatAppearance.BorderSize = 1;
            pill.Click += (_, _) => SelectStatusPill(status, raiseChange: true);
            _statusPills[i] = pill;
            grid.Controls.Add(pill, i, 0);
        }
        return grid;
    }

    private Control BuildLatencyRow()
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 2, 0, 2)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var label = new Label
        {
            Text = "延迟区间",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.Font(8.5f, FontStyle.Bold),
            ForeColor = Theme.Muted
        };
        _latency.Dock = DockStyle.Fill;
        _latency.Margin = new Padding(0, 3, 0, 2);
        row.Controls.Add(label, 0, 0);
        row.Controls.Add(_latency, 1, 0);
        return row;
    }

    private Control BuildResetButton()
    {
        var clear = new Button
        {
            Text = "重置所有筛选",
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.TextSecondary,
            Font = Theme.Font(9, FontStyle.Bold),
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 3, 0, 0)
        };
        clear.FlatAppearance.BorderColor = Theme.Border;
        clear.FlatAppearance.MouseOverBackColor = Theme.SurfaceHover;
        clear.Paint += (_, e) =>
        {
            var iconRect = new RectangleF(14, (clear.Height - 14) / 2f, 14, 14);
            AppAssets.DrawIcon(e.Graphics, VectorIconKind.Reset, iconRect, Theme.Muted, 1.6f);
        };
        clear.Click += (_, _) => Clear();
        return clear;
    }

    private void SelectStatusPill(string status, bool raiseChange)
    {
        _selectedStatus = status;
        if (status == "在线")
            _onlyOnline.Checked = true;
        else if (_onlyOnline.Checked)
            _onlyOnline.Checked = false;

        UpdateStatusPillStyles();
        if (raiseChange && !_suppressEvents)
            ScheduleChange();
    }

    private void UpdateStatusPillStyles()
    {
        foreach (var pill in _statusPills)
        {
            var active = string.Equals(pill.Tag as string, _selectedStatus, StringComparison.Ordinal);
            pill.BackColor = active ? Theme.PrimarySoft : Theme.SurfaceMuted;
            pill.ForeColor = active ? Theme.Primary : Theme.Muted;
            pill.FlatAppearance.BorderColor = active ? Theme.Primary : Theme.Border;
            pill.FlatAppearance.MouseOverBackColor = active ? Theme.SelectionBg : Theme.SurfaceHover;
        }
    }

    private void UpdateSectionHeaders()
    {
        _countryHeader.Text = FormatHeader("国家 / 地区", _countries);
        _categoryHeader.Text = FormatHeader("频道分类", _categories);
        _languageHeader.Text = FormatHeader("语言", _languages);
    }

    private static string FormatHeader(string baseTitle, CheckedListBox list)
    {
        var count = list.CheckedIndices.Count;
        return count > 0 ? $"{baseTitle}  ({count})" : $"{baseTitle}  · {list.Items.Count}";
    }

    private static Label SectionLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.BottomLeft,
        Font = Theme.Font(8.5f, FontStyle.Bold),
        ForeColor = Theme.Muted,
        Padding = new Padding(0, 0, 0, 3)
    };

    private static void ConfigureCombo(ComboBox combo, object[] items)
    {
        combo.DropDownStyle = ComboBoxStyle.DropDownList;
        combo.FlatStyle = FlatStyle.Flat;
        combo.BackColor = Theme.SurfaceMuted;
        combo.ForeColor = Theme.Text;
        combo.Font = Theme.Font(9);
        combo.Items.AddRange(items);
        combo.SelectedIndex = 0;
    }

    private void ScheduleChange()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private static void Fill(CheckedListBox list, IEnumerable<string> values, Func<string, int>? priority = null)
    {
        // 片源更新后保留用户已有勾选（仅剔除选项中已消失的项），避免筛选被静默重置。
        var previous = list.CheckedIndices.Cast<int>()
            .Select(i => list.Items[i].ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var distinct = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase);
        var ordered = priority is null
            ? distinct.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            : distinct.OrderBy(priority).ThenBy(v => v, Pinyin);
        var items = ordered.Cast<object>().ToArray();
        list.BeginUpdate();
        list.Items.Clear();
        list.Items.AddRange(items);
        for (var i = 0; i < items.Length; i++)
        {
            if (previous.Contains(items[i].ToString() ?? string.Empty))
                list.SetItemChecked(i, true);
        }
        list.EndUpdate();
    }

    private static int FindItemIndex(CheckedListBox list, string text)
    {
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (string.Equals(list.Items[i].ToString(), text, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static void AddChecked(CheckedListBox list, HashSet<string> target)
    {
        foreach (var index in list.CheckedIndices.Cast<int>())
        {
            if (index >= 0 && index < list.Items.Count)
                target.Add(list.Items[index].ToString() ?? string.Empty);
        }
    }
}
