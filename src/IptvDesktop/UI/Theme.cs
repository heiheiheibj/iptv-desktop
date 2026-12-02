using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace IptvDesktop.UI;

public static class Theme
{
    // Core brand & surface palette (Fluent Slate + Cobalt)
    public static readonly Color Primary = Color.FromArgb(37, 99, 235);
    public static readonly Color PrimaryHover = Color.FromArgb(29, 78, 216);
    public static readonly Color PrimarySoft = Color.FromArgb(239, 246, 255);
    public static readonly Color Accent = Color.FromArgb(14, 165, 233);
    public static readonly Color AccentSoft = Color.FromArgb(224, 242, 254);

    public static readonly Color Background = Color.FromArgb(244, 246, 250);
    public static readonly Color Surface = Color.White;
    public static readonly Color SurfaceMuted = Color.FromArgb(248, 250, 252);
    public static readonly Color SurfaceHover = Color.FromArgb(241, 245, 249);
    public static readonly Color SelectionBg = Color.FromArgb(224, 236, 255);

    public static readonly Color Text = Color.FromArgb(15, 23, 42);
    public static readonly Color TextSecondary = Color.FromArgb(51, 65, 85);
    public static readonly Color Muted = Color.FromArgb(100, 116, 139);
    public static readonly Color SubtleText = Color.FromArgb(148, 163, 184);

    public static readonly Color Border = Color.FromArgb(226, 232, 240);
    public static readonly Color BorderStrong = Color.FromArgb(203, 213, 225);

    // Semantic status colors
    public static readonly Color Online = Color.FromArgb(22, 163, 74);
    public static readonly Color OnlineBg = Color.FromArgb(220, 252, 231);
    public static readonly Color OnlineText = Color.FromArgb(21, 128, 61);

    public static readonly Color Error = Color.FromArgb(220, 38, 38);
    public static readonly Color ErrorBg = Color.FromArgb(254, 226, 226);
    public static readonly Color ErrorText = Color.FromArgb(185, 28, 28);

    public static readonly Color Warning = Color.FromArgb(245, 158, 11);
    public static readonly Color WarningBg = Color.FromArgb(254, 243, 199);
    public static readonly Color WarningText = Color.FromArgb(180, 83, 9);

    public static readonly Color NeutralBg = Color.FromArgb(241, 245, 249);
    public static readonly Color NeutralText = Color.FromArgb(100, 116, 139);

    // Cinema player dark surface palette
    public static readonly Color Player = Color.FromArgb(10, 15, 28);
    public static readonly Color PlayerElevated = Color.FromArgb(17, 24, 39);
    public static readonly Color PlayerControl = Color.FromArgb(30, 41, 59);
    public static readonly Color PlayerControlHover = Color.FromArgb(51, 65, 85);
    public static readonly Color PlayerBorder = Color.FromArgb(38, 49, 68);
    public static readonly Color PlayerText = Color.FromArgb(248, 250, 252);
    public static readonly Color PlayerMuted = Color.FromArgb(148, 163, 184);

    // Monogram badge palette for channels without logos
    public static readonly Color[] BadgePalette =
    {
        Color.FromArgb(37, 99, 235),
        Color.FromArgb(14, 165, 233),
        Color.FromArgb(16, 185, 129),
        Color.FromArgb(139, 92, 246),
        Color.FromArgb(236, 72, 153),
        Color.FromArgb(245, 158, 11),
        Color.FromArgb(20, 184, 166),
        Color.FromArgb(99, 102, 241)
    };

    private static readonly string FontFamilyName = ResolveFontFamily();
    private static readonly Font Cached8 = new(FontFamilyName, 8F);
    private static readonly Font Cached8Bold = new(FontFamilyName, 8F, FontStyle.Bold);
    private static readonly Font Cached9 = new(FontFamilyName, 9F);
    private static readonly Font Cached9Bold = new(FontFamilyName, 9F, FontStyle.Bold);
    private static readonly Font Cached10 = new(FontFamilyName, 10F);
    private static readonly Font Cached10Bold = new(FontFamilyName, 10F, FontStyle.Bold);
    private static readonly Font Cached11Bold = new(FontFamilyName, 11F, FontStyle.Bold);
    private static readonly Font Cached12Bold = new(FontFamilyName, 12F, FontStyle.Bold);

    private static string ResolveFontFamily()
    {
        try
        {
            var preferred = new[] { "Source Han Sans SC", "思源黑体", "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI" };
            var installed = new HashSet<string>(FontFamily.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            return preferred.FirstOrDefault(installed.Contains) ?? "Microsoft YaHei UI";
        }
        catch
        {
            return "Microsoft YaHei UI";
        }
    }

    public static Font Font(float size, FontStyle style = FontStyle.Regular) => (size, style) switch
    {
        (8F, FontStyle.Regular) => Cached8,
        (8F, FontStyle.Bold) => Cached8Bold,
        (9F, FontStyle.Regular) => Cached9,
        (9F, FontStyle.Bold) => Cached9Bold,
        (10F, FontStyle.Regular) => Cached10,
        (10F, FontStyle.Bold) => Cached10Bold,
        (11F, FontStyle.Bold) => Cached11Bold,
        (12F, FontStyle.Bold) => Cached12Bold,
        _ => new Font(FontFamilyName, size, style)
    };

    public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        var d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (d <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void EnableDoubleBuffering(Control control)
    {
        try
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(control, true);
        }
        catch
        {
            // Ignore reflection errors in restricted environments.
        }
    }

    /// <summary>Applies Windows 11 rounded corners / clean border tint when supported.</summary>
    public static void ApplyWindowChrome(Form form)
    {
        try
        {
            if (!form.IsHandleCreated)
                return;
            // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2
            var cornerPref = 2;
            _ = DwmSetWindowAttribute(form.Handle, 33, ref cornerPref, sizeof(int));
            // DWMWA_BORDER_COLOR = 34 (COLORREF 0x00BBGGRR)
            var borderColor = (BorderStrong.B << 16) | (BorderStrong.G << 8) | BorderStrong.R;
            _ = DwmSetWindowAttribute(form.Handle, 34, ref borderColor, sizeof(int));
        }
        catch
        {
            // Older Windows versions ignore DWM attributes.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
