namespace IptvDesktop.Services;

/// <summary>
/// 从 TS 包中读取 PES 首/末 PTS（90kHz），用于计算段的真实视频时长。
/// 只扫描文件头尾各 8MB，避免对几 GB 的录像做全量解析。
/// </summary>
public static class TsPtsProbe
{
    private const int PacketSize = 188;
    private const long ScanWindowBytes = 8L * 1024 * 1024;

    public readonly record struct PtsRange(long Start, long End);

    public static PtsRange? ReadRange(string tsPath)
    {
        if (!File.Exists(tsPath))
            return null;
        try
        {
            using var fs = new FileStream(tsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            var length = fs.Length;
            if (length < PacketSize * 4)
                return null;

            var first = ScanForward(fs, 0, Math.Min(length, ScanWindowBytes));
            if (first is null)
                return null;

            var tailStart = Math.Max(0, length - ScanWindowBytes);
            tailStart -= tailStart % PacketSize;
            var last = ScanLast(fs, tailStart, length - tailStart) ?? first.Value;

            // 不做 Math.Max 钳制：33-bit 回绕时 last 可能小于 first，需交给 ComputeVideoDurationMs 处理
            return new PtsRange(first.Value, last);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] 解析 TS PTS 失败 ({Path.GetFileName(tsPath)})：{ex.Message}");
            return null;
        }
    }

    private static long? ScanForward(FileStream fs, long start, long count)
        => ScanWindow(fs, start, count, stopAtFirst: true);

    /// <summary>扫完整个尾窗取最后一个 PTS；不能用 ScanForward，否则拿到的是尾窗开头的旧 PTS。</summary>
    private static long? ScanLast(FileStream fs, long start, long count)
        => ScanWindow(fs, start, count, stopAtFirst: false);

    private static long? ScanWindow(FileStream fs, long start, long count, bool stopAtFirst)
    {
        long? found = null;
        var packet = new byte[PacketSize];
        fs.Position = start;
        var end = start + count;
        while (fs.Position + PacketSize <= end)
        {
            var read = ReadExact(fs, packet, PacketSize);
            if (read != PacketSize)
                break;
            if (packet[0] != 0x47)
                continue;
            var pts = TryReadPesPts(packet);
            if (pts is null)
                continue;
            found = pts.Value;
            if (stopAtFirst)
                break;
        }
        return found;
    }

    /// <summary>解析 PES 可选头中的 PTS（33-bit）；非 PES 包返回 null。</summary>
    internal static long? TryReadPesPts(byte[] packet)
    {
        if (packet.Length < PacketSize)
            return null;

        var afc = (packet[3] >> 4) & 0x3;
        if ((afc & 0x1) == 0)
            return null;
        var offset = 4;
        if ((afc & 0x2) != 0)
        {
            if (packet.Length < 5)
                return null;
            offset = 5 + packet[4];
        }
        if (offset + 9 > PacketSize)
            return null;

        if (packet[offset] != 0x00 || packet[offset + 1] != 0x00 || packet[offset + 2] != 0x01)
            return null;

        var flags = packet[offset + 7];
        if ((flags & 0x80) == 0)
            return null; // 无 PTS
        var headerLen = packet[offset + 8];
        var ptsOffset = offset + 9;
        if (ptsOffset + 5 > PacketSize || headerLen < 5)
            return null;

        var b0 = packet[ptsOffset];
        var b1 = packet[ptsOffset + 1];
        var b2 = packet[ptsOffset + 2];
        var b3 = packet[ptsOffset + 3];
        var b4 = packet[ptsOffset + 4];

        return (((long)(b0 >> 1) & 0x07L) << 30)
             | ((long)b1 << 22)
             | (((long)(b2 >> 1) & 0x7FL) << 15)
             | ((long)b3 << 7)
             | ((long)(b4 >> 1) & 0x7FL);
    }

    /// <summary>
    /// 计算段真实视频时长。PTS 为 33-bit 计数器（约 26.5 小时回绕），
    /// 回绕后按 +2^33 修正；离群值用墙钟做合理性校验，超过 15 秒或 50% 区间即回退。
    /// </summary>
    public static (long DurationMs, string Source) ComputeVideoDurationMs(
        long? ptsStart,
        long? ptsEnd,
        long wallDurationMs,
        long playingOffsetMs)
    {
        var wallMs = Math.Max(0, wallDurationMs - playingOffsetMs);
        if (ptsStart is null || ptsEnd is null)
            return (wallMs, "Fallback");

        var raw = ptsEnd.Value - ptsStart.Value;
        if (raw < 0)
            raw += 1L << 33;
        if (raw <= 0)
            return (wallMs, "Fallback");

        var ptsMs = raw / 90.0;
        var tolerance = Math.Max(15_000.0, wallMs * 0.5);
        if (Math.Abs(ptsMs - wallMs) > tolerance)
        {
            AppLog.Warn($"[Record] 段 PTS 差值异常（ptsMs={ptsMs:F0}, 墙钟={wallMs}ms），已回退墙钟");
            return (wallMs, "Fallback");
        }
        return ((long)ptsMs, "TS");
    }

    private static int ReadExact(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = stream.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
