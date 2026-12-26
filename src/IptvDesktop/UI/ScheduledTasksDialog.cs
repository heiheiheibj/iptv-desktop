using IptvDesktop.Models;
using IptvDesktop.Services;

namespace IptvDesktop.UI;

/// <summary>查看、修改时间或删除当前已安排的定时录制任务。</summary>
public sealed class ScheduledTasksDialog : Form
{
    private readonly ScheduledRecordStore _store;
    private readonly Action _onChanged;
    private readonly ListView _list;
    private readonly Button _btnEdit;
    private readonly Button _btnDelete;

    public ScheduledTasksDialog(ScheduledRecordStore store, Action onChanged)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

        Text = "定时录制任务";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(760, 340);
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;

        _list = new ListView
        {
            Location = new Point(16, 16),
            Size = new Size(728, 258),
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            GridLines = true,
            ShowItemToolTips = true,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            Font = Theme.Font(9f)
        };
        _list.Columns.Add("电视频道", 200);
        _list.Columns.Add("开始时间", 165);
        _list.Columns.Add("录制时长", 90);
        _list.Columns.Add("录完操作", 145);
        _list.Columns.Add("状态与最近失败原因", 360);
        _list.SelectedIndexChanged += (_, _) => UpdateActionButtons();
        _list.DoubleClick += (_, _) => EditSelected();

        _btnEdit = new Button
        {
            Text = "修改时间/设置…",
            Location = new Point(16, 288),
            Size = new Size(134, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Font = Theme.Font(9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnEdit.FlatAppearance.BorderSize = 0;
        _btnEdit.Click += (_, _) => EditSelected();

        _btnDelete = new Button
        {
            Text = "删除任务",
            Location = new Point(160, 288),
            Size = new Size(96, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.ErrorBg,
            ForeColor = Theme.ErrorText,
            Font = Theme.Font(9f),
            Cursor = Cursors.Hand
        };
        _btnDelete.FlatAppearance.BorderColor = Theme.Border;
        _btnDelete.Click += (_, _) => DeleteSelected();

        var btnClose = new Button
        {
            Text = "关闭",
            DialogResult = DialogResult.Cancel,
            Location = new Point(656, 288),
            Size = new Size(88, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.SurfaceMuted,
            ForeColor = Theme.Text,
            Font = Theme.Font(9f),
            Cursor = Cursors.Hand
        };
        btnClose.FlatAppearance.BorderColor = Theme.Border;

        CancelButton = btnClose;
        Controls.AddRange(new Control[] { _list, _btnEdit, _btnDelete, btnClose });
        ReloadRows();
    }

    private ScheduledRecordTask? SelectedTask =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as ScheduledRecordTask : null;

    internal void ReloadRows()
    {
        var selected = SelectedTask?.Id;
        _list.Items.Clear();
        foreach (var task in _store.GetAllSnapshot())
        {
            var item = new ListViewItem(task.Channel.Name) { Tag = task };
            item.SubItems.Add(task.StartAtLocal.ToString("yyyy-MM-dd HH:mm:ss"));
            item.SubItems.Add($"{task.DurationMinutes} 分钟");
            item.SubItems.Add(ScheduledRecordTask.FormatPostAction(task.PostAction));
            var status = task.State switch
            {
                ScheduledRecordState.Starting => "正在启动",
                ScheduledRecordState.Failed => "失败",
                _ when task.NextAttemptUtc is { } retry => $"待重试 {retry.LocalDateTime:HH:mm:ss}",
                _ => "待执行"
            };
            if (task.FailureCount > 0)
                status += $" · {task.LastFailureReason}（{task.LastFailureAtLocal:MM-dd HH:mm:ss}，累计 {task.FailureCount} 次）";
            item.SubItems.Add(status);
            item.ToolTipText = status;
            _list.Items.Add(item);
            if (task.Id == selected) item.Selected = true;
        }
        if (_list.Items.Count > 0 && _list.SelectedItems.Count == 0)
            _list.Items[0].Selected = true;
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        var has = SelectedTask is { State: not ScheduledRecordState.Starting };
        _btnEdit.Enabled = has;
        _btnDelete.Enabled = has;
    }

    private void EditSelected()
    {
        if (SelectedTask is not { State: not ScheduledRecordState.Starting } task)
            return;

        using var dlg = new ScheduledRecordDialog(task.Channel, task, _store.FindOverlappingTask);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.ResultTask is null)
            return;

        if (!_store.TryAddOrUpdate(dlg.ResultTask, out var conflict))
        {
            MessageBox.Show(
                this,
                conflict is null
                    ? "修改未保存，原预约仍然有效。请检查缓存目录权限和磁盘空间。"
                    : $"修改后的时间段与已有任务冲突：{conflict.Channel.Name}（{conflict.StartAtLocal:MM-dd HH:mm:ss}）。",
                "未能修改定时任务",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }
        _onChanged();
        ReloadRows();
    }

    private void DeleteSelected()
    {
        if (SelectedTask is not { State: not ScheduledRecordState.Starting } task)
            return;

        if (!_store.Remove(task.Id))
        {
            ReloadRows();
            if (_store.GetAllSnapshot().Any(t => t.Id == task.Id))
                MessageBox.Show(this, "删除未保存，原预约仍然有效。请检查缓存目录权限和磁盘空间。",
                    "未能删除定时任务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _onChanged();
        ReloadRows();
        if (_store.Count == 0)
            Close();
    }
}

/// <summary>自动关机前 15 秒可取消确认窗，避免无人值守意外丢失其它工作。</summary>
public sealed class ShutdownCountdownDialog : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly Label _label;
    private int _remaining = 15;

    public ShutdownCountdownDialog()
    {
        Text = "定时录制完成 · 准备关机";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        ClientSize = new Size(400, 150);
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;

        _label = new Label
        {
            Text = $"定时录像已保存，将在 {_remaining} 秒后关闭电脑…",
            Location = new Point(20, 24),
            Size = new Size(360, 46),
            Font = Theme.Font(10f, FontStyle.Bold),
            ForeColor = Theme.Text
        };

        var btnNow = new Button
        {
            Text = "立即关机",
            DialogResult = DialogResult.OK,
            Location = new Point(176, 92),
            Size = new Size(96, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.ErrorBg,
            ForeColor = Theme.ErrorText,
            Font = Theme.Font(9f, FontStyle.Bold)
        };
        var btnCancel = new Button
        {
            Text = "取消关机",
            DialogResult = DialogResult.Cancel,
            Location = new Point(282, 92),
            Size = new Size(98, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Primary,
            ForeColor = Theme.OnAccentText,
            Font = Theme.Font(9f, FontStyle.Bold)
        };

        _timer.Tick += (_, _) =>
        {
            _remaining--;
            if (_remaining <= 0)
            {
                _timer.Stop();
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            _label.Text = $"定时录像已保存，将在 {_remaining} 秒后关闭电脑…";
        };
        _timer.Start();

        CancelButton = btnCancel;
        Controls.AddRange(new Control[] { _label, btnNow, btnCancel });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _timer.Dispose();
        base.Dispose(disposing);
    }
}
