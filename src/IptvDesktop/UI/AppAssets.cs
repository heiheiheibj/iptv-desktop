using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace IptvDesktop.UI;

public enum VectorIconKind
{
    Refresh,
    Check,
    Stop,
    Summary,
    Search,
    Reset,
    Play,
    VolumeOn,
    VolumeMute,
    Fullscreen,
    ExitFullscreen,
    Tv,
    Palette,
    Star,
    Export,
    Subtitles,
    Gauge
}

public static class AppAssets
{
    private static readonly Lazy<Bitmap> LazyAppBadge32 = new(() => RenderAppBadge(32));
    private static readonly Lazy<Icon> LazyAppIcon = new(CreateAppIcon);

    public static Bitmap AppBadge32 => LazyAppBadge32.Value;
    public static Icon AppIcon => LazyAppIcon.Value;

    public static Bitmap RenderAppBadge(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var rect = new RectangleF(1, 1, size - 2, size - 2);
        using var path = Theme.RoundedRect(Rectangle.Round(rect), Math.Max(4, size / 4));
        using var grad = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(size, size),
            Color.FromArgb(37, 99, 235),
            Color.FromArgb(14, 165, 233));
        g.FillPath(grad, path);

        // Subtle inner highlight
        using var highlightPen = new Pen(Color.FromArgb(70, 255, 255, 255), Math.Max(1f, size / 32f));
        g.DrawPath(highlightPen, path);

