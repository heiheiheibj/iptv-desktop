using System.Globalization;
using System.Text;

namespace IptvDesktop.Services;

/// <summary>按段 SRT 与各段真实视频时长合并为最终外挂字幕。纯字符串逻辑，可单测。</summary>
public static class SegmentSrtCombiner
{
    internal sealed record Entry(TimeSpan Start, TimeSpan End, string Text);

    public static string Combine(IReadOnlyList<(string? SrtPath, long VideoDurationMs)> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var sb = new StringBuilder();
        var offsetMs = 0L;
        var index = 1;

        foreach (var (srtPath, durationMs) in segments)
        {
            if (!string.IsNullOrWhiteSpace(srtPath) && File.Exists(srtPath))
            {
                foreach (var entry in Parse(File.ReadAllText(srtPath)))
                {
                    var start = TimeSpan.FromMilliseconds(Math.Max(0, entry.Start.TotalMilliseconds + offsetMs));
                    var end = TimeSpan.FromMilliseconds(Math.Max(start.TotalMilliseconds + 200, entry.End.TotalMilliseconds + offsetMs));
                    sb.Append(index++).Append('\n');
                    sb.Append(FormatTime(start)).Append(" --> ").Append(FormatTime(end)).Append('\n');
                    sb.Append(entry.Text).Append("\n\n");
                }
            }
            offsetMs += Math.Max(0, durationMs);
        }
        return sb.ToString();
    }

    internal static List<Entry> Parse(string content)
    {
        var result = new List<Entry>();
        if (string.IsNullOrWhiteSpace(content))
            return result;

        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length;)
        {
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
            if (i >= lines.Length) break;
            i++; // 序号行
            if (i >= lines.Length) break;
            var timeLine = lines[i++];
            var arrow = timeLine.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0) continue;
            if (!TryParseTime(timeLine[..arrow].Trim(), out var start) ||
                !TryParseTime(timeLine[(arrow + 3)..].Trim(), out var end))
                continue;

            var text = new StringBuilder();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(lines[i]);
                i++;
            }
            result.Add(new Entry(start, end, text.ToString()));
        }
        return result;
    }

    private static bool TryParseTime(string text, out TimeSpan value)
    {
        var ok = TimeSpan.TryParseExact(text, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture, out value);
        return ok;
    }

    private static string FormatTime(TimeSpan t)
        => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
}
