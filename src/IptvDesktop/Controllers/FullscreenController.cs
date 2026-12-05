using IptvDesktop.Controls;
using IptvDesktop.Models;

namespace IptvDesktop.Controllers;

/// <summary>
/// 统一托管主窗体的全屏切换、窗口几何状态恢复/保存与全局键盘消息拦截（含 VLC 原生子窗口焦点兜底）。
/// </summary>
public sealed class FullscreenController : IMessageFilter, IDisposable
{
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;

    private readonly Form _form;
    private readonly SplitContainer _outer;
    private readonly SplitContainer _content;
    private readonly Control _header;
    private readonly PlayerPanel _playerPanel;

    private FormWindowState _savedWindowState;
    private FormBorderStyle _savedBorderStyle;
    private Rectangle _savedBounds;
    private Padding _savedPlayerPadding;
    private Padding _savedContent2Padding;
    private bool _disposed;

    public bool IsFullscreen { get; private set; }

    public Action<int>? SwitchChannelRequested { get; set; }
    public Action<int>? AdjustVolumeRequested { get; set; }
    public Action? ToggleMuteRequested { get; set; }
    public Action? TogglePauseRequested { get; set; }
    public Action? ToggleRecordRequested { get; set; }
    public Action? ToggleCaptionRequested { get; set; }
    public Action? SnapshotRequested { get; set; }
    public Action? StopPlaybackRequested { get; set; }
    public Action? RefreshCatalogRequested { get; set; }
    public Action? FocusSearchRequested { get; set; }

    public FullscreenController(
        Form form,
        SplitContainer outer,
        SplitContainer content,
        Control header,
        PlayerPanel playerPanel)
    {
        _form = form;
        _outer = outer;
        _content = content;
        _header = header;
        _playerPanel = playerPanel;
        Application.AddMessageFilter(this);
    }

    public void Toggle()
    {
        if (!IsFullscreen)
        {
            _savedWindowState = _form.WindowState;
            _savedBorderStyle = _form.FormBorderStyle;
            _savedBounds = _form.Bounds;
            _form.FormBorderStyle = FormBorderStyle.None;
            _form.WindowState = FormWindowState.Normal;
            _form.Bounds = Screen.FromControl(_form).Bounds;
            _savedPlayerPadding = _playerPanel.Padding;
            _savedContent2Padding = _content.Panel2.Padding;
            _playerPanel.Padding = Padding.Empty;
            _content.Panel2.Padding = Padding.Empty;
            _playerPanel.SetFullscreenMode(true);
            _header.Visible = false;
            _outer.Panel1Collapsed = true;
            _content.Panel1Collapsed = true;
            _outer.SplitterWidth = 1;
            _content.SplitterWidth = 1;
            IsFullscreen = true;
        }
        else
        {
            _header.Visible = true;
            _outer.Panel1Collapsed = false;
            _content.Panel1Collapsed = false;
            _outer.SplitterWidth = 4;
            _content.SplitterWidth = 5;
            _form.FormBorderStyle = _savedBorderStyle;
            _form.Bounds = _savedBounds;
            _form.WindowState = _savedWindowState;
            _playerPanel.Padding = _savedPlayerPadding;
            _content.Panel2.Padding = _savedContent2Padding;
            _playerPanel.SetFullscreenMode(false);
            IsFullscreen = false;
        }
    }

    /// <summary>恢复上次关闭时的窗口位置与大小；显示器已拔掉或尺寸非法时保持默认居中。</summary>
    public void RestoreWindowPlacement(AppSettings? settings)
    {
        if (settings is null || string.IsNullOrWhiteSpace(settings.WindowBounds))
            return;
        var parts = settings.WindowBounds.Split(',');
        if (parts.Length != 4 || !parts.All(p => int.TryParse(p.Trim(), out _)))
            return;

        var bounds = new Rectangle(
            int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
        if (bounds.Width < _form.MinimumSize.Width || bounds.Height < _form.MinimumSize.Height)
            return;

        var probe = new Rectangle(bounds.X, bounds.Y, 120, 60);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(probe)))
            return;

