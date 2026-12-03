using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IptvDesktop.UI;

/// <summary>一套完整配色。内置主题与 themes\*.json 自定义主题都用这个载体。</summary>
public sealed class ThemePalette
{
    public string Id { get; set; } = "light";
    public string DisplayName { get; set; } = "亮色";
    public string? BackgroundImagePath { get; set; }

    public Color Primary { get; set; }
    public Color PrimaryHover { get; set; }
    public Color PrimarySoft { get; set; }
    public Color Accent { get; set; }
    public Color AccentSoft { get; set; }

    public Color Background { get; set; }
    public Color Surface { get; set; }
    public Color SurfaceMuted { get; set; }
    public Color SurfaceHover { get; set; }
    public Color SelectionBg { get; set; }

    public Color Text { get; set; }
    public Color TextSecondary { get; set; }
    public Color Muted { get; set; }
    public Color SubtleText { get; set; }

    public Color Border { get; set; }
    public Color BorderStrong { get; set; }

    public Color Online { get; set; }
    public Color OnlineBg { get; set; }
    public Color OnlineText { get; set; }
    public Color OnlineHover { get; set; }
    public Color Error { get; set; }
    public Color ErrorBg { get; set; }
    public Color ErrorText { get; set; }
    public Color ErrorHover { get; set; }
    public Color Warning { get; set; }
    public Color WarningBg { get; set; }
    public Color WarningText { get; set; }
    public Color NeutralBg { get; set; }
    public Color NeutralText { get; set; }

    // 播放器区域在所有皮肤下都保持深色影院风。
    public Color Player { get; set; }
    public Color PlayerElevated { get; set; }
    public Color PlayerControl { get; set; }
    public Color PlayerControlHover { get; set; }
    public Color PlayerBorder { get; set; }
    public Color PlayerText { get; set; }
    public Color PlayerMuted { get; set; }
    /// <summary>播放器故障 OSD（致命）底色/文字色，带半透明。</summary>
    public Color PlayerFaultBackground { get; set; }
    public Color PlayerFaultForeground { get; set; }
    /// <summary>播放器故障 OSD（非致命）底色/文字色，带半透明。</summary>
    public Color PlayerWarnBackground { get; set; }
    public Color PlayerWarnForeground { get; set; }

    public Color[] BadgePalette { get; set; } = [];

    public ThemePalette() { }

    public ThemePalette(ThemePalette other)
    {
        Id = other.Id;
        DisplayName = other.DisplayName;
        BackgroundImagePath = other.BackgroundImagePath;
        Primary = other.Primary;
        PrimaryHover = other.PrimaryHover;
        PrimarySoft = other.PrimarySoft;
        Accent = other.Accent;
        AccentSoft = other.AccentSoft;
        Background = other.Background;
        Surface = other.Surface;
        SurfaceMuted = other.SurfaceMuted;
        SurfaceHover = other.SurfaceHover;
        SelectionBg = other.SelectionBg;
        Text = other.Text;
        TextSecondary = other.TextSecondary;
        Muted = other.Muted;
        SubtleText = other.SubtleText;
        Border = other.Border;
        BorderStrong = other.BorderStrong;
        Online = other.Online;
        OnlineBg = other.OnlineBg;
        OnlineText = other.OnlineText;
        OnlineHover = other.OnlineHover;
        Error = other.Error;
        ErrorBg = other.ErrorBg;
        ErrorText = other.ErrorText;
        ErrorHover = other.ErrorHover;
        Warning = other.Warning;
        WarningBg = other.WarningBg;
        WarningText = other.WarningText;
        NeutralBg = other.NeutralBg;
        NeutralText = other.NeutralText;
        Player = other.Player;
        PlayerElevated = other.PlayerElevated;
        PlayerControl = other.PlayerControl;
        PlayerControlHover = other.PlayerControlHover;
        PlayerBorder = other.PlayerBorder;
        PlayerText = other.PlayerText;
        PlayerMuted = other.PlayerMuted;
        PlayerFaultBackground = other.PlayerFaultBackground;
        PlayerFaultForeground = other.PlayerFaultForeground;
        PlayerWarnBackground = other.PlayerWarnBackground;
        PlayerWarnForeground = other.PlayerWarnForeground;
        BadgePalette = (Color[])other.BadgePalette.Clone();
    }
}

public static class Theme
{
    public static readonly string ThemesDirectory = Path.Combine(AppContext.BaseDirectory, "themes");

