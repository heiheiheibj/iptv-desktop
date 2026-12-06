using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>新建或修改单个频道的预约定时录制参数弹窗。</summary>
public sealed class ScheduledRecordDialog : Form
{
    private readonly Channel _channel;
    private readonly string _taskId;
    private readonly Func<ScheduledRecordTask, ScheduledRecordTask?>? _checkOverlap;
    private readonly DateTimePicker _startPicker;
    private readonly NumericUpDown _durationMinutes;
    private readonly ComboBox _postActionCombo;

    public ScheduledRecordTask? ResultTask { get; private set; }

    public ScheduledRecordDialog(
        Channel channel,
        ScheduledRecordTask? existing = null,
        Func<ScheduledRecordTask, ScheduledRecordTask?>? checkOverlap = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _taskId = existing?.Id ?? Guid.NewGuid().ToString("N");
        _checkOverlap = checkOverlap;

        Text = existing is null ? "新增定时录制" : "修改定时录制";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 276);
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;

        var lblChannelTitle = new Label
        {
            Text = $"目标频道：{_channel.Name}",
            Location = new Point(20, 18),
            Width = 400,
            AutoEllipsis = true,
            Font = Theme.Font(10f, FontStyle.Bold),
            ForeColor = Theme.Text
        };

        var lblStart = new Label
        {
            Text = "开始时间：",
            Location = new Point(20, 62),
            AutoSize = true,
            Font = Theme.Font(9.5f),
            ForeColor = Theme.Text
        };

        var defaultStart = DateTime.Now.AddMinutes(2);
        defaultStart = new DateTime(defaultStart.Year, defaultStart.Month, defaultStart.Day,
            defaultStart.Hour, defaultStart.Minute, 0);
        _startPicker = new DateTimePicker
        {
            Location = new Point(120, 58),
            Width = 290,
            Format = DateTimePickerFormat.Custom,
            CustomFormat = "yyyy-MM-dd HH:mm:ss",
            Font = Theme.Font(9.5f),
            Value = existing is not null && existing.StartAtLocal > DateTime.Now
                ? existing.StartAtLocal
                : defaultStart
        };

        var lblHint = new Label
        {
            Text = "（支持直接输入时分秒或下拉选日期，必须晚于当前时间）",
            Location = new Point(120, 88),
            AutoSize = true,
            Font = Theme.Font(8f),
            ForeColor = Theme.Muted
        };

        var lblDuration = new Label
        {
            Text = "录制时长：",
            Location = new Point(20, 122),
            AutoSize = true,
            Font = Theme.Font(9.5f),
            ForeColor = Theme.Text
        };
        _durationMinutes = new NumericUpDown
        {
            Location = new Point(120, 118),
            Width = 100,
            Minimum = 1,
            Maximum = 600,
            Value = existing is not null ? Math.Clamp(existing.DurationMinutes, 1, 600) : 30,
            Font = Theme.Font(9.5f),
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text
        };
        var lblMinUnit = new Label
        {
            Text = "分钟（1 ~ 600）",
            Location = new Point(228, 122),
            AutoSize = true,
            Font = Theme.Font(9f),
            ForeColor = Theme.TextSecondary
        };

        var lblPost = new Label
        {
            Text = "录完后操作：",
            Location = new Point(20, 166),
            AutoSize = true,
            Font = Theme.Font(9.5f),
            ForeColor = Theme.Text
        };
        _postActionCombo = new ComboBox
        {
            Location = new Point(120, 162),
            Width = 290,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = Theme.Font(9.5f),
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text
        };
        _postActionCombo.Items.AddRange(new object[]
        {
            ScheduledRecordTask.FormatPostAction(ScheduledPostAction.None),
            ScheduledRecordTask.FormatPostAction(ScheduledPostAction.CloseApp),
            ScheduledRecordTask.FormatPostAction(ScheduledPostAction.ShutdownPc)
        });
        _postActionCombo.SelectedIndex = existing is not null ? (int)existing.PostAction : 0;

        var btnOk = new Button
        {
            Text = existing is null ? "创建定时任务" : "保存修改",
            Location = new Point(214, 218),
            Size = new Size(106, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Font = Theme.Font(9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnOk.FlatAppearance.BorderSize = 0;
        btnOk.Click += OnConfirm;

        var btnCancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(328, 218),
            Size = new Size(82, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            Font = Theme.Font(9f),
            Cursor = Cursors.Hand
        };
        btnCancel.FlatAppearance.BorderColor = Theme.Border;

        AcceptButton = btnOk;
        CancelButton = btnCancel;
        Controls.AddRange(new Control[]
        {
            lblChannelTitle, lblStart, _startPicker, lblHint,
            lblDuration, _durationMinutes, lblMinUnit,
            lblPost, _postActionCombo, btnOk, btnCancel
        });
    }

    private void OnConfirm(object? sender, EventArgs e)
    {
        var chosenStart = _startPicker.Value;
        if (!ScheduledRecordStore.TryValidateStartTime(chosenStart, DateTime.Now, out var error))
        {
            MessageBox.Show(this, error, "时间校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var candidate = new ScheduledRecordTask
        {
            Id = _taskId,
            Channel = _channel,
            StartAtLocal = chosenStart,
            DurationMinutes = (int)_durationMinutes.Value,
            PostAction = (ScheduledPostAction)Math.Clamp(_postActionCombo.SelectedIndex, 0, 2)
        };

        if (_checkOverlap?.Invoke(candidate) is { } conflict)
        {
            var conflictEnd = conflict.StartAtLocal.AddMinutes(conflict.DurationMinutes);
            MessageBox.Show(
                this,
                $"该时段与已有定时任务重叠：\n{conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm:ss} ~ {conflictEnd:HH:mm:ss}，共 {conflict.DurationMinutes} 分钟）。\n\n请调整开始时间或录制时长后再保存。",
                "定时任务冲突",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        ResultTask = candidate;
        DialogResult = DialogResult.OK;
        Close();
    }
}