        _form.Bounds = bounds;
        if (Enum.IsDefined(typeof(FormWindowState), settings.WindowStateSaved))
            _form.WindowState = (FormWindowState)settings.WindowStateSaved;
    }

    public void SaveWindowPlacement(AppSettings settings)
    {
        if (IsFullscreen || _form.WindowState == FormWindowState.Minimized)
            return;

        var bounds = _form.WindowState == FormWindowState.Normal ? _form.Bounds : _form.RestoreBounds;
        settings.WindowBounds = $"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}";
        settings.WindowStateSaved = (int)_form.WindowState;
    }

    public bool HandleFormKeyDown(KeyEventArgs e, bool isPlayerReady)
    {
        if (!IsFullscreen && e.Control && e.KeyCode == Keys.F)
        {
            FocusSearchRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (e.KeyCode == Keys.F5)
        {
            RefreshCatalogRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode == Keys.M && _form.ActiveControl is not TextBoxBase && isPlayerReady)
        {
            ToggleMuteRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode == Keys.F12 && isPlayerReady)
        {
            SnapshotRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode == Keys.R &&
            (e.Control || !IsTypingControlFocused()) && isPlayerReady)
        {
            ToggleRecordRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode == Keys.C && !e.Control && !e.Alt &&
            !IsTypingControlFocused() && isPlayerReady)
        {
            ToggleCaptionRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode == Keys.Space && IsPlayerFocused() && isPlayerReady)
        {
            TogglePauseRequested?.Invoke();
            e.Handled = true;
            return true;
        }
        if (!IsFullscreen && e.KeyCode is Keys.Up or Keys.Down && IsPlayerFocused())
        {
            AdjustVolumeRequested?.Invoke(e.KeyCode == Keys.Up ? 5 : -5);
            e.Handled = true;
            return true;
        }
        return false;
    }

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WmKeyDown && m.Msg != WmSysKeyDown)
            return false;

        var key = (Keys)m.WParam.ToInt64() & Keys.KeyCode;
        var modifiers = Control.ModifierKeys;
        if (key == Keys.Enter && (modifiers & (Keys.Alt | Keys.Control)) != 0)
        {
            if ((modifiers & Keys.Alt) != 0 && (modifiers & Keys.Control) == 0)
                Toggle();
            return true;
        }
        if (IsFullscreen && key == Keys.Enter)
            return true;

        if (!IsFullscreen)
        {
            if (key is Keys.Prior or Keys.Next && !IsTypingControlFocused())
            {
                SwitchChannelRequested?.Invoke(key == Keys.Prior ? -1 : 1);
                return true;
            }
            return false;
        }

        switch (key)
        {
            case Keys.Escape:
                Toggle();
                return true;
            case Keys.Space:
                TogglePauseRequested?.Invoke();
                return true;
            case Keys.R:
                ToggleRecordRequested?.Invoke();
                return true;
            case Keys.C when (modifiers & (Keys.Control | Keys.Alt)) == 0:
                ToggleCaptionRequested?.Invoke();
                return true;
            case Keys.F12:
                SnapshotRequested?.Invoke();
                return true;
            case Keys.M:
                ToggleMuteRequested?.Invoke();
                return true;
            case Keys.Up:
                AdjustVolumeRequested?.Invoke(5);
                return true;
            case Keys.Down:
                AdjustVolumeRequested?.Invoke(-5);
                return true;
            case Keys.Prior:
                SwitchChannelRequested?.Invoke(-1);
                return true;
            case Keys.Next:
                SwitchChannelRequested?.Invoke(1);
                return true;
            case Keys.Back:
                StopPlaybackRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    private bool IsTypingControlFocused()
    {
        var control = _form.ActiveControl;
        while (control is not null)
        {
            if (control is TextBoxBase or NumericUpDown or ComboBox)
                return true;
            control = control.Parent;
        }
        return false;
    }

    private bool IsPlayerFocused()
    {
        var control = _form.ActiveControl;
        while (control is not null)
        {
            if (control == _playerPanel)
                return true;
            control = control.Parent;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Application.RemoveMessageFilter(this);
    }
}