    private static ThemePalette _current = CreateLight();
    private static Lazy<Image?> _background = new(LoadBackgroundImage);

    /// <summary>当前生效的调色板。</summary>
    public static ThemePalette Current => _current;

    /// <summary>彩色按钮上的前景文字色：刻意不与任何调色板颜色相同，避免主题映射时误改。</summary>
    public static readonly Color OnAccentText = Color.FromArgb(255, 255, 254);

    /// <summary>自绘控件在主题切换时刷新自己缓存的颜色字段（普通控件由 ApplyToTree 自动映射）。</summary>
    public interface IThemeAware
    {
        void ApplyTheme(ThemePalette previous, ThemePalette current);
    }

    /// <summary>
    /// 标记整棵子树的颜色由控件自己按新主题重新赋值，ApplyToTree 不做值映射。
    /// 用于播放器这类「始终深色、不随皮肤走」的区域，避免同色值跨角色映射错位。
    /// </summary>
    public interface IThemeManaged
    {
    }

    /// <summary>把旧调色板里的颜色值映射为新调色板同角色的颜色；非主题色原样返回。</summary>
    public static Color MapColor(Color color, ThemePalette from, ThemePalette to)
    {
        foreach (var prop in typeof(ThemePalette).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.PropertyType != typeof(Color))
                continue;
            if (prop.GetValue(from) is Color oldColor && oldColor == color
                && prop.GetValue(to) is Color newColor)
                return newColor;
        }
        return color;
    }

    /// <summary>
    /// 递归把控件树上所有构造时写入的 Theme 颜色属性刷新为新主题。
    /// 自绘控件若缓存了颜色字段，需实现 IThemeAware 自行刷新。
    /// </summary>
    public static void ApplyToTree(Control root, ThemePalette previous)
    {
        var current = _current;
        Walk(root);

        void Walk(Control control)
        {
            if (control is IThemeManaged managed)
            {
                if (managed is IThemeAware aware)
                    aware.ApplyTheme(previous, current);
                return;
            }

            if (control is IThemeAware themeAware)
                themeAware.ApplyTheme(previous, current);

            control.BackColor = MapColor(control.BackColor, previous, current);
            control.ForeColor = MapColor(control.ForeColor, previous, current);
            if (control is Button button)
            {
                button.FlatAppearance.BorderColor = MapColor(button.FlatAppearance.BorderColor, previous, current);
                button.FlatAppearance.MouseOverBackColor = MapColor(button.FlatAppearance.MouseOverBackColor, previous, current);
                button.FlatAppearance.MouseDownBackColor = MapColor(button.FlatAppearance.MouseDownBackColor, previous, current);
            }
            foreach (Control child in control.Controls)
                Walk(child);
        }
    }

    /// <summary>内置主题（亮 / 暗 / 纯黑）。</summary>
    public static IReadOnlyList<ThemePalette> BuiltIn { get; } =
    [
        CreateLight(),
        CreateDark(),
        CreateBlack()
    ];

    // 颜色全部通过属性透传：原有 Theme.XXX 引用点无需改动。
    public static Color Primary => _current.Primary;
    public static Color PrimaryHover => _current.PrimaryHover;
    public static Color PrimarySoft => _current.PrimarySoft;
    public static Color Accent => _current.Accent;
    public static Color AccentSoft => _current.AccentSoft;
    public static Color Background => _current.Background;
    public static Color Surface => _current.Surface;
    public static Color SurfaceMuted => _current.SurfaceMuted;
    public static Color SurfaceHover => _current.SurfaceHover;
    public static Color SelectionBg => _current.SelectionBg;
    public static Color Text => _current.Text;
    public static Color TextSecondary => _current.TextSecondary;
    public static Color Muted => _current.Muted;
    public static Color SubtleText => _current.SubtleText;
    public static Color Border => _current.Border;
    public static Color BorderStrong => _current.BorderStrong;
    public static Color Online => _current.Online;
    public static Color OnlineBg => _current.OnlineBg;
    public static Color OnlineText => _current.OnlineText;
    public static Color OnlineHover => _current.OnlineHover;
    public static Color Error => _current.Error;
    public static Color ErrorBg => _current.ErrorBg;
    public static Color ErrorText => _current.ErrorText;
    public static Color ErrorHover => _current.ErrorHover;
    public static Color Warning => _current.Warning;
    public static Color WarningBg => _current.WarningBg;
    public static Color WarningText => _current.WarningText;
    public static Color NeutralBg => _current.NeutralBg;
    public static Color NeutralText => _current.NeutralText;
    public static Color Player => _current.Player;
    public static Color PlayerElevated => _current.PlayerElevated;
    public static Color PlayerControl => _current.PlayerControl;
    public static Color PlayerControlHover => _current.PlayerControlHover;
    public static Color PlayerBorder => _current.PlayerBorder;
    public static Color PlayerText => _current.PlayerText;
    public static Color PlayerMuted => _current.PlayerMuted;
    public static Color PlayerFaultBackground => _current.PlayerFaultBackground;
    public static Color PlayerFaultForeground => _current.PlayerFaultForeground;
    public static Color PlayerWarnBackground => _current.PlayerWarnBackground;
    public static Color PlayerWarnForeground => _current.PlayerWarnForeground;
    public static Color[] BadgePalette => _current.BadgePalette;

    /// <summary>当前主题的背景图（懒加载，文件缺失时返回 null）。</summary>
    public static Image? BackgroundImage => _background.Value;

    public static void Apply(ThemePalette? palette)
    {
        _current = palette ?? CreateLight();
        _background = new Lazy<Image?>(LoadBackgroundImage);
    }

    /// <summary>按设置解析主题：优先自定义文件，其次内置 id，最后亮色。</summary>
    public static ThemePalette ResolveFromSettings(string? themeId, string? themeFile)
    {
        if (!string.IsNullOrWhiteSpace(themeFile))
        {
            var path = Path.IsPathRooted(themeFile)
                ? themeFile
                : Path.Combine(ThemesDirectory, themeFile);
            var custom = LoadCustom(path);
            if (custom is not null)
                return custom;
        }
        return BuiltIn.FirstOrDefault(p => p.Id.Equals(themeId, StringComparison.OrdinalIgnoreCase)) ?? BuiltIn[0];
    }

    /// <summary>扫描 themes 目录下的自定义主题（解析失败的文件跳过）。</summary>
    public static IReadOnlyList<ThemePalette> LoadCustomThemes()
    {
        if (!Directory.Exists(ThemesDirectory))
            return [];
        var result = new List<ThemePalette>();
        foreach (var path in Directory.GetFiles(ThemesDirectory, "*.json"))
        {
            var palette = LoadCustom(path);
            if (palette is not null)
                result.Add(palette);
        }
        return result.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>从 JSON 加载自定义主题：以亮色为基座，仅覆盖合法的颜色字段。</summary>
    public static ThemePalette? LoadCustom(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()
                : null;
            var palette = new ThemePalette(CreateLight())
            {
                Id = Path.GetFileNameWithoutExtension(path),
                DisplayName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name!
            };

            if (root.TryGetProperty("backgroundImage", out var image) && image.ValueKind == JsonValueKind.String)
                palette.BackgroundImagePath = image.GetString();

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is "name" or "backgroundImage" || prop.Value.ValueKind != JsonValueKind.String)
                    continue;
                if (!TryParseColor(prop.Value.GetString(), out var color))
                    continue;
                ApplyColor(palette, prop.Name, color);
            }
            return palette;
        }
        catch
        {
            // 自定义主题加载失败时静默回退亮色，绝不影响启动。
            return null;
        }
    }

    private static void ApplyColor(ThemePalette p, string name, Color color)
    {
        switch (name.ToLowerInvariant())
        {
            case "primary": p.Primary = color; break;
            case "primaryhover": p.PrimaryHover = color; break;
            case "primarysoft": p.PrimarySoft = color; break;
            case "accent": p.Accent = color; break;
            case "accentsoft": p.AccentSoft = color; break;
            case "background": p.Background = color; break;
            case "surface": p.Surface = color; break;
            case "surfacemuted": p.SurfaceMuted = color; break;
            case "surfacehover": p.SurfaceHover = color; break;
            case "selectionbg": p.SelectionBg = color; break;
            case "text": p.Text = color; break;
            case "textsecondary": p.TextSecondary = color; break;
            case "muted": p.Muted = color; break;
            case "subtletext": p.SubtleText = color; break;
            case "border": p.Border = color; break;
            case "borderstrong": p.BorderStrong = color; break;
            case "online": p.Online = color; break;
            case "onlinebg": p.OnlineBg = color; break;
            case "onlinetext": p.OnlineText = color; break;
            case "onlinehover": p.OnlineHover = color; break;
            case "error": p.Error = color; break;
            case "errorbg": p.ErrorBg = color; break;
            case "errortext": p.ErrorText = color; break;
            case "errorhover": p.ErrorHover = color; break;
            case "warning": p.Warning = color; break;
            case "warningbg": p.WarningBg = color; break;
            case "warningtext": p.WarningText = color; break;
            case "neutralbg": p.NeutralBg = color; break;
            case "neutraltext": p.NeutralText = color; break;
            case "player": p.Player = color; break;
            case "playerelevated": p.PlayerElevated = color; break;
            case "playercontrol": p.PlayerControl = color; break;
            case "playercontrolhover": p.PlayerControlHover = color; break;
            case "playerborder": p.PlayerBorder = color; break;
            case "playertext": p.PlayerText = color; break;
            case "playermuted": p.PlayerMuted = color; break;
            case "playerfaultbg": p.PlayerFaultBackground = color; break;
            case "playerfaultfg": p.PlayerFaultForeground = color; break;
            case "playerwarnbg": p.PlayerWarnBackground = color; break;
            case "playerwarnfg": p.PlayerWarnForeground = color; break;
        }
    }

    private static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var text = value.Trim().TrimStart('#');
        if (text.Length is not (6 or 8))
            return false;
        if (!uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var argb))
            return false;
        if (text.Length == 6)
            argb |= 0xFF000000;
        color = Color.FromArgb(unchecked((int)argb));
        return true;
    }

    private static Image? LoadBackgroundImage()
    {
        var path = _current.BackgroundImagePath;
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var full = Path.IsPathRooted(path) ? path : Path.Combine(ThemesDirectory, path);
            if (!File.Exists(full))
                return null;
            using var image = Image.FromFile(full);
            return new Bitmap(image); // 复制一份，避免长期锁定原文件
        }
        catch
        {
            return null;
        }
    }

    private static ThemePalette CreateLight() => new()
    {
        Id = "light",
        DisplayName = "亮色",
        Primary = Color.FromArgb(37, 99, 235),
        PrimaryHover = Color.FromArgb(29, 78, 216),
        PrimarySoft = Color.FromArgb(239, 246, 255),
        Accent = Color.FromArgb(14, 165, 233),
        AccentSoft = Color.FromArgb(224, 242, 254),
        Background = Color.FromArgb(244, 246, 250),
        Surface = Color.White,
        SurfaceMuted = Color.FromArgb(248, 250, 252),
        SurfaceHover = Color.FromArgb(241, 245, 249),
        SelectionBg = Color.FromArgb(224, 236, 255),
        Text = Color.FromArgb(15, 23, 42),
        TextSecondary = Color.FromArgb(51, 65, 85),
        Muted = Color.FromArgb(100, 116, 139),
        SubtleText = Color.FromArgb(148, 163, 184),
        Border = Color.FromArgb(226, 232, 240),
        BorderStrong = Color.FromArgb(203, 213, 225),
        Online = Color.FromArgb(22, 163, 74),
        OnlineBg = Color.FromArgb(220, 252, 231),
        OnlineText = Color.FromArgb(21, 128, 61),
        OnlineHover = Color.FromArgb(21, 128, 61),
        Error = Color.FromArgb(220, 38, 38),
        ErrorBg = Color.FromArgb(254, 226, 226),
        ErrorText = Color.FromArgb(185, 28, 28),
        ErrorHover = Color.FromArgb(254, 202, 202),
        Warning = Color.FromArgb(245, 158, 11),
        WarningBg = Color.FromArgb(254, 243, 199),
        WarningText = Color.FromArgb(180, 83, 9),
        NeutralBg = Color.FromArgb(241, 245, 249),
        NeutralText = Color.FromArgb(100, 116, 139),
        Player = Color.FromArgb(10, 15, 28),
        PlayerElevated = Color.FromArgb(17, 24, 39),
        PlayerControl = Color.FromArgb(30, 41, 59),
        PlayerControlHover = Color.FromArgb(51, 65, 85),
        PlayerBorder = Color.FromArgb(38, 49, 68),
        PlayerText = Color.FromArgb(248, 250, 252),
        PlayerMuted = Color.FromArgb(148, 163, 184),
        PlayerFaultBackground = Color.FromArgb(228, 127, 29, 29),
        PlayerFaultForeground = Color.FromArgb(254, 226, 226),
        PlayerWarnBackground = Color.FromArgb(228, 120, 53, 15),
        PlayerWarnForeground = Color.FromArgb(254, 243, 199),
        BadgePalette =
        [
            Color.FromArgb(37, 99, 235), Color.FromArgb(14, 165, 233),
            Color.FromArgb(16, 185, 129), Color.FromArgb(139, 92, 246),
            Color.FromArgb(236, 72, 153), Color.FromArgb(245, 158, 11),
            Color.FromArgb(20, 184, 166), Color.FromArgb(99, 102, 241)
        ]
    };

    /// <summary>暗色：slate 深灰底 + 浅色文字，ui-ux-pro-max 的 OLED Dark 配色参考。</summary>
    private static ThemePalette CreateDark() => new()
    {
        Id = "dark",
        DisplayName = "暗色",
        Primary = Color.FromArgb(59, 130, 246),
        PrimaryHover = Color.FromArgb(37, 99, 235),
        PrimarySoft = Color.FromArgb(30, 58, 138),
        Accent = Color.FromArgb(56, 189, 248),
        AccentSoft = Color.FromArgb(12, 74, 110),
        Background = Color.FromArgb(15, 23, 42),
        Surface = Color.FromArgb(30, 41, 59),
        SurfaceMuted = Color.FromArgb(23, 33, 52),
        SurfaceHover = Color.FromArgb(51, 65, 85),
        SelectionBg = Color.FromArgb(30, 64, 120),
        Text = Color.FromArgb(248, 250, 252),
        TextSecondary = Color.FromArgb(203, 213, 225),
        Muted = Color.FromArgb(148, 163, 184),
        SubtleText = Color.FromArgb(100, 116, 139),
        Border = Color.FromArgb(51, 65, 85),
        BorderStrong = Color.FromArgb(71, 85, 105),
        Online = Color.FromArgb(34, 197, 94),
        OnlineBg = Color.FromArgb(20, 61, 42),
        OnlineText = Color.FromArgb(134, 239, 172),
        OnlineHover = Color.FromArgb(22, 163, 74),
        Error = Color.FromArgb(239, 68, 68),
        ErrorBg = Color.FromArgb(69, 30, 30),
        ErrorText = Color.FromArgb(252, 165, 165),
        ErrorHover = Color.FromArgb(127, 29, 29),
        Warning = Color.FromArgb(245, 158, 11),
        WarningBg = Color.FromArgb(63, 46, 14),
        WarningText = Color.FromArgb(252, 211, 77),
        NeutralBg = Color.FromArgb(30, 41, 59),
        NeutralText = Color.FromArgb(148, 163, 184),
        Player = Color.FromArgb(10, 15, 28),
        PlayerElevated = Color.FromArgb(17, 24, 39),
        PlayerControl = Color.FromArgb(30, 41, 59),
        PlayerControlHover = Color.FromArgb(51, 65, 85),
        PlayerBorder = Color.FromArgb(38, 49, 68),
        PlayerText = Color.FromArgb(248, 250, 252),
        PlayerMuted = Color.FromArgb(148, 163, 184),
        PlayerFaultBackground = Color.FromArgb(228, 127, 29, 29),
        PlayerFaultForeground = Color.FromArgb(254, 226, 226),
        PlayerWarnBackground = Color.FromArgb(228, 120, 53, 15),
        PlayerWarnForeground = Color.FromArgb(254, 243, 199),
        BadgePalette =
        [
            Color.FromArgb(96, 165, 250), Color.FromArgb(56, 189, 248),
            Color.FromArgb(52, 211, 153), Color.FromArgb(167, 139, 250),
            Color.FromArgb(244, 114, 182), Color.FromArgb(251, 191, 36),
            Color.FromArgb(45, 212, 191), Color.FromArgb(129, 140, 248)
        ]
    };

    /// <summary>纯黑：OLED 省电，背景纯黑、卡片近黑。</summary>
    private static ThemePalette CreateBlack() => new()
    {
        Id = "black",
        DisplayName = "纯黑",
        Primary = Color.FromArgb(59, 130, 246),
        PrimaryHover = Color.FromArgb(37, 99, 235),
        PrimarySoft = Color.FromArgb(23, 37, 84),
        Accent = Color.FromArgb(56, 189, 248),
        AccentSoft = Color.FromArgb(8, 47, 73),
        Background = Color.Black,
        Surface = Color.FromArgb(10, 10, 10),
        SurfaceMuted = Color.FromArgb(17, 17, 17),
        SurfaceHover = Color.FromArgb(30, 30, 30),
        SelectionBg = Color.FromArgb(29, 58, 105),
        Text = Color.FromArgb(245, 245, 245),
        TextSecondary = Color.FromArgb(212, 212, 216),
        Muted = Color.FromArgb(163, 163, 163),
        SubtleText = Color.FromArgb(115, 115, 115),
        Border = Color.FromArgb(38, 38, 38),
        BorderStrong = Color.FromArgb(64, 64, 64),
        Online = Color.FromArgb(34, 197, 94),
        OnlineBg = Color.FromArgb(5, 46, 22),
        OnlineText = Color.FromArgb(134, 239, 172),
        OnlineHover = Color.FromArgb(21, 128, 61),
        Error = Color.FromArgb(239, 68, 68),
        ErrorBg = Color.FromArgb(45, 12, 12),
        ErrorText = Color.FromArgb(252, 165, 165),
        ErrorHover = Color.FromArgb(127, 29, 29),
        Warning = Color.FromArgb(245, 158, 11),
        WarningBg = Color.FromArgb(41, 29, 6),
        WarningText = Color.FromArgb(252, 211, 77),
        NeutralBg = Color.FromArgb(17, 17, 17),
        NeutralText = Color.FromArgb(163, 163, 163),
        Player = Color.Black,
        PlayerElevated = Color.FromArgb(12, 12, 12),
        PlayerControl = Color.FromArgb(24, 24, 24),
        PlayerControlHover = Color.FromArgb(45, 45, 45),
        PlayerBorder = Color.FromArgb(38, 38, 38),
        PlayerText = Color.FromArgb(248, 250, 252),
        PlayerMuted = Color.FromArgb(148, 163, 184),
        PlayerFaultBackground = Color.FromArgb(228, 127, 29, 29),
        PlayerFaultForeground = Color.FromArgb(254, 226, 226),
        PlayerWarnBackground = Color.FromArgb(228, 120, 53, 15),
        PlayerWarnForeground = Color.FromArgb(254, 243, 199),
        BadgePalette =
        [
            Color.FromArgb(96, 165, 250), Color.FromArgb(56, 189, 248),
            Color.FromArgb(52, 211, 153), Color.FromArgb(167, 139, 250),
            Color.FromArgb(244, 114, 182), Color.FromArgb(251, 191, 36),
            Color.FromArgb(45, 212, 191), Color.FromArgb(129, 140, 248)
        ]
    };

    private static readonly string FontFamilyName = ResolveFontFamily();
    private static readonly Font Cached8 = new(FontFamilyName, 8F);
    private static readonly Font Cached8Bold = new(FontFamilyName, 8F, FontStyle.Bold);
    private static readonly Font Cached8_5 = new(FontFamilyName, 8.5F);
    private static readonly Font Cached8_5Bold = new(FontFamilyName, 8.5F, FontStyle.Bold);
    private static readonly Font Cached9 = new(FontFamilyName, 9F);
    private static readonly Font Cached9Bold = new(FontFamilyName, 9F, FontStyle.Bold);
    private static readonly Font Cached9_5Bold = new(FontFamilyName, 9.5F, FontStyle.Bold);
    private static readonly Font Cached10 = new(FontFamilyName, 10F);
    private static readonly Font Cached10Bold = new(FontFamilyName, 10F, FontStyle.Bold);
    private static readonly Font Cached10_5Bold = new(FontFamilyName, 10.5F, FontStyle.Bold);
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
        (8.5F, FontStyle.Regular) => Cached8_5,
        (8.5F, FontStyle.Bold) => Cached8_5Bold,
        (9F, FontStyle.Regular) => Cached9,
        (9F, FontStyle.Bold) => Cached9Bold,
        (9.5F, FontStyle.Bold) => Cached9_5Bold,
        (10F, FontStyle.Regular) => Cached10,
        (10F, FontStyle.Bold) => Cached10Bold,
        (10.5F, FontStyle.Bold) => Cached10_5Bold,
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
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            var dark = _current.Id != "light" ? 1 : 0;
            _ = DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int));
        }
        catch
        {
            // Older Windows versions ignore DWM attributes.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
