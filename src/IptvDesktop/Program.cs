using System.Drawing;
using IptvDesktop.Models;
using IptvDesktop.Services;
using IptvDesktop.UI;

namespace IptvDesktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // 主题必须在任何窗体控件创建前应用（InitializeComponent 会读取 Theme.*）。
        var settings = CacheStore.ReadJson<AppSettings>("settings.json");
        Theme.Apply(Theme.ResolveFromSettings(settings?.ThemeId, settings?.ThemeFile));

        var preferredFonts = new[] { "Source Han Sans SC", "思源黑体", "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI" };
        var installed = new HashSet<string>(FontFamily.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var fontName = preferredFonts.FirstOrDefault(installed.Contains) ?? "Segoe UI";
        Application.SetDefaultFont(new Font(fontName, 9F));

        Application.ThreadException += (_, e) =>
        {
            AppLog.Error("UI 线程未处理异常", e.Exception);
            MessageBox.Show(e.Exception.Message, "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                AppLog.Error("未处理异常（进程即将终止）", ex);
                MessageBox.Show(ex.Message, "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppLog.Info("进程退出");

        AppLog.Info($"启动：{AppContext.BaseDirectory}");
        Application.Run(new MainForm());
    }
}
