using System.Reflection;
using System.Windows.Forms;
using IptvDesktop.Controls;
using IptvDesktop.UI;

namespace IptvDesktop.Tests;

public class PlayerPanelTests
{
    [Fact]
    public void SetPlaybackFault_ShowsInOsdOnlyWhenFullscreen_AndRestoresAfterVolumeOsd()
    {
        using var panel = new PlayerPanel();
        var osd = GetPrivateField<Label>(panel, "_osd");
        var osdTimer = GetPrivateField<System.Windows.Forms.Timer>(panel, "_osdTimer");

        // 非全屏时不占用底部 OSD
        panel.SetPlaybackFault("网络接收中断，画面已停滞", isFatal: false);
        Assert.False(osd.Visible);

        // 进入全屏时立即在音量 OSD 位置显示故障信息
        panel.SetFullscreenMode(true);
        Assert.True(osd.Visible);
        Assert.Contains("网络接收中断", osd.Text);

        // 调节音量时临时显示音量，计时器到期后自动恢复故障提示
        panel.ShowOsd("音量：80%");
        Assert.True(osd.Visible);
        Assert.Equal("音量：80%", osd.Text);
        Assert.True(osdTimer.Enabled);

        InvokeTimerTick(osdTimer);
        Assert.True(osd.Visible);
        Assert.Contains("网络接收中断", osd.Text);

        // 网络恢复后切换为短暂恢复提示
        panel.SetPlaybackFault(null, isFatal: false, notifyRecovery: true);
        Assert.True(osd.Visible);
        Assert.Contains("恢复", osd.Text);

        // 退出全屏隐藏 OSD
        panel.SetFullscreenMode(false);
        Assert.False(osd.Visible);
    }

    [Fact]
    public void ApplyTheme_KeepsFullscreenButtonColorsAcrossThemeSwitches()
    {
        using var panel = new PlayerPanel();
        var full = GetPrivateField<Button>(panel, "_btnFullscreen");
        var original = Theme.Current;
        try
        {
            foreach (var id in new[] { "dark", "black", "light", "dark" })
            {
                var previous = Theme.Current;
                Theme.Apply(Theme.BuiltIn.First(p => p.Id == id));
                Theme.ApplyToTree(panel, previous);

                Assert.Equal(Theme.PlayerControl, full.BackColor);
                Assert.Equal(Theme.PlayerText, full.ForeColor);
                Assert.Equal(Theme.PlayerBorder, full.FlatAppearance.BorderColor);
                Assert.Equal(Theme.PlayerControlHover, full.FlatAppearance.MouseOverBackColor);
            }
        }
        finally
        {
            var previous = Theme.Current;
            Theme.Apply(original);
            Theme.ApplyToTree(panel, previous);
        }
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(target));
    }

    private static void InvokeTimerTick(System.Windows.Forms.Timer timer)
    {
        var method = typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        method!.Invoke(timer, new object[] { EventArgs.Empty });
    }
}
