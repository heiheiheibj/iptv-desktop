using System.Drawing;

namespace IptvDesktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        var preferredFonts = new[] { "Source Han Sans SC", "思源黑体", "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI" };
        var installed = new HashSet<string>(FontFamily.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var fontName = preferredFonts.FirstOrDefault(installed.Contains) ?? "Segoe UI";
        Application.SetDefaultFont(new Font(fontName, 9F));

        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Error);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                MessageBox.Show(ex.Message, "IPTV 播放器", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        Application.Run(new MainForm());
    }
}