        // Broadcast arcs in top-right
        var cx = size * 0.68f;
        var cy = size * 0.34f;
        using var arcPen = new Pen(Color.FromArgb(200, 255, 255, 255), Math.Max(1.4f, size / 18f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        var r1 = size * 0.14f;
        var r2 = size * 0.24f;
        g.DrawArc(arcPen, cx - r1, cy - r1, r1 * 2, r1 * 2, -75, 85);
        g.DrawArc(arcPen, cx - r2, cy - r2, r2 * 2, r2 * 2, -75, 85);

        // Crisp Play triangle
        var px = size * 0.34f;
        var py = size * 0.33f;
        var pw = size * 0.34f;
        var ph = size * 0.38f;
        var triangle = new[]
        {
            new PointF(px, py),
            new PointF(px + pw, py + ph / 2f),
            new PointF(px, py + ph)
        };
        using var white = new SolidBrush(Color.White);
        g.FillPolygon(white, triangle);

        return bmp;
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = RenderAppBadge(64);
        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static void DrawIcon(Graphics g, VectorIconKind kind, RectangleF bounds, Color color, float strokeWidth = 1.75f)
    {
        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(color, strokeWidth)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var brush = new SolidBrush(color);

        var x = bounds.X;
        var y = bounds.Y;
        var w = bounds.Width;
        var h = bounds.Height;

        switch (kind)
        {
            case VectorIconKind.Refresh:
            {
                var r = Math.Min(w, h) * 0.38f;
                var cx = x + w / 2f;
                var cy = y + h / 2f;
                g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, -45, 280);
                // Arrowhead at -45 deg (top-right)
                var ax = cx + r * (float)Math.Cos(-45 * Math.PI / 180.0);
                var ay = cy + r * (float)Math.Sin(-45 * Math.PI / 180.0);
                g.DrawLines(pen, new[]
                {
                    new PointF(ax - r * 0.36f, ay - r * 0.05f),
                    new PointF(ax + r * 0.04f, ay + r * 0.05f),
                    new PointF(ax + r * 0.02f, ay - r * 0.35f)
                });
                break;
            }
            case VectorIconKind.Check:
            {
                var r = Math.Min(w, h) * 0.4f;
                var cx = x + w / 2f;
                var cy = y + h / 2f;
                g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - r * 0.42f, cy + r * 0.02f),
                    new PointF(cx - r * 0.1f, cy + r * 0.34f),
                    new PointF(cx + r * 0.45f, cy - r * 0.3f)
                });
                break;
            }
            case VectorIconKind.Stop:
            {
                var pad = Math.Min(w, h) * 0.24f;
                var box = new Rectangle((int)(x + pad), (int)(y + pad), (int)(w - pad * 2), (int)(h - pad * 2));
                using var path = Theme.RoundedRect(box, 2);
                g.FillPath(brush, path);
                break;
            }
            case VectorIconKind.Summary:
            {
                var bw = w * 0.17f;
                var baseLine = y + h * 0.82f;
                g.FillRectangle(brush, x + w * 0.16f, baseLine - h * 0.34f, bw, h * 0.34f);
                g.FillRectangle(brush, x + w * 0.42f, baseLine - h * 0.62f, bw, h * 0.62f);
                g.FillRectangle(brush, x + w * 0.68f, baseLine - h * 0.48f, bw, h * 0.48f);
                break;
            }
            case VectorIconKind.Search:
            {
                var r = Math.Min(w, h) * 0.29f;
                var cx = x + w * 0.42f;
                var cy = y + h * 0.42f;
                g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                g.DrawLine(pen, cx + r * 0.72f, cy + r * 0.72f, x + w * 0.84f, y + h * 0.84f);
                break;
            }
            case VectorIconKind.Reset:
            {
                g.DrawLine(pen, x + w * 0.22f, y + h * 0.28f, x + w * 0.78f, y + h * 0.28f);
                g.DrawLine(pen, x + w * 0.32f, y + h * 0.50f, x + w * 0.68f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.42f, y + h * 0.72f, x + w * 0.58f, y + h * 0.72f);
                break;
            }
            case VectorIconKind.Play:
            {
                var pts = new[]
                {
                    new PointF(x + w * 0.28f, y + h * 0.20f),
                    new PointF(x + w * 0.80f, y + h * 0.50f),
                    new PointF(x + w * 0.28f, y + h * 0.80f)
                };
                g.FillPolygon(brush, pts);
                break;
            }
            case VectorIconKind.VolumeOn:
            {
                var speaker = new[]
                {
                    new PointF(x + w * 0.16f, y + h * 0.38f),
                    new PointF(x + w * 0.34f, y + h * 0.38f),
                    new PointF(x + w * 0.54f, y + h * 0.20f),
                    new PointF(x + w * 0.54f, y + h * 0.80f),
                    new PointF(x + w * 0.34f, y + h * 0.62f),
                    new PointF(x + w * 0.16f, y + h * 0.62f)
                };
                g.FillPolygon(brush, speaker);
                g.DrawArc(pen, x + w * 0.48f, y + h * 0.32f, w * 0.24f, h * 0.36f, -55, 110);
                g.DrawArc(pen, x + w * 0.52f, y + h * 0.18f, w * 0.36f, h * 0.64f, -55, 110);
                break;
            }
            case VectorIconKind.VolumeMute:
            {
                var speaker = new[]
                {
                    new PointF(x + w * 0.16f, y + h * 0.38f),
                    new PointF(x + w * 0.34f, y + h * 0.38f),
                    new PointF(x + w * 0.54f, y + h * 0.20f),
                    new PointF(x + w * 0.54f, y + h * 0.80f),
                    new PointF(x + w * 0.34f, y + h * 0.62f),
                    new PointF(x + w * 0.16f, y + h * 0.62f)
                };
                g.FillPolygon(brush, speaker);
                g.DrawLine(pen, x + w * 0.66f, y + h * 0.36f, x + w * 0.86f, y + h * 0.64f);
                g.DrawLine(pen, x + w * 0.86f, y + h * 0.36f, x + w * 0.66f, y + h * 0.64f);
                break;
            }
            case VectorIconKind.Fullscreen:
            {
                var d = Math.Min(w, h) * 0.25f;
                var l = x + w * 0.18f;
                var r = x + w * 0.82f;
                var t = y + h * 0.18f;
                var b = y + h * 0.82f;
                g.DrawLines(pen, new[] { new PointF(l, t + d), new PointF(l, t), new PointF(l + d, t) });
                g.DrawLines(pen, new[] { new PointF(r - d, t), new PointF(r, t), new PointF(r, t + d) });
                g.DrawLines(pen, new[] { new PointF(r, b - d), new PointF(r, b), new PointF(r - d, b) });
                g.DrawLines(pen, new[] { new PointF(l + d, b), new PointF(l, b), new PointF(l, b - d) });
                break;
            }
            case VectorIconKind.ExitFullscreen:
            {
                var d = Math.Min(w, h) * 0.22f;
                var l = x + w * 0.20f;
                var r = x + w * 0.80f;
                var t = y + h * 0.20f;
                var b = y + h * 0.80f;
                g.DrawLines(pen, new[] { new PointF(l, t + d), new PointF(l + d, t + d), new PointF(l + d, t) });
                g.DrawLines(pen, new[] { new PointF(r - d, t), new PointF(r - d, t + d), new PointF(r, t + d) });
                g.DrawLines(pen, new[] { new PointF(r, b - d), new PointF(r - d, b - d), new PointF(r - d, b) });
                g.DrawLines(pen, new[] { new PointF(l + d, b), new PointF(l + d, b - d), new PointF(l, b - d) });
                break;
            }
            case VectorIconKind.Star:
            {
                DrawStar(g, bounds, color);
                break;
            }
            case VectorIconKind.Export:
            {
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.50f, y + h * 0.14f),
                    new PointF(x + w * 0.50f, y + h * 0.62f)
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.32f, y + h * 0.46f),
                    new PointF(x + w * 0.50f, y + h * 0.64f),
                    new PointF(x + w * 0.68f, y + h * 0.46f)
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(x + w * 0.18f, y + h * 0.78f),
                    new PointF(x + w * 0.18f, y + h * 0.88f),
                    new PointF(x + w * 0.82f, y + h * 0.88f),
                    new PointF(x + w * 0.82f, y + h * 0.78f)
                });
                break;
            }
            case VectorIconKind.Palette:
            {
                g.DrawArc(pen, x + w * 0.14f, y + h * 0.14f, w * 0.72f, h * 0.72f, 20, 320);
                var r = Math.Min(w, h) * 0.10f;
                g.FillEllipse(brush, x + w * 0.50f - r, y + h * 0.31f - r, r * 2, r * 2);
                g.FillEllipse(brush, x + w * 0.32f - r, y + h * 0.57f - r, r * 2, r * 2);
                g.FillEllipse(brush, x + w * 0.68f - r, y + h * 0.57f - r, r * 2, r * 2);
                break;
            }
            case VectorIconKind.Tv:
            {
                var box = new Rectangle((int)(x + w * 0.14f), (int)(y + h * 0.26f), (int)(w * 0.72f), (int)(h * 0.54f));
                using var path = Theme.RoundedRect(box, 3);
                g.DrawPath(pen, path);
                g.DrawLine(pen, x + w * 0.38f, y + h * 0.14f, x + w * 0.50f, y + h * 0.26f);
                g.DrawLine(pen, x + w * 0.62f, y + h * 0.14f, x + w * 0.50f, y + h * 0.26f);
                g.DrawLine(pen, x + w * 0.34f, y + h * 0.88f, x + w * 0.66f, y + h * 0.88f);
                break;
            }
            case VectorIconKind.Subtitles:
            {
                var frame = Rectangle.Round(new RectangleF(x + w * .06f, y + h * .16f, w * .88f, h * .68f));
                using var path = Theme.RoundedRect(frame, 2);
                g.DrawPath(pen, path);
                g.DrawLine(pen, x + w * .25f, y + h * .45f, x + w * .53f, y + h * .45f);
                g.DrawLine(pen, x + w * .25f, y + h * .64f, x + w * .75f, y + h * .64f);
                break;
            }
            case VectorIconKind.Gauge:
            {
                var r = Math.Min(w, h) * 0.38f;
                var cx = x + w / 2f;
                var cy = y + h * 0.62f;
                g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, 180, 180);
                g.DrawLine(pen, cx, cy, cx + r * 0.55f, cy - r * 0.55f);
                var dotR = Math.Max(1.4f, r * 0.16f);
                g.FillEllipse(brush, cx - dotR, cy - dotR, dotR * 2, dotR * 2);
                break;
            }
        }

        g.SmoothingMode = prevSmooth;
    }

    public static void DrawStar(Graphics g, RectangleF bounds, Color color)
    {
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var cx = bounds.X + bounds.Width / 2f;
        var cy = bounds.Y + bounds.Height / 2f;
        var outer = Math.Min(bounds.Width, bounds.Height) / 2f;
        var inner = outer * 0.44f;
        var points = new PointF[10];
        for (var i = 0; i < 10; i++)
        {
            var angle = -Math.PI / 2 + i * Math.PI / 5;
            var radius = i % 2 == 0 ? outer : inner;
            points[i] = new PointF(
                cx + (float)(Math.Cos(angle) * radius),
                cy + (float)(Math.Sin(angle) * radius));
        }
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, points);
        g.SmoothingMode = prev;
    }

    public static void DrawChannelMonogram(Graphics g, Rectangle bounds, string channelName)
    {
        var prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var hash = 0;
        foreach (var ch in channelName)
            hash = unchecked(hash * 31 + ch);
        var baseColor = Theme.BadgePalette[Math.Abs(hash) % Theme.BadgePalette.Length];
        var bg = Color.FromArgb(26, baseColor.R, baseColor.G, baseColor.B);
        var border = Color.FromArgb(65, baseColor.R, baseColor.G, baseColor.B);

        using var path = Theme.RoundedRect(bounds, 7);
        using var bgBrush = new SolidBrush(bg);
        using var borderPen = new Pen(border, 1f);
        g.FillPath(bgBrush, path);
        g.DrawPath(borderPen, path);

        var initial = GetInitial(channelName);
        using var textBrush = new SolidBrush(baseColor);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(initial, Theme.Font(9, FontStyle.Bold), textBrush, bounds, sf);

        g.SmoothingMode = prevSmooth;
    }

    public static void DrawIdlePlayerStage(Graphics g, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        g.SmoothingMode = SmoothingMode.AntiAlias;

        var background = Theme.BackgroundImage;
        if (background is not null)
        {
            // 图片皮肤：等比裁切铺满待机画面，叠深色蒙版保证文字可读。
            var scale = Math.Max(bounds.Width / (float)background.Width, bounds.Height / (float)background.Height);
            var width = background.Width * scale;
            var height = background.Height * scale;
            var x = bounds.X + (bounds.Width - width) / 2f;
            var y = bounds.Y + (bounds.Height - height) / 2f;
            g.DrawImage(background, new RectangleF(x, y, width, height));
            using var scrim = new SolidBrush(Color.FromArgb(150, Color.Black));
            g.FillRectangle(scrim, bounds);
        }
        else
        {
            // Subtle deep gradient backdrop
            using var bgBrush = new LinearGradientBrush(
                bounds,
                Theme.PlayerElevated,
                Theme.Player,
                LinearGradientMode.Vertical);
            g.FillRectangle(bgBrush, bounds);
        }

        // Soft radial glow in center
        var cx = bounds.X + bounds.Width / 2f;
        var cy = bounds.Y + bounds.Height / 2f - 14f;
        var glowRadius = Math.Min(bounds.Width, bounds.Height) * 0.55f;
        if (glowRadius > 20)
        {
            using var glowPath = new GraphicsPath();
            glowPath.AddEllipse(cx - glowRadius, cy - glowRadius, glowRadius * 2, glowRadius * 2);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(34, 37, 99, 235),
                SurroundColors = new[] { Color.FromArgb(0, 10, 15, 28) }
            };
            g.FillPath(pgb, glowPath);
        }

        // Center broadcast emblem
        var badgeSize = 56;
        var badgeRect = new Rectangle((int)(cx - badgeSize / 2f), (int)(cy - badgeSize / 2f - 18), badgeSize, badgeSize);
        using (var path = Theme.RoundedRect(badgeRect, 14))
        using (var fill = new LinearGradientBrush(badgeRect, Color.FromArgb(30, 41, 59), Color.FromArgb(15, 23, 42), 45f))
        using (var pen = new Pen(Color.FromArgb(60, 148, 163, 184), 1.2f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        // Signal waves around icon
        using (var wavePen = new Pen(Color.FromArgb(90, 56, 189, 248), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(wavePen, badgeRect.X - 10, badgeRect.Y - 10, badgeSize + 20, badgeSize + 20, -35, 70);
            g.DrawArc(wavePen, badgeRect.X - 10, badgeRect.Y - 10, badgeSize + 20, badgeSize + 20, 145, 70);
        }

        DrawIcon(g, VectorIconKind.Play, new RectangleF(badgeRect.X + 14, badgeRect.Y + 13, 28, 30), Color.FromArgb(96, 165, 250));

        // Headline & shortcut tips
        using var sf = new StringFormat { Alignment = StringAlignment.Center };
        var titleRect = new RectangleF(bounds.X + 20, badgeRect.Bottom + 14, bounds.Width - 40, 26);
        using var titleBrush = new SolidBrush(Theme.PlayerText);
        g.DrawString("双击上方任意频道开始播放", Theme.Font(11, FontStyle.Bold), titleBrush, titleRect, sf);

        var subRect = new RectangleF(bounds.X + 20, titleRect.Bottom + 4, bounds.Width - 40, 22);
        using var subBrush = new SolidBrush(Theme.PlayerMuted);
        g.DrawString("双击画面全屏  ·  M 静音 / 取消静音  ·  ↑ / ↓ 调节音量  ·  全屏 PgUp / PgDn 换台", Theme.Font(9), subBrush, subRect, sf);
    }

    private static string GetInitial(string name)
    {
        foreach (var ch in name.Trim())
        {
            if (char.IsLetterOrDigit(ch))
                return char.ToUpperInvariant(ch).ToString();
        }
        return "TV";
    }
}
